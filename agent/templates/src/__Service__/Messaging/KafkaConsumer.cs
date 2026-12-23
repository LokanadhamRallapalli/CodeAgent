using Avro.Generic;
using Confluent.Kafka;
using Confluent.SchemaRegistry;
using Confluent.SchemaRegistry.Serdes;

namespace __Service__.Messaging;

/// <summary>What to do with a received message. Kafka can deliver a message twice, so handling it again must be harmless.</summary>
public interface IMessageHandler
{
    Task HandleAsync(Contracts.__Entity__ message, CancellationToken ct);
}

/// <summary>Put your business rules here. This version saves the item and ignores IDs it already has.</summary>
public sealed class MessageHandler(IStore store) : IMessageHandler
{
    public Task HandleAsync(Contracts.__Entity__ message, CancellationToken ct) => store.TryAddAsync(message, publish: false, ct);
}

/// <summary>
/// Reads messages one by one. A message that can't be read, or fails three times, goes to "{topic}.dlq" so it doesn't block the rest.
/// </summary>
public sealed class KafkaConsumer(KafkaSettings settings, ISchemaRegistryClient registry, IServiceScopeFactory scopes, ILogger<KafkaConsumer> log)
    : BackgroundService
{
    private const int Tries = 3;
    private readonly AvroDeserializer<GenericRecord> _avro = new(registry);

    // Consume blocks its thread, so it gets one of its own.
    protected override Task ExecuteAsync(CancellationToken ct) =>
        Task.Factory.StartNew(() => RunAsync(ct), ct, TaskCreationOptions.LongRunning, TaskScheduler.Default).Unwrap();

    private async Task RunAsync(CancellationToken ct)
    {
        var topic = settings.ConsumeTopic!;
        var config = new ConsumerConfig(settings.CreateClientConfig())
        {
            GroupId = settings.GroupId,
            AutoOffsetReset = AutoOffsetReset.Earliest,
            EnableAutoOffsetStore = false, // only finished messages are marked as read
        };
        using var consumer = new ConsumerBuilder<byte[], byte[]>(config)
            .SetLogHandler((_, m) => log.LogDebug("{Message}", m.Message))
            .SetErrorHandler((_, e) => log.LogWarning("Kafka consumer: {Reason}", e.Reason)).Build();
        using var deadLetters = new ProducerBuilder<byte[], byte[]>(
            new ProducerConfig(settings.CreateClientConfig()) { Acks = Acks.All, EnableIdempotence = true })
            .SetLogHandler((_, m) => log.LogDebug("{Message}", m.Message)).Build();
        consumer.Subscribe(topic);
        try
        {
            while (!ct.IsCancellationRequested)
            {
                ConsumeResult<byte[], byte[]> received;
                try { received = consumer.Consume(ct); }
                catch (ConsumeException e) when (!e.Error.IsFatal)
                {
                    log.LogWarning("Reading from {Topic} failed: {Reason}", topic, e.Error.Reason);
                    await Task.Delay(TimeSpan.FromSeconds(1), ct);
                    continue;
                }
                if (received.Message.Value is not null && await ProcessAsync(received, ct) is { } failure)
                {
                    log.LogError(failure, "Message {Position} was moved to {Topic}.dlq.", received.TopicPartitionOffset, topic);
                    await RetryAsync(() => deadLetters.ProduceAsync(topic + ".dlq", new Message<byte[], byte[]>
                    {
                        Key = received.Message.Key, Value = received.Message.Value,
                        // The position leads back to the original. The error text stays in the log, as it may hold personal data.
                        Headers = [new Header("source", System.Text.Encoding.UTF8.GetBytes(received.TopicPartitionOffset.ToString()))],
                    }, ct), ct);
                }
                consumer.StoreOffset(received);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        finally { consumer.Close(); } // saves the position and leaves the group
    }

    /// <summary>Returns null when the message was handled, or the reason why it can't be.</summary>
    private async Task<Exception?> ProcessAsync(ConsumeResult<byte[], byte[]> received, CancellationToken ct)
    {
        Contracts.__Entity__ message;
        try
        {
            var context = new SerializationContext(MessageComponentType.Value, received.Topic, received.Message.Headers);
            GenericRecord? record = null;
            // An unreachable registry says nothing about the message, so wait for it.
            await RetryAsync(async () => record = await _avro.DeserializeAsync(received.Message.Value, false, context), ct, IsRegistryOutage);
            message = AvroMapper.FromAvro(record!);
        }
        catch (Exception e) when (e is not OperationCanceledException) { return e; }

        for (var attempt = 1; ; attempt++)
        {
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                await scope.ServiceProvider.GetRequiredService<IMessageHandler>().HandleAsync(message, ct);
                return null;
            }
            catch (Exception e) when (!ct.IsCancellationRequested)
            {
                if (attempt == Tries) return e;
                log.LogWarning(e, "Handling failed ({Attempt} of {Tries}).", attempt, Tries);
                await Task.Delay(TimeSpan.FromSeconds(attempt), ct);
            }
        }
    }

    private static bool IsRegistryOutage(Exception e) => e is HttpRequestException or TaskCanceledException
        || (e is SchemaRegistryException s && (int)s.Status >= 500);

    private async Task RetryAsync(Func<Task> action, CancellationToken ct, Func<Exception, bool>? retry = null)
    {
        for (var wait = TimeSpan.FromSeconds(1); ; wait = wait < TimeSpan.FromSeconds(30) ? wait * 2 : wait)
        {
            try { await action(); return; }
            catch (Exception e) when (!ct.IsCancellationRequested && (retry is null || retry(e)))
            {
                log.LogWarning("{Reason} Trying again in {Seconds} seconds.", e.Message, wait.TotalSeconds);
                await Task.Delay(wait, ct);
            }
        }
    }
}
