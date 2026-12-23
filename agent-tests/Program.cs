using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using UseCaseAgent;

// Plain console tests, so the project builds without any packages.
int passed = 0, failed = 0;
async Task Test(string name, Func<string, Task> body)
{
    var dir = Directory.CreateTempSubdirectory("ucc-").FullName;
    try { await body(dir); passed++; Console.WriteLine("ok   " + name); }
    catch (Exception e) { failed++; Console.WriteLine($"FAIL {name}: {e.Message}"); }
    finally { Directory.Delete(dir, true); }
}
void Is(bool ok, string what) { if (!ok) throw new Exception(what); }
async Task<string> Throws(Func<Task> f) { try { await f(); } catch (ToolException e) { return e.Message; } throw new Exception("expected a refusal"); }
Tools Make(string dir, IHost h, int seconds = 20) => new(new PathGuard(dir), h, TimeSpan.FromSeconds(seconds));
JsonObject J(string s) => JsonNode.Parse(s)!.AsObject();
var none = CancellationToken.None;

await Test("paths outside the workspace, secrets, .git and links are refused", async dir =>
{
    var g = new PathGuard(dir);
    foreach (var p in new[] { "../x", "/etc/passwd", "a/../../x", "C:/x", ".git/config", ".env", "a/.env.local", "k.pem", "x/id_rsa", "..\\x", ".git./x" })
        await Throws(() => { g.Resolve(p); return Task.CompletedTask; });
    Directory.CreateSymbolicLink(Path.Combine(dir, "link"), "/etc");
    await Throws(() => { g.Resolve("link/hosts"); return Task.CompletedTask; });
    g.Resolve(".env.example"); g.Resolve("src/a.cs");
    // A sibling folder sharing the name prefix is outside too.
    await Throws(() => { g.Resolve("../" + Path.GetFileName(dir) + "2/x"); return Task.CompletedTask; });
});
await Test("listing and search skip secrets and dependencies", async dir =>
{
    Directory.CreateDirectory(dir + "/node_modules"); File.WriteAllText(dir + "/node_modules/a.js", "needle");
    File.WriteAllText(dir + "/.env", "needle=1"); File.WriteAllText(dir + "/a.cs", "x\nneedle");
    var t = Make(dir, new FakeHost());
    Is(await t.RunAsync(Stage.Build, "list_files", J("""{"path":"."}"""), none) == "a.cs", "list");
    Is(await t.RunAsync(Stage.Build, "search_code", J("""{"pattern":"needle"}"""), none) == "a.cs:2: needle", "search");
});
await Test("a rejected change isn't written; an approved one is", async dir =>
{
    var h = new FakeHost(Decision.Reject, Decision.Approve);
    var t = Make(dir, h); var w = J("""{"path":"src/a.txt","content":"hi"}""");
    await Throws(() => t.RunAsync(Stage.Build, "write_file", w, none));
    Is(!File.Exists(dir + "/src/a.txt"), "was written");
    await t.RunAsync(Stage.Build, "write_file", w, none);
    Is(File.ReadAllText(dir + "/src/a.txt") == "hi", "not written");
});
await Test("apply all still asks for .vscode and for commands", async dir =>
{
    var h = new FakeHost(Decision.ApproveAll, Decision.Approve, Decision.Reject);
    var t = Make(dir, h);
    await t.RunAsync(Stage.Build, "write_file", J("""{"path":"a","content":"1"}"""), none);
    await t.RunAsync(Stage.Build, "write_file", J("""{"path":"b","content":"1"}"""), none);
    Is(h.Asked.Count == 1, "b should not ask");
    await t.RunAsync(Stage.Build, "write_file", J("""{"path":".vscode/tasks.json","content":"1"}"""), none);
    Is(h.Asked.Count == 2, ".vscode should ask");
    await Throws(() => t.RunAsync(Stage.Build, "run_command", J("""{"command":"touch no","reason":"r"}"""), none));
    Is(h.Asked.Count == 3 && !File.Exists(dir + "/no"), "command ran");
});
await Test("edits need one exact match and keep CRLF and BOM", async dir =>
{
    var f = dir + "/a.txt";
    File.WriteAllText(f, "one\r\ntwo\r\none\r\n", new UTF8Encoding(true));
    var t = Make(dir, new FakeHost(Decision.ApproveAll));
    await Throws(() => t.RunAsync(Stage.Build, "edit_file", J("""{"path":"a.txt","old_text":"one","new_text":"x"}"""), none));
    await t.RunAsync(Stage.Build, "edit_file", J("""{"path":"a.txt","old_text":"one\ntwo","new_text":"1\n2"}"""), none);
    var b = File.ReadAllBytes(f);
    Is(b[0] == 0xEF && Encoding.UTF8.GetString(b, 3, b.Length - 3) == "1\r\n2\r\none\r\n", "bytes changed");
});
await Test("a file changed during approval isn't overwritten", async dir =>
{
    File.WriteAllText(dir + "/a", "old");
    var h = new FakeHost(Decision.Approve) { OnAsk = _ => File.WriteAllText(dir + "/a", "mine") };
    await Throws(() => Make(dir, h).RunAsync(Stage.Build, "write_file", J("""{"path":"a","content":"agent"}"""), none));
    Is(File.ReadAllText(dir + "/a") == "mine", "overwritten");
});
await Test("spec and review steps can't touch code; spec can't run commands", async dir =>
{
    var h = new FakeHost(); var t = Make(dir, h);
    await Throws(() => t.RunAsync(Stage.Spec, "write_file", J("""{"path":"a.cs","content":"1"}"""), none));
    await Throws(() => t.RunAsync(Stage.Review, "write_file", J("""{"path":"docs/use-cases/a.md","content":"1"}"""), none));
    await Throws(() => t.RunAsync(Stage.Spec, "run_command", J("""{"command":"ls","reason":""}"""), none));
    Is(h.Asked.Count == 0, "asked");
});
await Test("commands report exit codes, time out, and don't hang on leftover children", async dir =>
{
    var t = Make(dir, new FakeHost(Decision.Approve, Decision.Approve, Decision.Approve), 2);
    var r = await t.RunAsync(Stage.Build, "run_command", J("""{"command":"echo hi; echo bad >&2; exit 3","reason":""}"""), none);
    Is(r.StartsWith("Exit code 3") && r.Contains("hi") && r.Contains("bad"), r);
    var clock = System.Diagnostics.Stopwatch.StartNew();
    Is((await Throws(() => t.RunAsync(Stage.Build, "run_command", J("""{"command":"sleep 30","reason":""}"""), none))).Contains("Stopped after"), "timeout");
    await t.RunAsync(Stage.Build, "run_command", J("""{"command":"sleep 20 & echo x","reason":""}"""), none);
    Is(clock.Elapsed.TotalSeconds < 8, "hung");
});
await Test("coverage matches IDs across formats", dir =>
{
    Directory.CreateDirectory(dir + "/tests");
    File.WriteAllText(dir + "/s.md", "INV-AC-1 x\nINV-AC-02 y\nINV-AC-10 z");
    File.WriteAllText(dir + "/tests/T.cs", "void INV_AC_01_Works(){} void INV_AC_10_B(){}");
    File.WriteAllText(dir + "/src.cs", "// INV-AC-2");
    var c = Coverage.Check(new PathGuard(dir), "s.md");
    Is(c.Covered.SequenceEqual(["INV-AC-1", "INV-AC-10"]) && c.Missing.SequenceEqual(["INV-AC-2"]), string.Join(",", c.Covered) + "|" + string.Join(",", c.Missing));
    return Task.CompletedTask;
});
await Test("BDD coverage counts only tagged scenarios that would run", async dir =>
{
    const string f = "@INV-AC-9\nFeature: A\n  # @INV-AC-8\n  @INV-AC-1 @slow\n  @INV-AC-2 # note @INV-AC-7\n  Scenario: a\n    Given x\n    \"\"\"\n    @INV-AC-6\n    \"\"\"\n"
        + "  @INV-AC-3 @ignore\n  Scenario: b\n    Given x\n  @INV-AC-4\n  Scenario: empty\n  @INV-AC-5\r\n  Scenario Outline: c\r\n    When <v>\r\n    @INV-AC-10\n    Examples:\n      | v |\n";
    Is(Coverage.ScenarioIds(f).Order().SequenceEqual(["INV-AC-1", "INV-AC-2", "INV-AC-5"]), string.Join(",", Coverage.ScenarioIds(f)));
    Is(Coverage.ScenarioIds("@wip\nFeature: A\n@INV-AC-1\nScenario: a\nGiven x").Count == 0, "feature-level skip");
    Directory.CreateDirectory(dir + "/tests");
    File.WriteAllText(dir + "/s.md", "INV-AC-1 INV-AC-2"); File.WriteAllText(dir + "/tests/T.cs", "INV_AC_2");
    File.WriteAllText(dir + "/a.feature", "Feature: A\n@INV-AC-1\nScenario: a\nGiven x");
    var g = new PathGuard(dir);
    Is(Coverage.Check(g, "s.md", true).Missing.SequenceEqual(["INV-AC-2"]) && Coverage.Check(g, "s.md").Missing.Count == 0, "modes");
    await Task.CompletedTask;
});
await Test("BDD guidance reaches each step only when asked for", _ =>
{
    Is(!Prompts.System(Stage.Build).Contains("Test style: BDD"), "standard");
    foreach (var s in Enum.GetValues<Stage>()) Is(Prompts.System(s, true).Contains("Test style: BDD"), s.ToString());
    Is(Prompts.System(Stage.Bdd).Contains("Reqnroll") && !Prompts.System(Stage.Spec, true).Contains("Reqnroll"), "tool advice");
    return Task.CompletedTask;
});
await Test("the full run stops when the spec is declined", async dir =>
{
    var h = new FakeHost(Decision.Approve, Decision.Reject);
    var m = new FakeModel(Use("write_file", """{"path":"docs/use-cases/a.md","content":"INV-AC-1"}"""), Say("done"));
    var g = new PathGuard(dir);
    await new AgentRunner(m, new Tools(g, h, TimeSpan.FromSeconds(5)), g, h).RunAsync(new("full", "x", null, 10), none);
    Is(m.Calls == 2 && ((string)h.Sent[^1]["text"]!).Contains("No code"), "kept going");
});
await Test("missing coverage is sent back once; cut-off calls aren't run", async dir =>
{
    File.WriteAllText(dir + "/s.md", "INV-AC-1");
    var h = new FakeHost(Decision.ApproveAll);
    var cut = Use("write_file", """{"path":"bad","content":"half"}"""); cut["stop_reason"] = "max_tokens";
    var m = new FakeModel(cut, Say("done"), Use("write_file", """{"path":"tests/t.cs","content":"INV_AC_1"}"""), Say("done"));
    var g = new PathGuard(dir);
    await new AgentRunner(m, new Tools(g, h, TimeSpan.FromSeconds(5)), g, h).RunAsync(new("change", "", "s.md", 10), none);
    Is(!File.Exists(dir + "/bad"), "ran a cut-off call");
    Is(m.Calls == 4 && (int)h.Sent[^1]["coverage"]!["covered"]! == 1, "coverage");
});
await Test("the API client retries overload, not bad keys", async _ =>
{
    using var l = new HttpListener(); l.Prefixes.Add("http://localhost:18799/"); l.Start();
    var codes = new Queue<int>([529, 200, 401]); var n = 0; string? body = null;
    var serve = Task.Run(async () => { while (codes.TryDequeue(out var code)) { var c = await l.GetContextAsync(); n++; body = new StreamReader(c.Request.InputStream).ReadToEnd();
        c.Response.StatusCode = code; c.Response.OutputStream.Write("""{"content":[],"stop_reason":"end_turn"}"""u8); c.Response.Close(); } });
    var api = new ClaudeClient("k", "http://localhost:18799", "m", 10, _ => { }) { RetryBase = TimeSpan.FromMilliseconds(5) };
    var msgs = new JsonArray(J("""{"role":"user","content":[{"type":"text","text":"x"}]}"""));
    await api.SendAsync("s", [], msgs, none);
    Is(n == 2 && !msgs.ToJsonString().Contains("cache_control") && body!.Contains("cache_control") && !body.Contains("tool_choice"), "retry or history");
    try { await api.SendAsync("s", [], msgs, none); Is(false, "no error"); } catch (ApiException e) { Is(e.Message.Contains("key was rejected"), e.Message); }
    Is(n == 3, "retried 401"); await serve;
});
const string Order = """"
    using System.ComponentModel.DataAnnotations;
    namespace Shop.Events;
    /// <summary>Sent when an order
    /// is placed.</summary>
    public record OrderPlaced(Guid Id, [property: Precision(18, 2)] decimal Total, string? Note = null) : EventBase
    {
        public required string Customer { get; init; }
        public Status Status { get; set; } = Status.New;
        public Status? Old { get; set; }
        public List<Line> Lines { get; set; } = [];
        public Dictionary<string, int> Counts { get; } = new();
        public byte[] Raw { get; set; } = Array.Empty<byte>();
        public int?[] Marks { get; set; } = [];
        public DateOnly Day { get; set; }
        public int Retry { get; set; } = -1;
        public long? Limit { get; set; } = 5;
        public OrderPlaced? Previous { get; set; }
        [DataMember(Name = "renamed")] public bool Flag { get; set; } = true;
        [JsonIgnore] public object? Hidden { get; set; }
        public decimal Tax => Total * 0.1m;
        public static int Count { get; set; }
        internal int Secret { get; set; }
    }
    public abstract class EventBase { public DateTimeOffset At { get; set; } }
    public class Line { public string Sku { get; set; } = ""; public decimal Price { get; set; } public Status Status { get; set; } }
    public enum Status { New, Paid = 5 }
    """";
