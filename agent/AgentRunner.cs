using System.Text.Json.Nodes;

namespace UseCaseAgent;

public sealed record RunRequest(string Mode, string UseCase, string? SpecPath, int MaxTurns, bool Bdd = false, AvroRequest? Avro = null, string? ServiceFolder = null);

public sealed record AvroRequest(string? ClassPath, string? ClassName, string? Namespace, string? ServiceName = null);

/// <summary>Runs one or more stages. Each stage is a fresh conversation: ask the model, run its tools, repeat.</summary>
public sealed class AgentRunner(IModel model, Tools tools, PathGuard guard, IHost host)
{
    private long _input, _output;

    public async Task RunAsync(RunRequest request, CancellationToken ct)
    {
        var spec = string.IsNullOrWhiteSpace(request.SpecPath) ? null : request.SpecPath;
        if (spec is not null && !File.Exists(guard.Resolve(spec))) throw new ToolException("The spec file wasn't found: " + spec);
        if (spec is null && request.Avro?.ClassPath is null && string.IsNullOrWhiteSpace(request.UseCase)) throw new ToolException("Describe a use case or choose a spec.");

        switch (request.Mode)
        {
            case "spec": await StageAsync(Stage.Spec, request, spec, ct); break;
            case "build": await CodeAsync(Stage.Build, request, spec, ct); break;
            case "change": await CodeAsync(Stage.Change, request, spec, ct); break;
            case "bdd": await CodeAsync(Stage.Bdd, request, spec, ct); break;
            case "avro": await StageAsync(Stage.Avro, request, null, ct); break;
            case "microservice": await CodeAsync(Stage.Microservice, request, spec, ct); break;
            case "review": await StageAsync(Stage.Review, request, spec, ct); break;
            case "full":
                if (spec is null)
                {
                    spec = await WriteSpecAsync(request, ct);
                    // The person signs off the spec before any code is written. They can edit it first.
                    if (await host.AskAsync(new JsonObject { ["kind"] = "spec", ["path"] = spec }, ct) == Decision.Reject)
                    {
                        Finish(request, spec, "Stopped after the spec. No code was written.");
                        return;
                    }
                }
                await CodeAsync(Stage.Build, request, spec, ct);
                await StageAsync(Stage.Review, request, spec, ct);
                break;
            default: throw new ToolException("Unknown mode: " + request.Mode);
        }
        Finish(request, spec, "Finished.");
    }

    /// <summary>The C# path: no model, no API key and no cost.</summary>
    public static async Task GenerateAvroAsync(AvroRequest avro, string code, Tools tools, PathGuard guard, IHost host, CancellationToken ct)
    {
        void Say(string text) => host.Send(new JsonObject { ["type"] = "text", ["text"] = text });
        host.Send(new JsonObject { ["type"] = "stage", ["stage"] = "avro" });
        if (avro.ClassPath is null && string.IsNullOrWhiteSpace(code)) throw new ToolException("Paste a class or choose a file.");
        var generator = new AvroGenerator(guard);
        var result = avro.ClassPath is not null
            ? generator.FromFile(avro.ClassPath, avro.ClassName, avro.Namespace)
            : generator.FromText(code, avro.ClassName, avro.Namespace);
        if (result.Notes.Count > 0) Say("Please check:\n" + string.Join('\n', result.Notes.Select(n => "• " + n)));
        Say(await tools.WriteAsync(Stage.Avro, $"{Prompts.SchemaFolder}/{result.FullName}.avsc", result.Json, ct));
        host.Send(new JsonObject
        {
            ["type"] = "done", ["text"] = "Finished.", ["inputTokens"] = 0, ["outputTokens"] = 0,
            ["files"] = new JsonArray(tools.ChangedFiles.Select(f => (JsonNode)f).ToArray()),
        });
    }

