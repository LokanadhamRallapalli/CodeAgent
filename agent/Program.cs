using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using UseCaseAgent;

// The extension starts one process per run, sends "run", then answers approvals. The API key
// arrives over stdin, so it never appears in the environment or the process list.
var host = new StdioHost();
using var input = new StreamReader(Console.OpenStandardInput(), new UTF8Encoding(false));
using var cancel = new CancellationTokenSource();
Task? run = null;

while (true)
{
    var read = input.ReadLineAsync();
    if (run is not null && await Task.WhenAny(read, run) == run) break;
    var line = await read;
    if (line is null) break; // the editor closed
    JsonObject? message;
    try { message = JsonNode.Parse(line) as JsonObject; } catch (JsonException) { continue; }
    switch ((string?)message?["method"])
    {
        case "run" when run is null: run = RunAsync(message!); break;
        case "answer": host.Resolve((string?)message!["id"] ?? "", (string?)message["decision"]); break;
        case "cancel": cancel.Cancel(); break;
    }
}
cancel.Cancel();
if (run is not null) await run;
Environment.Exit(0); // a blocked stdin read must not keep the process alive

async Task RunAsync(JsonObject p)
{
    await Task.Yield();
    void Fail(string text) => host.Send(new JsonObject { ["type"] = "error", ["text"] = text });
    try
    {
        var bdd = (bool?)p["bdd"] == true || (string?)p["mode"] == "bdd";
        var guard = new PathGuard((string?)p["workspace"] ?? throw new ToolException("No workspace folder."));
        var tools = new Tools(guard, host, TimeSpan.FromSeconds((int?)p["commandTimeout"] ?? 300), bdd);
        static string? Filled(JsonNode? n) => (string?)n is { } s && s.Trim() != "" ? s.Trim() : null;
        var avro = (string?)p["mode"] == "avro" ? new AvroRequest(Filled(p["classPath"]), Filled(p["className"]), Filled(p["avroNamespace"])) : null;
        if (avro is not null && (string?)p["language"] == "csharp")
        {
            await AgentRunner.GenerateAvroAsync(avro, (string?)p["useCase"] ?? "", tools, guard, host, cancel.Token);
            return;
        }
        string? serviceFolder = null;
        if ((string?)p["mode"] == "microservice")
        {
            var source = new AvroRequest(Filled(p["classPath"]), Filled(p["className"]), Filled(p["avroNamespace"]), Filled(p["serviceName"]));
            var scaffoldOnly = Filled(p["useCase"]) is null && Filled(p["specPath"]) is null;
            serviceFolder = await AgentRunner.GenerateServiceAsync(source, (string?)p["classText"] ?? "", scaffoldOnly, tools, guard, host, cancel.Token);
            if (scaffoldOnly) return;
        }
        var client = new ClaudeClient(
            (string?)p["apiKey"] ?? "", (string?)p["baseUrl"] ?? "https://api.anthropic.com",
            (string?)p["model"] ?? "claude-opus-5-6", (int?)p["maxTokens"] ?? 16000,
            text => host.Send(new JsonObject { ["type"] = "log", ["text"] = text }));
        await new AgentRunner(client, tools, guard, host).RunAsync(new RunRequest(
            (string?)p["mode"] ?? "", (string?)p["useCase"] ?? "", (string?)p["specPath"], (int?)p["maxTurns"] ?? 80, bdd, avro, serviceFolder), cancel.Token);
    }
    catch (OperationCanceledException) { host.Send(new JsonObject { ["type"] = "stopped" }); }
    catch (Exception e) when (e is ToolException or ApiException) { Fail(e.Message); }
    catch (Exception e) { Fail("Unexpected problem: " + e.Message); }
}