var OrderNoTuple = Order.Replace("public Dictionary", "[Range(1, 9)] public int Priority { get; set; }\n    [StringLength(200)] public string? Site { get; set; }\n    public TimeSpan Wait { get; set; }\n    public TimeOnly Time { get; set; }\n    public Flags Kinds { get; set; }\n    public double Weight { get; set; }\n    public ulong Big { get; set; }\n    public Shop.Events.Line? Extra { get; set; }\n    public required Line Main { get; set; }\n    public Dictionary") + "\n[Flags] public enum Flags { None = 0, A = 1, B = 2 }";
await Test("Avro: a full class maps to the expected schema", dir =>
{
    var r = new AvroGenerator(new PathGuard(dir)).FromText(Order);
    var o = J(r.Json); var f = o["fields"]!.AsArray().ToDictionary(x => (string)x!["name"]!, x => x!);
    string T(string n) => f[n]["type"]!.ToJsonString(); string D(string n) => f[n].AsObject().ContainsKey("default") ? f[n]["default"]?.ToJsonString() ?? "null" : "-";
    Is(r.FullName == "Shop.Events.OrderPlaced" && (string?)o["doc"] == "Sent when an order is placed.", "name or doc");
    Is(string.Join(",", f.Keys) == "At,Id,Total,Note,Customer,Status,Old,Lines,Counts,Raw,Marks,Day,Retry,Limit,Previous,renamed", string.Join(",", f.Keys));
    Is(T("Total") == """{"type":"bytes","logicalType":"decimal","precision":18,"scale":2}""", T("Total"));
    Is(T("Note") == """["null","string"]""" && D("Note") == "null", "Note");
    Is(T("Customer") == "\"string\"" && D("Customer") == "-", "Customer");
    Is(D("Status") == "\"New\"" && T("Old") == """["null","Shop.Events.Status"]""", "enum");
    Is(D("Lines") == "[]" && D("Counts") == "{}" && T("Marks") == """{"type":"array","items":["null","int"]}""", "collections");
    Is(D("Raw") == "\"\"", "Raw"); Is(D("Retry") == "-1" && T("Limit") == """["long","null"]""" && D("Limit") == "5" && D("renamed") == "true", "defaults");
    Is(T("Previous") == """["null","Shop.Events.OrderPlaced"]""", "recursion");
    Is(r.Notes.Any(n => n.Contains("Line.Price")) && r.Notes.Any(n => n.Contains("Tax")) && r.Notes.Any(n => n.Contains("Status has no Unknown")), string.Join("|", r.Notes));
    if (Environment.GetEnvironmentVariable("AVRO_OUT") is { } save) File.WriteAllText(save, r.Json);
    return Task.CompletedTask;
});
await Test("Avro: types in other files, partial classes, project nullability", dir =>
{
    void W(string p, string t) { Directory.CreateDirectory(Path.GetDirectoryName(dir + "/" + p)!); File.WriteAllText(dir + "/" + p, t); }
    W("src/a.cs", "using B; namespace A; public partial class M { public Item I {get;set;} public string S {get;set;} [Required] public string R {get;set;} }");
    W("src/a2.cs", "namespace A; public partial class M { public int X {get;set;} }");
    W("src/b.cs", "namespace B; public struct Item { public int N {get;set;} }"); W("src/c.cs", "namespace C; public struct Item { public int Wrong {get;set;} }");
    var r = new AvroGenerator(new PathGuard(dir)).FromFile("src/a.cs");
    Is(r.Json.Contains("\"N\"") && r.Json.Contains("\"X\"") && !r.Json.Contains("Wrong"), r.Json);
    Is(J(r.Json)["fields"]!.AsArray().Count(f => f!["type"] is JsonArray) == 1, "only S is nullable");
    W("src/a.csproj", "<Project><PropertyGroup><Nullable>enable</Nullable></PropertyGroup></Project>");
    Is(!new AvroGenerator(new PathGuard(dir)).FromFile("src/a.cs").Json.Contains("null"), "nullable enabled");
    var other = new AvroGenerator(new PathGuard(dir)).FromFile("src/a.cs", "M", "kafka.v1");
    Is(other.FullName == "kafka.v1.M" && !other.Json.Contains("\"B\""), "namespace");
    return Task.CompletedTask;
});
await Test("Avro: unsupported classes are refused with every reason", async dir =>
{
    async Task<string> No(string code) => await Throws(() => { new AvroGenerator(new PathGuard(dir)).FromText(code); return Task.CompletedTask; });
    var e = await No("class A { public object O {get;set;} public (int, int) T {get;set;} public Dictionary<int,int> D {get;set;} public Missing M {get;set;} public Shape S {get;set;} } abstract class Shape { }");
    foreach (var s in new[] { "A.O", "A.T", "A.D", "A.M", "A.S" }) Is(e.Contains(s), s + ": " + e);
    Is((await No("class A { public int X {get;set;} } class B { public int Y {get;set;} }")).Contains("A, B"), "several");
    Is((await No("class A<T> { public T X {get;set;} }")).Contains("generic"), "generic");
    Is((await No("class A { public int X {get;set }")).Contains("syntax error"), "syntax");
    Is((await No("class A { }")).Contains("no public properties"), "empty");
});
await Test("Avro: invalid schemas can't be saved; breaking ones always ask", async dir =>
{
    string S(string fields) => new JsonObject { ["type"] = "record", ["name"] = "A", ["fields"] = JsonNode.Parse(fields) }.ToJsonString();
    JsonObject File1(string c) => new() { ["path"] = "schemas/A.avsc", ["content"] = c };
    var h = new FakeHost(Decision.ApproveAll, Decision.Reject);
    var t = Make(dir, h);
    foreach (var bad in new[] { "{", """[{"name":"x","type":"nope"}]""", """[{"name":"x-y","type":"int"}]""", """[{"name":"x","type":["null","int"],"default":1}]""", """[{"name":"x","type":{"type":"bytes","logicalType":"decimal","precision":2,"scale":3}}]""" })
        await Throws(() => t.RunAsync(Stage.Build, "write_file", File1(bad[0] == '{' ? bad : S(bad)), none));
    Is(h.Asked.Count == 0, "asked for an invalid schema");
    await t.RunAsync(Stage.Build, "write_file", File1(S("""[{"name":"x","type":"int"}]""")), none);
    var ok = await t.RunAsync(Stage.Build, "write_file", File1(S("""[{"name":"x","type":"int"},{"name":"y","type":"int","default":0}]""")), none);
    Is(ok.Contains("FULL") && h.Asked.Count == 1, ok);
    await Throws(() => t.RunAsync(Stage.Build, "write_file", File1(S("""[{"name":"z","type":"int"}]""")), none));
    Is((bool)h.Asked[1]["risky"]! && ((string)h.Asked[1]["note"]!).Contains("A.z"), "not flagged");
    await Throws(() => t.RunAsync(Stage.Avro, "write_file", J("""{"path":"a.cs","content":"1"}"""), none));
});
await Test("Microservice: the copied class gives the same schema, and files are complete", dir =>
{
    var g = new PathGuard(dir);
    var original = new AvroGenerator(g).FromText(OrderNoTuple, null, "x.y");
    var s = Microservice.Create(g, "ShopService", new AvroRequest(null, null, "x.y"), OrderNoTuple);
    Is(s.Files.Count == 22, s.Files.Count + " files");
    var code = s.Files["services/ShopService/src/ShopService/Contracts/OrderPlaced.cs"];
    var again = new AvroGenerator(g).FromText(code, "OrderPlaced", "x.y");
    Is(again.Json == original.Json, "schema changed:\n" + again.Json + code);
    foreach (var (path, text) in s.Files) Is(!System.Text.RegularExpressions.Regex.IsMatch(path + text, "__[A-Za-z]+__"), "placeholder left in " + path);
    Is(s.Files["services/ShopService/src/ShopService/Endpoints.cs"].Contains("/order-placeds") && s.Files.ContainsKey("services/ShopService/.dockerignore"), "route or dot file");
    if (Environment.GetEnvironmentVariable("SERVICE_OUT") is { } save)
        foreach (var (path, text) in s.Files) { var f = Path.Combine(save, path); Directory.CreateDirectory(Path.GetDirectoryName(f)!); File.WriteAllText(f, text); }
    return Task.CompletedTask;
});
await Test("Microservice: wrong names, missing IDs and existing folders are refused", async dir =>
{
    var g = new PathGuard(dir);
    async Task<string> No(string? name, string code) => await Throws(() => { Microservice.Create(g, name, new(null, null, null), code); return Task.CompletedTask; });
    const string ok = "public record A(int Id);";
    foreach (var n in new[] { null, "ab", "order", "../Up", "My.Service", "Order Service" }) Is((await No(n, ok)).Contains("service name"), n + "");
    Is((await No("Shop", "public record A(int X);")).Contains("needs an ID"), "id");
    Is((await No("Shop", "public record A(int? Id);")).Contains("always have a value"), "nullable id");
    Is((await No("Shop", "public record Shop(int Id);")).Contains("both named"), "same name");
    Is(Microservice.Create(g, "OrderService", new(null, null, null), "").Files.Keys.Any(k => k.EndsWith("Contracts/Order.avsc")), "default class");
    var t = Make(dir, new FakeHost(Decision.Reject, Decision.Approve));
    var files = Microservice.Create(g, "Shop", new(null, null, null), ok);
    await Throws(() => t.CreateAllAsync(files.Folder, files.Files, none));
    Is(!Directory.Exists(dir + "/services"), "created after a no");
    await t.CreateAllAsync(files.Folder, files.Files, none);
    Is((await No("Shop", ok)).Contains("already exists"), "overwrite");
});
Console.WriteLine($"{passed} passed, {failed} failed");
return failed == 0 ? 0 : 1;

static JsonObject Say(string t) => new() { ["stop_reason"] = "end_turn", ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = t }) };
static JsonObject Use(string name, string input) => new() { ["stop_reason"] = "tool_use",
    ["content"] = new JsonArray(new JsonObject { ["type"] = "tool_use", ["id"] = "t1", ["name"] = name, ["input"] = JsonNode.Parse(input) }) };

sealed class FakeHost(params Decision[] answers) : IHost
{
    private readonly Queue<Decision> _answers = new(answers);
    public List<JsonObject> Sent { get; } = [];
    public List<JsonObject> Asked { get; } = [];
    public Action<JsonObject>? OnAsk { get; init; }
    public void Send(JsonObject m) => Sent.Add(m);
    public Task<Decision> AskAsync(JsonObject r, CancellationToken ct) { Asked.Add(r); OnAsk?.Invoke(r); return Task.FromResult(_answers.Dequeue()); }
}
sealed class FakeModel(params JsonObject[] replies) : IModel
{
    public int Calls { get; private set; }
    public Task<JsonObject> SendAsync(string s, JsonArray t, JsonArray m, CancellationToken ct) => Task.FromResult(replies[Calls++]);
}
