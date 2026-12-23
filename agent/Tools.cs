using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace UseCaseAgent;

public sealed class Tools(PathGuard guard, IHost host, TimeSpan commandTimeout, bool bdd = false)
{
    private const int MaxOutput = 30_000;
    private bool _approveAllWrites;
    private readonly HashSet<string> _approvedCommands = [];

    public HashSet<string> ChangedFiles { get; } = [];

    public static JsonArray Definitions(Stage stage)
    {
        var tools = new JsonArray
        {
            Def("list_files", "List files in the workspace. Build output, dependencies and secret files are left out.",
                ("path", "string", "Folder relative to the workspace. Use . for the root.", true)),
            Def("read_file", "Read a text file, returned with line numbers. The line numbers are not part of the file.",
                ("path", "string", "File path relative to the workspace.", true),
                ("start_line", "integer", "First line to read, from 1.", false),
                ("line_count", "integer", "How many lines to read. Default 400.", false)),
            Def("search_code", "Search file contents with a regular expression. Returns path:line: text.",
                ("pattern", "string", "The .NET regular expression, without lookarounds or backreferences.", true),
                ("path", "string", "Folder or file to search. Default is the whole workspace.", false)),
            Def("write_file", "Create a file or replace all of it. The user reviews a diff first.",
                ("path", "string", "File path relative to the workspace.", true),
                ("content", "string", "The full file content.", true)),
            Def("edit_file", "Replace one exact piece of text in a file. Prefer this to write_file for existing files.",
                ("path", "string", "File path relative to the workspace.", true),
                ("old_text", "string", "Exact text to replace. It must appear exactly once.", true),
                ("new_text", "string", "The replacement text.", true)),
        };
        if (stage != Stage.Spec)
        {
            tools.Add((JsonNode)Def("run_command",
                "Run a shell command in the workspace, such as a build or test. The user approves it first. Commands must finish by themselves: no servers, watchers or prompts.",
                ("command", "string", "The command line.", true),
                ("reason", "string", "One short sentence telling the user why.", true)));
            tools.Add((JsonNode)Def("check_coverage",
                "Compare the acceptance criteria IDs in a spec with the IDs in test names and on Gherkin scenario tags.",
                ("spec_path", "string", "Path of the spec.", true)));
            tools.Add((JsonNode)Def("generate_avro_schema",
                "Generate an Avro schema from a C# class, record or struct, including the types it uses. Returns the schema and notes; it doesn't save anything. Always use this for C# instead of writing the schema by hand.",
                ("path", "string", "The .cs file that holds the class.", true),
                ("class_name", "string", "Needed only when the file has several classes.", false),
                ("avro_namespace", "string", "Namespace for the schema. Default is the C# namespace.", false)));
        }
        return tools;
    }

    private static JsonObject Def(string name, string description, params (string Name, string Type, string Text, bool Required)[] args)
    {
        var props = new JsonObject();
        var required = new JsonArray();
        foreach (var a in args)
        {
            props[a.Name] = new JsonObject { ["type"] = a.Type, ["description"] = a.Text };
            if (a.Required) required.Add((JsonNode)a.Name);
        }
        return new JsonObject
        {
            ["name"] = name,
            ["description"] = description,
            ["input_schema"] = new JsonObject
                { ["type"] = "object", ["properties"] = props, ["required"] = required, ["additionalProperties"] = false },
        };
    }

    public async Task<string> RunAsync(Stage stage, string name, JsonObject input, CancellationToken ct) => name switch
    {
        "list_files" => List(Str(input, "path")),
        "read_file" => Read(Str(input, "path"), Int(input, "start_line", 1), Int(input, "line_count", 400)),
        "search_code" => Search(Str(input, "pattern"), input["path"] is null ? "." : Str(input, "path"), ct),
        "write_file" => await WriteAsync(stage, Str(input, "path"), Str(input, "content"), ct),
        "edit_file" => await EditAsync(stage, Str(input, "path"), Str(input, "old_text"), Str(input, "new_text"), ct),
        "run_command" when stage != Stage.Spec => await CommandAsync(Str(input, "command"), Str(input, "reason"), ct),
        "check_coverage" when stage != Stage.Spec => Describe(Coverage.Check(guard, Str(input, "spec_path"), bdd)),
        "generate_avro_schema" when stage != Stage.Spec => Generated(new AvroGenerator(guard).FromFile(
            Str(input, "path"), Optional(input, "class_name"), Optional(input, "avro_namespace"))),
        _ => throw new ToolException($"The tool {name} isn't available in this step."),
    };

