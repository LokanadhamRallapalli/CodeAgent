# Use Case Coder user guide

Last updated: December 22, 2026

Use Case Coder is a VS Code extension that turns a business use case into a spec, code, tests and a review. You approve file changes and commands before they happen.

This guide covers version 0.4.0, an early version. It has been tested with simulated Claude replies and a simulated Kafka broker, but not yet with the live Claude API, inside VS Code, or with a real Kafka cluster. Start with a test folder.

## What you need

| Item | Needed for |
| --- | --- |
| VS Code 1.90 or later | Everything |
| .NET 10 or later | Everything; the agent runs on it |
| Node.js 22 or later | Building the extension from source |
| Claude API key | Every task except C# Avro schemas and plain microservices |
| Docker | Only for running a generated microservice with Kafka on your computer |

## Install and set up

If someone gave you a `.vsix` file, skip to step 3.

1. Download or clone the [CodeAgent repository](https://github.com/LokanadhamRallapalli/CodeAgent).
2. In its `extension` folder, run `npm run package`. This creates a `.vsix` file in the same folder.
3. In VS Code, open **Extensions**, choose **… > Install from VSIX…**, and pick the file.
4. Open the folder you want to work in, and trust it when VS Code asks. The extension stays off in untrusted folders.
5. Click the **Use Case Coder** icon in the Activity Bar.
6. Choose **Set API key** and paste a key from the Claude Console. Skip this if you only want C# Avro schemas or plain microservices.

The key is kept in VS Code’s secret storage. To delete it, open the Command Palette and run **Use Case Coder: Remove API Key**.

## Your first run

Start with a spec: it writes no code, so it is a cheap way to check your setup.

1. Open an empty test folder.
2. Under **What to do**, choose **Write a spec**.
3. Under **Start from a template**, choose **Approval workflow**.
4. Replace the parts in square brackets, such as `[amount]`, with real values.
5. Choose **Run**.
6. When the diff opens, read it and choose **Apply** in the panel.

The spec is saved in `docs/use-cases`. To turn it into an app, choose **Build an app**, pick the file under **Spec**, and choose **Run** again.

**Stop** ends a run at any time. Changes you already applied are kept.

## Choose a task

Pick a task under **What to do**. **Full run** suits a new idea; the others do one step.

| Task | Use it when | What you get |
| --- | --- | --- |
| Full run: spec, code, review | You have an idea and want working software | A spec, code with tests, and a review |
| Write a spec | You want to agree on the rules first | A file in `docs/use-cases` |
| Build an app | You have a spec or a clear use case | A new app with tests |
| Change existing code | The app exists and needs something new | Changes in your project’s own style |
| Add BDD tests to existing code | The app exists but its behavior isn’t tested | Given / When / Then scenarios that run |
| Create a microservice | You need a new service with an API and Kafka | A .NET service in `services` |
| Kafka Avro schema from a class | You need a schema for a Kafka message | An `.avsc` file in `schemas` |
| Review code against the rules | You want to know whether the code meets the rules | A report in `docs/reviews` |

This is how a full run works. No code is written until you approve the spec:

```mermaid
flowchart TD
    spec["Claude writes a spec"] --> check{"You check the spec"}
    check -- "Build from this spec" --> build["Code and tests; you approve the changes"]
    check -- "Stop here" --> stop["Stop; the spec is kept"]
    build --> review["Review of each rule"]
    review --> result["Result: files and test coverage"]
```

In a full run, you can edit and save the spec before choosing **Build from this spec**.

## Write a good use case

Name the rules, limits and exceptions, because the agent turns them into tests. The six templates give you this shape:

```text
Goal: Invoices are approved by the right person before we pay them.
People: requester, manager, finance
Steps: submit an invoice; send it to the approver; approve or reject; notify the requester
Rules: invoices over $5,000 need a manager; nobody approves their own invoice
Data: supplier, amount, status, decision history
Exceptions: an invoice with a supplier and number we already have is refused
```

You can also select text in any open file, right-click, and choose **Use Selection as Use Case**.

## Trace rules to tests

Each acceptance criterion gets an ID, such as `INV-AC-1`, and its test carries the same ID. When a run ends, the panel lists criteria that no test mentions. A listed test shows only that a test exists, so still read the important ones.

**Test style** decides how tests are written:

- **Standard tests** put the ID in the test name, such as `INV_AC_1_Rejects_amount_over_limit`.
- **BDD** writes scenarios that business users can read and approve.

```text
@INV-AC-1
Scenario Outline: Large invoices need a manager
  Given an invoice for <amount>
  When it is submitted
  Then it is sent to <approver>

  Examples:
    | amount  | approver |
    | 5000.00 | finance  |
    | 5000.01 | manager  |
```

The agent keeps the BDD tool your project already has. Otherwise it uses Reqnroll for .NET, Cucumber for JavaScript, TypeScript and Java, or pytest-bdd for Python.

## Create a Kafka Avro schema

Right-click a class file and choose **Generate Kafka Avro Schema**, then choose **Run**. You can also pick **Kafka Avro schema from a class** and paste the class.

C# classes are converted by code on your computer, with no API key or cost. For Java, Kotlin, TypeScript, Python or another language, Claude does the conversion.

Check these before you apply a schema:

- **Decimals:** put `[Precision(18, 2)]` on money properties. Without it, the schema assumes 18 digits with 4 decimals.
- **Enums:** include an `Unknown` value, so older consumers don’t fail when you add a value later.
- **Field names:** use `[DataMember(Name = "...")]` to rename a field, or `[JsonIgnore]` to leave one out.
- **Unsupported types:** `object`, tuples, abstract classes and generic classes are refused with a reason.

If the schema file already exists, the panel compares the two versions before you save:

| Result | Meaning |
| --- | --- |
| FULL | Old and new consumers can read all messages |
| BACKWARD | New consumers can read old messages, but not the reverse |
| FORWARD | Old consumers can read new messages, but not the reverse |
| NONE | Neither can read all of the other’s messages |

FORWARD and NONE always need your approval, even after **Apply all in this run**. The comparison uses only the file on your disk. The extension doesn’t register schemas, and your Schema Registry may have stricter rules.

## Create a microservice

You get a .NET 10 service with a web API, Kafka messages, tests and Docker files.

1. Choose **Create a microservice**.
2. Enter a **Service name** that starts with a capital letter, such as `OrderService`.
3. Paste a C# class. It needs a property named `Id` (or `OrderId` for a class named `Order`) of type `Guid`, `string`, `int` or `long`.
4. Leave **Business use case** empty for a plain service, or fill it in to have Claude add your rules. Claude needs the API key.
5. Choose **Run**, look through the file list, and choose **Create all**.
6. Choose **Run once** for `dotnet test`. It downloads the packages, builds the service and runs its tests.

Run these commands in the new folder, such as `services/OrderService`:

| To | Command | Address |
| --- | --- | --- |
| Run without Kafka (messages are only logged) | `dotnet run --project src/OrderService` | `http://localhost:5080` |
| Run with Kafka and Schema Registry | `docker compose up --build` | `http://localhost:8080` |

The file `requests.http` has example calls.

**Before production, fix two things:** data is kept in memory and lost on restart, including unsent messages, and the API has no sign-in. Connect a database and add authentication first. The service’s README lists the remaining steps.

## Approve changes safely

Commit your work to Git before each run, so you can undo everything.

| You are asked to approve | Choice that covers more | What it covers |
| --- | --- | --- |
| A file change, shown as a diff | Apply all in this run | Later file changes, except in `.vscode`, `.github` and `.husky`, and except breaking schema changes |
| A command | Always run this exact command | The same command again, in this run only |
| A spec, in a full run | None | The agent starts building |
| New microservice files | None | All listed files; existing files are never overwritten |

**Read each command before you run it.** An approved command has your own permissions and can reach outside the open folder.

## What is sent to Claude

Tasks that use Claude send your use case, the files the agent reads, and command output to the Claude API. Check your company’s rules before using it on work code. C# Avro schemas and plain microservices send nothing to Claude.

The agent’s file tools stay inside the open folder. They refuse `.git`, links, and common secret files such as `.env` and `.pem`. Secrets inside ordinary files aren’t detected, so keep them out of your code.

## Settings and cost

Claude usage is billed to your API account, separately from a Claude subscription. The panel shows the tokens used at the end of each completed run.

To spend less, write a spec before building, switch to Claude Sonnet 5.6, or lower the turn limit. Open VS Code settings and search for `useCaseCoder`:

| Setting | Default | What it does |
| --- | --- | --- |
| `useCaseCoder.model` | `claude-opus-5-6` | The Claude model. `claude-sonnet-5-6` costs less |
| `useCaseCoder.maxTurns` | 80 | Most model calls in each step, from 5 to 300 |
| `useCaseCoder.commandTimeoutSeconds` | 300 | Stops a command after this many seconds |
| `useCaseCoder.dotnetPath` | `dotnet` | Where to find .NET, if VS Code can’t |
| `useCaseCoder.apiBaseUrl` | `https://api.anthropic.com` | Where your key and code are sent. Change it only for a gateway you trust |

## Troubleshooting

| Message or problem | What to do |
| --- | --- |
| **Run** is unavailable | Open a folder |
| The extension doesn’t appear | Trust the folder; the extension is off in untrusted ones |
| “The dotnet command was not found” | Install [.NET 10](https://dotnet.microsoft.com/download) and restart VS Code, or set `useCaseCoder.dotnetPath` |
| “The API key was rejected” | Run **Use Case Coder: Set API Key** again |
| “Stopped at the limit of 80 turns” | Split the use case into smaller parts, or raise `useCaseCoder.maxTurns`. Files you approved are kept |
| “The conversation got too long” | Split the use case into smaller parts |
| “The file changed while waiting for approval” | Nothing was overwritten. The agent reads the file again |
| “Several classes could be the message” | Enter one of the listed names under **Class name** |
| “The type … wasn’t found” | Paste that class too, or open the folder that contains it |
| “… already exists” when creating a microservice | Choose another name, or use **Change existing code** |
| The build or its tests failed | Open the command output in the panel. A failed package download usually means no access to nuget.org |

For anything else, open an issue in the [CodeAgent repository](https://github.com/LokanadhamRallapalli/CodeAgent/issues) with the message and the task you chose. Leave out API keys and private code, because the repository is public.
