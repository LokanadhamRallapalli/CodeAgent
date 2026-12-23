using System.Reflection;
using System.Text.RegularExpressions;

namespace UseCaseAgent;

public sealed record ServiceFiles(string Folder, SortedDictionary<string, string> Files, IReadOnlyList<string> Notes);

/// <summary>Creates a .NET microservice from templates and one message class. No model is involved.</summary>
public static partial class Microservice
{
    public const string ServicesFolder = "services";

    [GeneratedRegex(@"\A[A-Z][A-Za-z0-9]{2,59}\z")]
    private static partial Regex ServiceName();
    [GeneratedRegex("(?<=[a-z0-9])(?=[A-Z])|(?<=[A-Z])(?=[A-Z][a-z])")]
    private static partial Regex WordStart();

    public static ServiceFiles Create(PathGuard guard, string? serviceName, AvroRequest source, string code)
    {
        var name = serviceName?.Trim() ?? "";
        if (!ServiceName().IsMatch(name)) throw new ToolException("Enter a service name of 3 to 60 letters and digits that starts with a capital letter, such as OrderService.");
        var folder = $"{ServicesFolder}/{name}";
        if (Path.Exists(guard.Resolve(folder))) throw new ToolException($"{folder} already exists. Choose another name, or use Change existing code.");

        var generator = new AvroGenerator(guard);
        var notes = new List<string>();
        AvroResult avro;
        if (source.ClassPath is not null) avro = generator.FromFile(source.ClassPath, source.ClassName, source.Namespace);
        else
        {
            if (string.IsNullOrWhiteSpace(code))
            {
                var entity = name.EndsWith("Service") && name.Length > 9 ? name[..^7] : name + "Item";
                code = $"namespace {name}.Contracts;\npublic record {entity}(Guid Id, string Name, DateTimeOffset CreatedAt);";
                notes.Add($"You gave no class, so {entity} has example fields: Id, Name and CreatedAt.");
            }
            avro = generator.FromText(code, source.ClassName, source.Namespace);
            // A schema shared between teams needs a namespace, so fall back to the service name.
            if (!avro.FullName.Contains('.')) avro = (generator = new AvroGenerator(guard)).FromText(code, source.ClassName, name + ".Contracts");
        }
        var contract = generator.Contract(avro, name + ".Contracts");
        if (contract.Entity == name) throw new ToolException($"The service and the class are both named {name}. Try {name}Service.");

        var route = Kebab(Plural(contract.Entity));
        var values = new Dictionary<string, string>
        {
            ["__Service__"] = name, ["__service__"] = Kebab(name), ["__Entity__"] = contract.Entity, ["__route__"] = route,
            ["__Id__"] = contract.IdName, ["__IdType__"] = contract.IdType, ["__EmptyId__"] = contract.IdType == "string" ? "\"\"" : "default",
        };
        var files = new SortedDictionary<string, string>(StringComparer.Ordinal)
        {
            [$"{folder}/src/{name}/Contracts/{contract.Entity}.cs"] = contract.Code,
            [$"{folder}/src/{name}/Contracts/{contract.Entity}.avsc"] = avro.Json,
        };
        foreach (var (path, text) in Templates())
        {
            var content = text;
            // The sample has several lines, so each needs the indentation of the place it goes to.
            content = Regex.Replace(content, "(?m)^( *)__sample__", m => string.Join('\n', contract.SampleJson.Split('\n').Select(l => m.Groups[1].Value + l)));
            files[$"{folder}/{Fill(path, values)}"] = Fill(content, values);
        }
        notes.AddRange(contract.Avro.Notes);
        return new(folder, files, notes);
    }

    // One pass, so text that comes from the class is never treated as a placeholder.
    private static string Fill(string text, Dictionary<string, string> values) =>
        Regex.Replace(text, "__[A-Za-z]+?__", m => values.GetValueOrDefault(m.Value, m.Value));

    private static IEnumerable<(string Path, string Text)> Templates()
    {
        var assembly = Assembly.GetExecutingAssembly();
        foreach (var resource in assembly.GetManifestResourceNames().Where(n => n.StartsWith("templates")))
        {
            using var reader = new StreamReader(assembly.GetManifestResourceStream(resource)!);
            yield return (resource["templates/".Length..].Replace('\\', '/'), reader.ReadToEnd().Replace("\r\n", "\n"));
        }
    }

    private static string Kebab(string s) => WordStart().Replace(s, "-").ToLowerInvariant();

    private static string Plural(string s) =>
        s.EndsWith('y') && s.Length > 1 && !"aeiou".Contains(s[^2]) ? s[..^1] + "ies"
        : s.EndsWith('s') || s.EndsWith('x') || s.EndsWith('z') || s.EndsWith("ch") || s.EndsWith("sh") ? s + "es" : s + "s";
}