    public static string Describe(CoverageResult r) =>
        r.Total == 0
            ? "The spec has no acceptance criteria IDs such as INV-AC-1."
            : $"{r.Covered.Count} of {r.Total} acceptance criteria are named in tests."
              + (r.Missing.Count > 0 ? " Missing: " + string.Join(", ", r.Missing) : "");

    private static string Generated(AvroResult r) =>
        $"{r.Json}\nSave as {Prompts.SchemaFolder}/{r.FullName}.avsc" + (r.Notes.Count > 0 ? "\nNotes:\n- " + string.Join("\n- ", r.Notes) : "");

    private string List(string path)
    {
        var full = guard.Resolve(path);
        if (!Directory.Exists(full)) throw new ToolException("Folder not found.");
        var files = guard.Files(full).Take(1001).Select(guard.Relative).ToList();
        if (files.Count == 0) return "(no files)";
        var more = files.Count > 1000 ? "\n(only the first 1000 files are shown; list a subfolder)" : "";
        return string.Join('\n', files.Take(1000)) + more;
    }

    private string Read(string path, int start, int count)
    {
        var (text, _) = Load(Existing(path));
        var lines = text.Replace("\r\n", "\n").Split('\n');
        start = Math.Max(1, start);
        count = Math.Clamp(count, 1, 2000);
        if (start > lines.Length) throw new ToolException($"The file has only {lines.Length} lines.");
        var body = string.Join('\n', lines.Skip(start - 1).Take(count).Select((l, i) => $"{start + i}\t{l}"));
        var last = Math.Min(lines.Length, start + count - 1);
        return Clip(body) + (last < lines.Length ? $"\n(lines {start}-{last} of {lines.Length})" : "");
    }

