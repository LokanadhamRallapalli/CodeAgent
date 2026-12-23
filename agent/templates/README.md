# __Service__

A .NET 10 microservice for `__Entity__`: a web API that saves items and sends them to Kafka as Avro messages.

## Run it

Without Kafka (messages are only logged):

    dotnet run --project src/__Service__

With Kafka and Schema Registry, in Docker (port 8080):

    docker compose up --build

Tests:

    dotnet test

`requests.http` has example calls. Change `@host` to port 8080 for Docker.

## API

| Call | Result |
|---|---|
| `POST /__route__` | 201 saved, 400 invalid, 409 if the ID exists |
| `GET /__route__/{id}` | one item, or 404 |
| `GET /__route__?skip=0&take=50` | a list, 100 at most |
| `GET /health/live`, `GET /health/ready` | health checks |

## How messages flow

- **Sending:** the item and its message are saved together, then a background worker sends the message to `__route__`. If Kafka is down, messages wait.
- **Receiving:** set `Kafka__ConsumeTopic` to turn it on. Put your rules in `MessageHandler`. Messages that can't be read, or fail three times, go to `<topic>.dlq`.
- A message can arrive more than once, so consumers must ignore IDs they already have.

## Before production

1. **Storage:** `InMemoryStore` loses everything on restart, including unsent messages. Write an `IStore` that uses a database and saves the item and its message in one transaction.
2. **Sign-in:** the API has none. Add authentication and authorization.
3. **Schemas:** register `Contracts/__Entity__.avsc` in your pipeline and leave `AutoRegisterSchemas` off.
4. **Topics:** create `__route__` and any `.dlq` topic with the partitions and replicas you need.
5. **Kafka security:** set `Kafka__SecurityProtocol`, `Kafka__SaslMechanism`, `Kafka__SaslUsername`, `Kafka__SaslPassword` and `Kafka__SchemaRegistryLogin` from your secret store.

If you change the contract in `Contracts/__Entity__.cs`, generate the schema again and check that it stays compatible.
