using Avro.Generic;
using Confluent.Kafka;
using Confluent.SchemaRegistry;
using Confluent.SchemaRegistry.Serdes;

namespace __Service__.Messaging;

public interface IPublisher
{
    /// <summary>Why this item can't be sent, or null if it can.</summary>
    string? FindProblem(Contracts.__Entity__ item);
    Task PublishAsync(Contracts.__Entity__ item, CancellationToken ct);
}

/// <summary>Sends Avro messages, with the item's ID as the key so changes to one item stay in order.</summary>
public sealed class KafkaPublisher : IPublisher, IDisposable
{
    private readonly KafkaSettings _settings;
    private readonly IProducer<string, GenericRecord> _producer;

    public KafkaPublisher(KafkaSettings settings, ISchemaRegistryClient registry, ILogger<KafkaPublisher> log)
    {
        _settings = settings;
        // Wait for all replicas, and let Kafka drop duplicates caused by the client's own retries.
        var config = new ProducerConfig(settings.CreateClientConfig()) { Acks = Acks.All, EnableIdempotence = true, MessageTimeoutMs = 30_000 };
        _producer = new ProducerBuilder<string, GenericRecord>(config)
            .SetValueSerializer(new AvroSerializer<GenericRecord>(registry, new AvroSerializerConfig { AutoRegisterSchemas = settings.AutoRegisterSchemas }))
            .SetLogHandler((_, m) => log.LogDebug("{Message}", m.Message))
            .SetErrorHandler((_, e) => log.LogWarning("Kafka producer: {Reason}", e.Reason))
            .Build();
    }

    public string? FindProblem(Contracts.__Entity__ item) => AvroMapper.FindProblem(item);

    public Task PublishAsync(Contracts.__Entity__ item, CancellationToken ct) =>
        _producer.ProduceAsync(_settings.PublishTopic,
            new Message<string, GenericRecord> { Key = item.__Id__.ToString()!, Value = AvroMapper.ToAvro(item) }, ct);

    public void Dispose()
    {
        _producer.Flush(TimeSpan.FromSeconds(5));
        _producer.Dispose();
    }
}

/// <summary>Used in development when Kafka isn't set up.</summary>
public sealed class LogOnlyPublisher(ILogger<LogOnlyPublisher> log) : IPublisher
{
    public string? FindProblem(Contracts.__Entity__ item) => AvroMapper.FindProblem(item);

    public Task PublishAsync(Contracts.__Entity__ item, CancellationToken ct)
    {
        log.LogWarning("Kafka isn't set up, so the message for {Id} was only logged.", item.__Id__);
        return Task.CompletedTask;
    }
}
