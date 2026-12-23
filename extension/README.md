# Use Case Coder

A coding agent for VS Code that works from business use cases. The agent is written in C# and uses Claude.

## What it does

| Choice | Result |
|---|---|
| Full run | Writes a spec, waits for your approval, builds code and tests, then reviews the result |
| Write a spec | `docs/use-cases/<name>.md` with rules, user stories and acceptance criteria |
| Build an app | A new app with tests |
| Change existing code | The use case added to your current project |
| Add BDD tests to existing code | Gherkin scenarios and step code. Production code should stay unchanged; check the diffs |
| Create a microservice | A .NET 10 service in `services/<name>` with an API, Kafka, Avro, tests and Docker files |
| Kafka Avro schema from a class | `schemas/<name>.avsc`, checked and compared with the previous version |
| Review code against the rules | `docs/reviews/<name>.md` with evidence for each rule |

Every acceptance criterion gets an ID such as `INV-AC-1`, and tests carry the same ID (`INV_AC_1_...`).
At the end the agent reports which criteria no test names. A named test isn't proof that the test is right, so still review it.

## BDD tests

Set **Test style** to **BDD**. The spec then has its acceptance criteria as Gherkin scenarios, which you approve before any code is written:

    @INV-AC-1
    Scenario Outline: Large invoices need a manager
      Given an invoice for <amount>
      When it is submitted
      Then it is sent to <approver>

      Examples:
        | amount  | approver |
        | 5000.00 | finance  |
        | 5000.01 | manager  |

The agent copies these into `.feature` files and writes the step code. It keeps the BDD tool you already use, or picks
Reqnroll (.NET), Cucumber (JavaScript, TypeScript, Java) or pytest-bdd (Python).
In this mode a criterion counts as covered only when a scenario with steps carries its tag and isn't tagged `@ignore`, `@skip` or `@wip`.
Scenarios must use the English Gherkin keywords.

## Kafka Avro schemas

Right-click a class file and choose **Generate Kafka Avro Schema**, or pick **Kafka Avro schema from a class** and paste the class.

- **C#** classes, records and structs are converted by code: no API key, no cost, nothing sent anywhere. Types the class uses are found in the open folder.
- **Other languages** are converted by Claude, and the result goes through the same checks.

| C# | Avro |
|---|---|
| `string`, `bool`, `int`, `long`, `float`, `double`, `byte[]` | the matching type |
| `decimal` | `decimal` on bytes. Size comes from `[Precision(18, 2)]` or `[Column(TypeName = "decimal(18,2)")]`; otherwise 18,4 |
| `Guid` | `uuid` |
| `DateTime`, `DateTimeOffset` | `timestamp-millis` (UTC) |
| `DateOnly`, `TimeOnly` | `date`, `time-millis` |
| enum, nested class | enum, record |
| lists and arrays, `Dictionary<string, T>` | array, map |
| anything with `?` | union with null, default null |

Use `[DataMember(Name = "...")]` to rename a field and `[JsonIgnore]` or `[IgnoreDataMember]` to leave one out.
`object`, tuples, abstract types and generic classes are refused with a reason.

If the schema file already exists, you see whether old and new messages stay compatible before you save. Breaking changes always need approval.
The check compares two files on disk. Your Schema Registry may have other versions or stricter rules, and the extension doesn't register schemas.

In .NET, Confluent's Avro serializer needs classes generated from the schema with `avrogen`, or `GenericRecord`; your original class won't work directly.
Generated classes take the schema's namespace, so set an Avro namespace that differs from your own code's.

## Microservices

Choose **Create a microservice**, enter a name such as `OrderService`, and paste a C# class or right-click its file first.
The class needs a property named `Id` (or `OrderId`) of type `Guid`, `string`, `int` or `long`. Without a class you get example fields.

The service has:

- `POST`, `GET` by ID and `GET` list, with validation from your attributes, such as `[Range]`
- an outbox: messages wait while Kafka is down and are then sent in order
- an optional consumer with retries and a dead-letter topic
- health checks, tests, a Dockerfile and a Compose file with Kafka and Schema Registry

You approve all files at once, then `dotnet test`. This part needs no API key. If you also give a use case or spec, Claude then adds it to the service.

Before production, replace the in-memory storage and add sign-in. The service's README lists every step.

## You need

- VS Code 1.90 or later
- .NET 10 or later
- A Claude API key (not for C# Avro schemas or plain microservices). Usage is billed to your API account, separately from a Claude subscription.

## Install

1. In VS Code, open Extensions, choose **…**, then **Install from VSIX…** and pick the `.vsix` file.
2. Open the folder you want to work in and trust it.
3. Click the Use Case Coder icon in the Activity Bar, then **Set API key**.
4. Choose a template or type a use case, then **Run**.

You can also select text in any file, right-click, and choose **Use Selection as Use Case**.

## Safety

- You see a diff before each file change. **Apply all in this run** skips later diffs, except for `.vscode`, `.github` and `.husky` files.
- You approve each command. Creating a microservice asks once for all of its new files and never overwrites existing ones. An approved command runs with your own permissions and isn't limited to the folder, so read it first.
- The agent's file tools stay inside the open folder and refuse `.git`, links, and common secret files such as `.env` and `.pem`.
- The files the agent reads and the command output are sent to the Claude API.
- Commit your work to Git before a run, so you can undo everything.

## Build it yourself

    cd extension
    npm run package        # builds the agent and creates the .vsix
    npm test               # needs the build above
    cd ..
    dotnet run --project agent-tests
