using Confluent.Kafka;
using Confluent.SchemaRegistry;

namespace OrderService.Messaging;

/// <summary>The "Kafka" section of the settings. Pass secrets as environment variables, such as Kafka__SaslPassword.</summary>
public sealed class KafkaSettings
{
    public string? BootstrapServers { get; init; }
    public string? SchemaRegistryUrl { get; init; }
    public string PublishTopic { get; init; } = "orders";
    /// <summary>Leave empty to turn the consumer off.</summary>
    public string? ConsumeTopic { get; init; }
    public string GroupId { get; init; } = "order-service";
    /// <summary>Convenient in development. In production, register schemas in your deployment pipeline instead.</summary>
    public bool AutoRegisterSchemas { get; init; }

    public SecurityProtocol? SecurityProtocol { get; init; }
    public SaslMechanism? SaslMechanism { get; init; }
    public string? SaslUsername { get; init; }
    public string? SaslPassword { get; init; }
    /// <summary>"user:password" for the Schema Registry.</summary>
    public string? SchemaRegistryLogin { get; init; }

    public bool IsConfigured => !string.IsNullOrWhiteSpace(BootstrapServers) && !string.IsNullOrWhiteSpace(SchemaRegistryUrl);

    public ClientConfig CreateClientConfig() => new()
    {
        BootstrapServers = BootstrapServers,
        ClientId = "order-service",
        SecurityProtocol = SecurityProtocol,
        SaslMechanism = SaslMechanism,
        SaslUsername = SaslUsername,
        SaslPassword = SaslPassword,
    };

    public ISchemaRegistryClient CreateRegistryClient()
    {
        var config = new SchemaRegistryConfig { Url = SchemaRegistryUrl };
        if (!string.IsNullOrEmpty(SchemaRegistryLogin)) config.BasicAuthUserInfo = SchemaRegistryLogin;
        return new CachedSchemaRegistryClient(config);
    }
}