    /// <summary>Creates the service from templates, then offers to build and test it. Returns its folder.</summary>
    public static async Task<string> GenerateServiceAsync(AvroRequest source, string code, bool last, Tools tools, PathGuard guard, IHost host, CancellationToken ct)
    {
        void Say(string text) => host.Send(new JsonObject { ["type"] = "text", ["text"] = text });
        host.Send(new JsonObject { ["type"] = "stage", ["stage"] = "scaffold" });
        var service = Microservice.Create(guard, source.ServiceName, source, code);
        if (service.Notes.Count > 0) Say("Please check:\n" + string.Join('\n', service.Notes.Select(n => "• " + n)));
        await tools.CreateAllAsync(service.Folder, service.Files, ct);
        Say($"Created {service.Files.Count} files in {service.Folder}.");
        try
        {
            var result = await tools.CommandAsync($"dotnet test {service.Folder}", "Download the packages, build the service and run its tests.", ct);
            if (!result.StartsWith("Exit code 0\n")) Say("The build or its tests failed, so the service isn't ready yet. Open the command output for the reason.");
        }
        catch (ToolException e) { Say(e.Message); }
        if (last)
        {
            Say("Before production: replace the in-memory storage with a database and add sign-in to the API. The README lists the steps.");
            host.Send(new JsonObject
            {
                ["type"] = "done", ["text"] = "Finished.", ["inputTokens"] = 0, ["outputTokens"] = 0,
                ["files"] = new JsonArray(service.Files.Keys.Where(f => f.EndsWith("README.md") || f.Contains("/Contracts/") || f.EndsWith("Endpoints.cs")).Select(f => (JsonNode)f).ToArray()),
            });
        }
        return service.Folder;
    }

    private async Task<string> WriteSpecAsync(RunRequest request, CancellationToken ct)
    {
        var before = tools.ChangedFiles.ToHashSet();
        await StageAsync(Stage.Spec, request, null, ct);
        return tools.ChangedFiles.Except(before).FirstOrDefault(f => f.StartsWith(Prompts.SpecFolder + "/"))
            ?? throw new ToolException("No spec was saved, so the run stopped before writing code.");
    }

    private Task CodeAsync(Stage stage, RunRequest request, string? spec, CancellationToken ct) =>
        StageAsync(stage, request, spec, ct, () =>
        {
            if (spec is null) return null;
            var result = Coverage.Check(guard, spec, Bdd(request));
            return result.Missing.Count == 0 ? null
                : $"Automatic check: no {(Bdd(request) ? "runnable Gherkin scenario is tagged with" : "test names")} these acceptance criteria: {string.Join(", ", result.Missing)}. "
                  + "Add the missing tests, or explain why one can't be tested.";
        });

    private async Task StageAsync(Stage stage, RunRequest request, string? spec, CancellationToken ct, Func<string?>? finalCheck = null)
    {
        host.Send(new JsonObject { ["type"] = "stage", ["stage"] = stage.ToString().ToLowerInvariant() });
        var messages = new JsonArray(User(Text(stage == Stage.Avro
            ? Prompts.AvroTask(request.UseCase, request.Avro?.ClassPath, request.Avro?.ClassName, request.Avro?.Namespace)
            : (request.ServiceFolder is null ? "" : $"The new microservice is in {request.ServiceFolder}.\n\n") + Prompts.Task(request.UseCase, spec, stage == Stage.Review))));
        var definitions = Tools.Definitions(stage);
        var system = Prompts.System(stage, Bdd(request));

        for (var turn = 1; turn <= request.MaxTurns; turn++)
        {
            ct.ThrowIfCancellationRequested();
            host.Send(new JsonObject { ["type"] = "thinking" });
            var reply = await model.SendAsync(system, definitions, messages, ct);
            Count(reply["usage"]);

            var content = reply["content"] as JsonArray ?? [];
            foreach (var block in content)
                if ((string?)block?["type"] == "text" && (string?)block["text"] is { Length: > 0 } text)
                    host.Send(new JsonObject { ["type"] = "text", ["text"] = text });

            var stop = (string?)reply["stop_reason"];
            if (stop == "refusal") throw new ToolException("The model declined this request.");
            if (stop == "model_context_window_exceeded")
                throw new ToolException("The conversation got too long. Split the use case into smaller parts.");

            // Keep the reply exactly as received; the API checks thinking blocks when it comes back.
            if (content.Count > 0) messages.Add((JsonNode)new JsonObject { ["role"] = "assistant", ["content"] = content.DeepClone() });
            var calls = content.OfType<JsonObject>().Where(b => (string?)b["type"] == "tool_use").ToList();

            if (calls.Count > 0)
            {
                var results = new JsonArray();
                foreach (var call in calls)
                    results.Add((JsonNode)(stop == "max_tokens"
                        ? Result(call, "Your reply was cut off, so this call wasn't run. Write the file in smaller parts.", true)
                        : await CallAsync(stage, call, ct)));
                messages.Add((JsonNode)new JsonObject { ["role"] = "user", ["content"] = results });
                continue;
            }
            if (stop == "pause_turn") continue;
            if (stop == "max_tokens")
            {
                messages.Add((JsonNode)User(Text("Continue from where you stopped.")));
                continue;
            }
            if (finalCheck?.Invoke() is { } problem && content.Count > 0)
            {
                finalCheck = null; // ask once; the result is reported either way
                host.Send(new JsonObject { ["type"] = "log", ["text"] = problem });
                messages.Add((JsonNode)User(Text(problem)));
                continue;
            }
            return;
        }
        throw new ToolException($"Stopped at the limit of {request.MaxTurns} turns. Files already approved were kept.");
    }

