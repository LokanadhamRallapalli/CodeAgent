using System.Text.Json;
using System.Text.Json.Serialization;
using OrderService.Messaging;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace OrderService.Tests;

public class ServiceTests
{
    private const string SampleJson = """
        {
          "Id": "6f1b1d0a-3c52-4d0b-9f0e-2a7c5d8e1b34",
          "Customer": "Sample",
          "Total": 0.01,
          "Status": "Unknown",
          "PlacedAt": "2026-01-15T10:30:00Z",
          "Lines": [
            {
              "Sku": "Sample",
              "Quantity": 1,
              "Price": 1.5
            }
          ],
          "Note": "Sample"
        }
        """;

    private static readonly JsonSerializerOptions Json = new() { Converters = { new JsonStringEnumConverter() } };
    private static Contracts.Order Sample() => JsonSerializer.Deserialize<Contracts.Order>(SampleJson, Json)!;

    [Fact]
    public void A_message_is_the_same_after_going_through_Avro()
    {
        var item = Sample();
        var back = AvroMapper.FromAvro(AvroMapper.ToAvro(item));
        Assert.Equal(JsonSerializer.Serialize(item, Json), JsonSerializer.Serialize(back, Json));
    }

    [Fact]
    public async Task The_same_ID_is_saved_and_published_once()
    {
        var store = new InMemoryStore();
        Assert.True(await store.TryAddAsync(Sample(), publish: true, default));
        Assert.False(await store.TryAddAsync(Sample(), publish: true, default));
        Assert.Single(await store.ListAsync(0, 10, default));
        Assert.Single(await store.PendingAsync(10, default));
    }

    [Fact]
    public async Task A_message_waits_until_it_is_sent()
    {
        var store = new InMemoryStore();
        await store.TryAddAsync(Sample(), publish: true, default);
        var publisher = new FlakyPublisher();
        var worker = new OutboxWorker(store, publisher, NullLogger<OutboxWorker>.Instance);

        await Assert.ThrowsAsync<InvalidOperationException>(() => worker.SendPendingAsync(default));
        Assert.Single(await store.PendingAsync(10, default));

        await worker.SendPendingAsync(default);
        Assert.Equal(1, publisher.Sent);
        Assert.Empty(await store.PendingAsync(10, default));
    }

    [Fact]
    public async Task Receiving_a_message_twice_saves_it_once_and_sends_nothing()
    {
        var store = new InMemoryStore();
        var handler = new MessageHandler(store);
        await handler.HandleAsync(Sample(), default);
        await handler.HandleAsync(Sample(), default);
        Assert.Single(await store.ListAsync(0, 10, default));
        Assert.Empty(await store.PendingAsync(10, default));
    }

    private sealed class FlakyPublisher : IPublisher
    {
        private bool _failed;
        public int Sent { get; private set; }
        public string? FindProblem(Contracts.Order item) => null;
        public Task PublishAsync(Contracts.Order item, CancellationToken ct)
        {
            if (!_failed) { _failed = true; throw new InvalidOperationException("Kafka is down."); }
            Sent++;
            return Task.CompletedTask;
        }
    }
}
