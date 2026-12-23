using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using __Service__;
using __Service__.Messaging;

var builder = WebApplication.CreateBuilder(args);
if (!builder.Environment.IsDevelopment()) builder.Logging.ClearProviders().AddJsonConsole();

builder.Services.AddProblemDetails();
builder.Services.AddValidation();
builder.Services.ConfigureHttpJsonOptions(o => o.SerializerOptions.Converters.Add(new JsonStringEnumConverter()));

// Data lives in memory and is lost on restart. Replace InMemoryStore with a database before production.
builder.Services.AddSingleton<IStore, InMemoryStore>();
builder.Services.AddScoped<IMessageHandler, MessageHandler>();

var kafka = builder.Configuration.GetSection("Kafka").Get<KafkaSettings>() ?? new KafkaSettings();
builder.Services.AddSingleton(kafka);
if (kafka.IsConfigured)
{
    builder.Services.AddSingleton(kafka.CreateRegistryClient());
    builder.Services.AddSingleton<IPublisher, KafkaPublisher>();
    if (kafka.ConsumeTopic is { Length: > 0 }) builder.Services.AddHostedService<KafkaConsumer>();
}
else if (builder.Environment.IsDevelopment()) builder.Services.AddSingleton<IPublisher, LogOnlyPublisher>();
else throw new InvalidOperationException("Set Kafka:BootstrapServers and Kafka:SchemaRegistryUrl.");

builder.Services.AddHostedService<OutboxWorker>();
builder.Services.AddHealthChecks().AddCheck<OutboxHealthCheck>("outbox");

var app = builder.Build();
app.UseExceptionHandler();
app.UseStatusCodePages();

// Live: the process answers. Ready: also checks the outbox.
app.MapHealthChecks("/health/live", new HealthCheckOptions { Predicate = _ => false });
app.MapHealthChecks("/health/ready");
app.Map__Entity__Endpoints();

app.Run();