    private string Search(string pattern, string path, CancellationToken ct)
    {
        Regex regex;
        try { regex = new Regex(pattern, RegexOptions.NonBacktracking | RegexOptions.CultureInvariant); }
        catch (Exception e) when (e is ArgumentException or NotSupportedException)
        { throw new ToolException("Invalid search pattern: " + e.Message); }

        var hits = new List<string>();
        foreach (var file in guard.Files(guard.Resolve(path)))
        {
            ct.ThrowIfCancellationRequested();
            if (new FileInfo(file).Length > 1_000_000) continue;
            string text;
            try { text = File.ReadAllText(file); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { continue; }
            if (text.Contains('\0')) continue;
            var number = 0;
            foreach (var line in text.Split('\n'))
            {
                number++;
                if (!regex.IsMatch(line)) continue;
                var shown = line.Trim();
                hits.Add($"{guard.Relative(file)}:{number}: {(shown.Length > 300 ? shown[..300] + "…" : shown)}");
                if (hits.Count >= 200) return string.Join('\n', hits) + "\n(stopped at 200 matches; narrow the search)";
            }
        }
        return hits.Count == 0 ? "No matches." : string.Join('\n', hits);
    }

    private async Task<string> EditAsync(Stage stage, string path, string oldText, string newText, CancellationToken ct)
    {
        if (oldText.Length == 0) throw new ToolException("old_text can't be empty.");
        var (before, _) = Load(Existing(path));
        // The model writes \n; match the file's own line endings.
        if (before.Contains("\r\n"))
        {
            oldText = oldText.Replace("\r\n", "\n").Replace("\n", "\r\n");
            newText = newText.Replace("\r\n", "\n").Replace("\n", "\r\n");
        }
        var at = before.IndexOf(oldText, StringComparison.Ordinal);
        if (at < 0) throw new ToolException("old_text wasn't found. Read the file again and copy the text exactly.");
        if (before.IndexOf(oldText, at + 1, StringComparison.Ordinal) >= 0)
            throw new ToolException("old_text appears more than once. Include more surrounding text.");
        return await SaveAsync(stage, path, before[..at] + newText + before[(at + oldText.Length)..], ct);
    }

    public Task<string> WriteAsync(Stage stage, string path, string content, CancellationToken ct) =>
        SaveAsync(stage, path, content, ct);

    private async Task<string> SaveAsync(Stage stage, string path, string after, CancellationToken ct)
    {
        var full = guard.Resolve(path);
        var rel = guard.Relative(full);
        if (Directory.Exists(full)) throw new ToolException("That path is a folder.");
        var folder = stage switch { Stage.Spec => Prompts.SpecFolder, Stage.Review => Prompts.ReviewFolder, _ => null };
        if (folder is not null && !(rel.StartsWith(folder + "/", StringComparison.Ordinal) && rel.EndsWith(".md")))
            throw new ToolException($"In this step you can only write .md files in {folder}/.");

        var exists = File.Exists(full);
        var (before, bom) = exists ? Load(full) : ("", false);
        if (stage == Stage.Avro && !(rel.StartsWith(Prompts.SchemaFolder + "/", StringComparison.Ordinal) && rel.EndsWith(".avsc")))
            throw new ToolException($"In this step you can only write .avsc files in {Prompts.SchemaFolder}/.");
        if (exists && before == after) return "No change: the file already has this content.";

        // A schema must be valid, and the user should see what a change does to messages already in Kafka.
        (bool Safe, string Text)? schema = null;
        if (rel.EndsWith(".avsc", StringComparison.OrdinalIgnoreCase))
        {
            AvroSchema.Parse(after);
            if (exists) schema = AvroSchema.Describe(after, before);
        }

        if (!_approveAllWrites || PathGuard.AlwaysAsk(rel) || schema is { Safe: false })
        {
            var answer = await host.AskAsync(new JsonObject
                { ["kind"] = "write", ["path"] = rel, ["before"] = before, ["after"] = after, ["isNew"] = !exists, ["note"] = schema?.Text, ["risky"] = schema is { Safe: false } }, ct);
            if (answer == Decision.Reject)
                throw new ToolException("The user rejected this change. Don't repeat it; take another approach or explain what you need.");
            if (answer == Decision.ApproveAll) _approveAllWrites = true;
            // The user may have edited the file, or swapped the path, while the diff was open.
            guard.Resolve(path);
            if (File.Exists(full) != exists || (exists && Load(full).Text != before))
                throw new ToolException("The file changed while waiting for approval. Read it again before editing.");
        }
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        await File.WriteAllTextAsync(full, after, new UTF8Encoding(bom), ct);
        ChangedFiles.Add(rel);
        host.Send(new JsonObject { ["type"] = "file", ["path"] = rel, ["isNew"] = !exists });
        return (exists ? $"Updated {rel}." : $"Created {rel}.") + (schema is null ? "" : "\n" + schema.Value.Text);
    }

    /// <summary>Creates a set of new files after one approval. Nothing is written if any of them exists.</summary>
    public async Task CreateAllAsync(string folder, IReadOnlyDictionary<string, string> files, CancellationToken ct)
    {
        void Check()
        {
            foreach (var path in files.Keys)
                if (Path.Exists(guard.Resolve(path))) throw new ToolException($"{path} already exists, so nothing was created.");
        }
        Check();
        var list = new JsonArray(files.Select(f => (JsonNode)new JsonObject { ["path"] = f.Key, ["after"] = f.Value }).ToArray());
        if (await host.AskAsync(new JsonObject { ["kind"] = "files", ["path"] = folder, ["files"] = list }, ct) == Decision.Reject)
            throw new ToolException("Nothing was created.");
        Check();
        foreach (var (path, text) in files)
        {
            var full = guard.Resolve(path);
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            await File.WriteAllTextAsync(full, text, new UTF8Encoding(false), ct);
            ChangedFiles.Add(path);
        }
    }

    public async Task<string> CommandAsync(string command, string reason, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(command)) throw new ToolException("The command is empty.");
        if (!_approvedCommands.Contains(command))
        {
            var answer = await host.AskAsync(new JsonObject
                { ["kind"] = "command", ["command"] = command, ["reason"] = reason }, ct);
            if (answer == Decision.Reject) throw new ToolException("The user declined to run this command. Don't try it another way.");
            if (answer == Decision.ApproveAll) _approvedCommands.Add(command); // this exact command only
        }

        var info = new ProcessStartInfo
        {
            WorkingDirectory = guard.Root,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8,
            UseShellExecute = false, CreateNoWindow = true,
        };
        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
        {
            info.FileName = "cmd.exe";
            info.Arguments = $"/d /s /c \"{command}\"";
        }
        else
        {
            info.FileName = "/bin/sh";
            info.ArgumentList.Add("-c");
            info.ArgumentList.Add(command);
        }
        info.Environment.Remove("ANTHROPIC_API_KEY");
        info.Environment["CI"] = "true";
        info.Environment["MSBUILDDISABLENODEREUSE"] = "1";
        info.Environment["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1";

        using var process = new Process { StartInfo = info };
        var output = new StringBuilder();
        void Add(string? line) { if (line is not null) lock (output) if (output.Length < 2_000_000) output.Append(line).Append('\n'); }
        process.OutputDataReceived += (_, e) => Add(e.Data);
        process.ErrorDataReceived += (_, e) => Add(e.Data);
        process.Start();
        process.StandardInput.Close();
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();

        // Poll for exit rather than for end-of-output: a leftover child can hold the output open forever.
        var clock = Stopwatch.StartNew();
        try
        {
            while (!process.HasExited)
            {
                if (clock.Elapsed > commandTimeout)
                {
                    process.Kill(entireProcessTree: true);
                    throw new ToolException($"Stopped after {commandTimeout.TotalSeconds:0} seconds.\n{Text()}");
                }
                await Task.Delay(50, ct);
            }
        }
        catch (OperationCanceledException)
        {
            try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
            throw;
        }
        await Task.Delay(200, ct); // let the last lines arrive
        var text = Text();
        host.Send(new JsonObject { ["type"] = "command", ["command"] = command, ["exitCode"] = process.ExitCode, ["output"] = text });
        return $"Exit code {process.ExitCode}\n{text}";

        string Text() { lock (output) return Clip(output.ToString()); }
    }

    private string Existing(string path)
    {
        var full = guard.Resolve(path);
        return File.Exists(full) ? full : throw new ToolException("File not found: " + path);
    }

    private static (string Text, bool Bom) Load(string full)
    {
        if (new FileInfo(full).Length > 2_000_000) throw new ToolException("The file is too large.");
        var bytes = File.ReadAllBytes(full);
        if (bytes.Contains((byte)0)) throw new ToolException("That isn't a UTF-8 text file.");
        var bom = bytes is [0xEF, 0xBB, 0xBF, ..];
        try { return (new UTF8Encoding(false, true).GetString(bytes, bom ? 3 : 0, bytes.Length - (bom ? 3 : 0)), bom); }
        catch (DecoderFallbackException) { throw new ToolException("That isn't a UTF-8 text file."); }
    }

    private static string Clip(string s) => s.Length <= MaxOutput ? s
        : s[..(MaxOutput / 3)] + "\n… (middle left out) …\n" + s[^(MaxOutput * 2 / 3)..];

    private static string Str(JsonObject o, string key) =>
        o[key] is JsonValue v && v.TryGetValue<string>(out var s) ? s : throw new ToolException($"Missing text value: {key}.");

    private static string? Optional(JsonObject o, string key) =>
        o[key] is JsonValue v && v.TryGetValue<string>(out var s) && s.Trim() != "" ? s : null;

    private static int Int(JsonObject o, string key, int fallback) =>
        o[key] is JsonValue v && v.TryGetValue<int>(out var n) ? n : fallback;
}