    private async Task<JsonObject> CallAsync(Stage stage, JsonObject call, CancellationToken ct)
    {
        var name = (string?)call["name"] ?? "";
        var input = call["input"] as JsonObject ?? [];
        host.Send(new JsonObject
        {
            ["type"] = "tool", ["name"] = name,
            ["detail"] = ((input["path"] ?? input["pattern"] ?? input["command"] ?? input["spec_path"]) as JsonValue)?.ToString() ?? "",
        });
        try { return Result(call, await tools.RunAsync(stage, name, input, ct), false); }
        catch (Exception e) when (e is ToolException or IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            host.Send(new JsonObject { ["type"] = "toolError", ["text"] = e.Message });
            return Result(call, e.Message, true);
        }
    }

    private static bool Bdd(RunRequest r) => r.Bdd || r.Mode == "bdd";

    private void Finish(RunRequest request, string? spec, string message)
    {
        spec ??= tools.ChangedFiles.FirstOrDefault(f => f.StartsWith(Prompts.SpecFolder + "/"));
        var done = new JsonObject
        {
            ["type"] = "done", ["text"] = message, ["inputTokens"] = _input, ["outputTokens"] = _output,
            ["files"] = new JsonArray(tools.ChangedFiles.Order().Select(f => (JsonNode)f).ToArray()),
        };
        if (spec is not null && File.Exists(guard.Resolve(spec)))
        {
            var c = Coverage.Check(guard, spec, Bdd(request));
            done["coverage"] = new JsonObject
            {
                ["spec"] = spec, ["covered"] = c.Covered.Count, ["total"] = c.Total, ["bdd"] = Bdd(request),
                ["missing"] = new JsonArray(c.Missing.Select(m => (JsonNode)m).ToArray()),
            };
        }
        host.Send(done);
    }

    private void Count(JsonNode? usage)
    {
        long N(string key) => usage?[key] is JsonValue v && v.TryGetValue<long>(out var n) ? n : 0;
        _input += N("input_tokens") + N("cache_creation_input_tokens") + N("cache_read_input_tokens");
        _output += N("output_tokens");
    }

    private static JsonObject Text(string text) => new() { ["type"] = "text", ["text"] = text };
    private static JsonObject User(JsonObject block) => new() { ["role"] = "user", ["content"] = new JsonArray(block) };
    private static JsonObject Result(JsonObject call, string text, bool error)
    {
        var r = new JsonObject { ["type"] = "tool_result", ["tool_use_id"] = (string?)call["id"], ["content"] = text };
        if (error) r["is_error"] = true;
        return r;
    }
}
