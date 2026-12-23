# CodeAgent: Use Case Coder

A coding agent for VS Code that turns business use cases into software. The agent is written in C# and uses Claude.

It can:

- write specs with acceptance criteria, build or change code, and review the result
- write BDD tests (Reqnroll, Cucumber, pytest-bdd) that trace back to each criterion
- generate Kafka Avro schemas from classes and check that versions stay compatible
- create .NET 10 microservices with an API, Kafka, Avro, tests and Docker files

You approve file changes and commands. See the [user guide](extension/README.md) for setup, safety notes and details.

## Folders

| Folder | Content |
|---|---|
| `agent` | The C# agent, and the microservice templates |
| `agent-tests` | Tests for the agent |
| `extension` | The VS Code extension |
| `samples/OrderService` | A microservice created by the agent |

## Build and install

You need .NET 10, Node.js 22 or later, and VS Code 1.90 or later.

    cd extension
    npm run package

Then in VS Code, open **Extensions**, choose **… > Install from VSIX**, and pick the new `.vsix` file.

## Status

Early version. It has been tested with scripted Claude replies, a stand-in for the VS Code API, and a simulated Kafka broker and Schema Registry.
It has not yet been tested with the live Claude API, inside VS Code, or with a real Kafka cluster.

## License

[MIT](LICENSE). The packaged extension also includes the .NET Compiler Platform (Roslyn), under its own [MIT license](extension/agent/THIRD-PARTY-NOTICES.txt).
