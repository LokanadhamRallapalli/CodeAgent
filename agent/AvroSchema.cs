using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace UseCaseAgent;

public sealed class AvroField
{
    public required string Name;
    public required AvroType Type;
    public bool HasDefault;
    public List<string> Aliases = [];
}

public sealed class AvroType
{
    public required string Kind;
    public string FullName = "";
    public List<string> Aliases = [];
    public List<AvroField> Fields = [];
    public List<string> Symbols = [];
    public string? EnumDefault;
    public AvroType? Items;
    public List<AvroType> Branches = [];
    public int Size;
    public string Logical = "";
    public string ShortName => FullName[(FullName.LastIndexOf('.') + 1)..];
    public override string ToString() => (FullName.Length > 0 ? ShortName : Kind) + (Logical.Length > 0 ? $" ({Logical})" : "");
}

/// <summary>Reads an Avro schema, refusing invalid ones, and compares two versions.</summary>
public sealed partial class AvroSchema
{
    private static readonly HashSet<string> Primitives = ["null", "boolean", "int", "long", "float", "double", "bytes", "string"];
    private readonly Dictionary<string, AvroType> _named = [];

    [GeneratedRegex(@"\A[A-Za-z_][A-Za-z0-9_]*\z")]
    private static partial Regex NameRule();
    public static bool IsName(string s) => NameRule().IsMatch(s);
    public static bool IsNamespace(string s) => s.Length == 0 || s.Split('.').All(IsName);

    public static AvroType Parse(string json)
    {
        JsonNode? node;
        try { node = JsonNode.Parse(json); }
        catch (JsonException e) { throw new ToolException("The Avro schema isn't valid JSON: " + e.Message); }
        // Duplicate keys and wrong value kinds surface as these exceptions while reading.
        try { return new AvroSchema().Read(node, "", "schema"); }
        catch (Exception e) when (e is InvalidOperationException or FormatException or ArgumentException)
        { throw new ToolException("The Avro schema has a value of the wrong type: " + e.Message); }
    }

    private static ToolException Bad(string at, string why) => new($"Invalid Avro schema at {at}: {why}");

    private AvroType Read(JsonNode? node, string ns, string at)
    {
        switch (node)
        {
            case JsonValue v when v.TryGetValue<string>(out var name):
                if (Primitives.Contains(name)) return new() { Kind = name };
                if (_named.TryGetValue(name.Contains('.') || ns == "" ? name : ns + "." + name, out var known)) return known;
                throw Bad(at, $"unknown type '{name}'.");
            case JsonArray union:
                var branches = union.Select(b => Read(b, ns, at)).ToList();
                if (branches.Count == 0) throw Bad(at, "a union needs at least one type.");
                if (branches.Any(b => b.Kind == "union")) throw Bad(at, "a union can't directly contain a union.");
                if (branches.GroupBy(b => b.FullName.Length > 0 ? b.FullName : b.Kind).FirstOrDefault(g => g.Count() > 1) is { } twice)
                    throw Bad(at, $"the union contains {twice.Key} twice.");
                return new() { Kind = "union", Branches = branches };
            case JsonObject o: return ReadObject(o, ns, at);
            default: throw Bad(at, "a type is missing.");
        }
    }

    private AvroType ReadObject(JsonObject o, string ns, string at)
    {
        if (o["type"] is JsonObject or JsonArray) return Read(o["type"], ns, at);
        var kind = (string?)o["type"] ?? throw Bad(at, "'type' is missing.");
        if (kind == "array") return new() { Kind = kind, Items = Read(o["items"], ns, at + "[]") };
        if (kind == "map") return new() { Kind = kind, Items = Read(o["values"], ns, at + "{}") };
        if (kind is not ("record" or "enum" or "fixed"))
        {
            if (!Primitives.Contains(kind)) return Read(o["type"], ns, at);
            return new() { Kind = kind, Logical = ReadLogical(o, kind, 0, at) };
        }

        var name = (string?)o["name"] ?? throw Bad(at, "'name' is missing.");
        var full = name.Contains('.') ? name : ((string?)o["namespace"] ?? ns) is { Length: > 0 } space ? space + "." + name : name;
        if (!full.Split('.').All(IsName)) throw Bad(at, $"'{full}' isn't a valid Avro name. Use letters, digits and underscores.");
        if (Primitives.Contains(full)) throw Bad(at, $"'{full}' is a reserved name.");
        var type = new AvroType { Kind = kind, FullName = full, Aliases = Strings(o["aliases"]) };
        if (!_named.TryAdd(full, type)) throw Bad(at, $"'{full}' is defined twice.");
        var inner = full.Contains('.') ? full[..full.LastIndexOf('.')] : "";

        if (kind == "fixed")
        {
            type.Size = (int?)o["size"] ?? throw Bad(at, "'size' is missing.");
            type.Logical = ReadLogical(o, kind, type.Size, at);
        }
        else if (kind == "enum")
        {
            type.Symbols = Strings(o["symbols"]);
            if (type.Symbols.Count == 0) throw Bad(full, "an enum needs symbols.");
            if (type.Symbols.FirstOrDefault(s => !IsName(s)) is { } wrong) throw Bad(full, $"'{wrong}' isn't a valid symbol.");
            if (type.Symbols.Distinct().Count() != type.Symbols.Count) throw Bad(full, "a symbol appears twice.");
            type.EnumDefault = (string?)o["default"];
            if (type.EnumDefault is not null && !type.Symbols.Contains(type.EnumDefault)) throw Bad(full, "the default isn't one of the symbols.");
        }
        else
        {
            foreach (var item in o["fields"] as JsonArray ?? throw Bad(full, "'fields' is missing."))
            {
                var f = item as JsonObject ?? throw Bad(full, "a field must be an object.");
                var fieldName = (string?)f["name"] ?? throw Bad(full, "a field has no name.");
                var where = $"{type.ShortName}.{fieldName}";
                if (!IsName(fieldName)) throw Bad(where, "the field name isn't valid.");
                if (type.Fields.Any(x => x.Name == fieldName)) throw Bad(where, "the field appears twice.");
                var field = new AvroField { Name = fieldName, Type = Read(f["type"], inner, where), HasDefault = f.ContainsKey("default"), Aliases = Strings(f["aliases"]) };
                // The first branch is required here: older Avro libraries accept nothing else.
                if (field.HasDefault && !Fits(f["default"], field.Type.Kind == "union" ? field.Type.Branches[0] : field.Type))
                    throw Bad(where, "the default doesn't match the type. For a union it must match the first type listed.");
                type.Fields.Add(field);
            }
        }
        return type;
    }

    private static List<string> Strings(JsonNode? n) => (n as JsonArray)?.Select(x => (string?)x ?? "").ToList() ?? [];

    private static string ReadLogical(JsonObject o, string kind, int size, string at)
    {
        var logical = (string?)o["logicalType"] ?? "";
        var needed = logical switch
        {
            "decimal" => "bytes or fixed", "uuid" => "string or fixed", "date" or "time-millis" => "int",
            "time-micros" or "timestamp-millis" or "timestamp-micros" or "timestamp-nanos"
                or "local-timestamp-millis" or "local-timestamp-micros" or "local-timestamp-nanos" => "long",
            "duration" => "fixed", _ => "",
        };
        if (needed != "" && !needed.Split(" or ").Contains(kind)) throw Bad(at, $"{logical} needs the type {needed}.");
        if (logical != "decimal") return logical;
        int precision = (int?)o["precision"] ?? 0, scale = (int?)o["scale"] ?? 0;
        if (precision < 1) throw Bad(at, "a decimal needs a precision of 1 or more.");
        if (scale < 0 || scale > precision) throw Bad(at, "the decimal scale must be between 0 and the precision.");
        if (kind == "fixed" && precision > Math.Floor(Math.Log10(2) * (8.0 * size - 1))) throw Bad(at, "the decimal precision doesn't fit the fixed size.");
        return $"decimal {precision},{scale}";
    }

    private static bool Fits(JsonNode? value, AvroType t)
    {
        var kind = value?.GetValueKind() ?? JsonValueKind.Null;
        bool Whole(decimal min, decimal max) => kind == JsonValueKind.Number && decimal.TryParse(value!.ToJsonString(),
            System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var d) && d == decimal.Truncate(d) && d >= min && d <= max;
        return t.Kind switch
        {
            "null" => kind == JsonValueKind.Null,
            "boolean" => kind is JsonValueKind.True or JsonValueKind.False,
            "int" => Whole(int.MinValue, int.MaxValue),
            "long" => Whole(long.MinValue, long.MaxValue),
            "float" or "double" => kind == JsonValueKind.Number,
            "string" => kind == JsonValueKind.String,
            "bytes" or "fixed" => kind == JsonValueKind.String && ((string)value!).All(c => c <= 255) && (t.Kind == "bytes" || ((string)value!).Length == t.Size),
            "enum" => kind == JsonValueKind.String && t.Symbols.Contains((string)value!),
            "array" => value is JsonArray a && a.All(x => Fits(x, t.Items!)),
            "map" => value is JsonObject m && m.All(x => Fits(x.Value, t.Items!)),
            "record" => value is JsonObject r && t.Fields.All(f => r.ContainsKey(f.Name) ? Fits(r[f.Name], f.Type) : f.HasDefault),
            "union" => Fits(value, t.Branches[0]),
            _ => false,
        };
    }

    // ---- Compatibility ----

    /// <summary>Reasons why code using <paramref name="reader"/> can't read every message written with <paramref name="writer"/>.</summary>
    public static List<string> Problems(AvroType reader, AvroType writer)
    {
        var found = new List<string>();
        Compare(reader, writer, reader.FullName.Length > 0 ? reader.ShortName : "schema", found, []);
        return found.Distinct().ToList();
    }

    private static void Compare(AvroType r, AvroType w, string at, List<string> found, HashSet<(AvroType, AvroType)> seen)
    {
        if (!seen.Add((r, w))) return; // recursive types
        if (w.Kind == "union")
        {
            foreach (var branch in w.Branches)
                if (branch.Kind == "null" && !Reads(r, branch)) found.Add($"{at}: a message may hold null, which isn't allowed on the other side.");
                else Compare(r, branch, at, found, seen);
            return;
        }
        if (r.Kind == "union")
        {
            if (r.Branches.Any(b => Reads(b, w))) return;
            // Explain the closest branch instead of only saying that none fits.
            var near = r.Branches.FirstOrDefault(b => b.Kind == w.Kind && (b.FullName == "" || SameName(b, w)));
            if (near is null) found.Add($"{at}: {w} can't be read as any of {string.Join(", ", r.Branches)}.");
            else Compare(near, w, at, found, seen);
            return;
        }
        if (r.Kind != w.Kind)
        {
            var promoted = (w.Kind, r.Kind) is ("int", "long" or "float" or "double") or ("long", "float" or "double")
                or ("float", "double") or ("string", "bytes") or ("bytes", "string");
            if (!promoted || (r.Logical != w.Logical && (r.Logical + w.Logical).Length > 0)) found.Add($"{at}: {w} can't be read as {r}.");
            return;
        }
        if (r.Logical != w.Logical) found.Add($"{at}: {w} would be misread as {r}.");
        if (r.FullName.Length > 0 && !SameName(r, w)) { found.Add($"{at}: the type name changed from {w.ShortName} to {r.ShortName}. Add the old name as an alias."); return; }
        switch (r.Kind)
        {
            case "fixed" when r.Size != w.Size: found.Add($"{at}: the size differs ({w.Size} and {r.Size})."); break;
            case "enum" when r.EnumDefault is null && w.Symbols.Except(r.Symbols).ToList() is { Count: > 0 } gone:
                found.Add($"{at}: {string.Join(", ", gone)} is unknown on the reading side, and the enum has no default."); break;
            case "array" or "map": Compare(r.Items!, w.Items!, at + "[]", found, seen); break;
            case "record":
                foreach (var f in r.Fields)
                {
                    var match = w.Fields.FirstOrDefault(x => x.Name == f.Name) ?? w.Fields.FirstOrDefault(x => f.Aliases.Contains(x.Name));
                    if (match is not null) Compare(f.Type, match.Type, $"{at}.{f.Name}", found, seen);
                    else if (!f.HasDefault) found.Add($"{at}.{f.Name}: the field is missing in the other version and has no default.");
                }
                break;
        }
    }

    private static bool Reads(AvroType r, AvroType w)
    {
        var problems = new List<string>();
        Compare(r, w, "", problems, []);
        return problems.Count == 0;
    }

    private static bool SameName(AvroType r, AvroType w) =>
        r.ShortName == w.ShortName || r.Aliases.Any(a => a == w.FullName || (!a.Contains('.') && a == w.ShortName));

    /// <summary>A plain-language comparison of a new schema with the one it replaces.</summary>
    public static (bool Safe, string Text) Describe(string newJson, string oldJson)
    {
        AvroType before;
        var after = Parse(newJson);
        try { before = Parse(oldJson); } catch (ToolException) { return (false, "The previous schema was invalid, so the versions couldn't be compared."); }
        var backward = Problems(after, before);
        var forward = Problems(before, after);
        var level = (backward.Count == 0, forward.Count == 0) switch
        { (true, true) => "FULL", (true, false) => "BACKWARD", (false, true) => "FORWARD", _ => "NONE" };
        var text = $"Compatibility with the previous version: {level}.";
        if (backward.Count > 0) text += "\nNew consumers can't read old messages:\n- " + string.Join("\n- ", backward);
        if (forward.Count > 0) text += "\nOld consumers can't read new messages:\n- " + string.Join("\n- ", forward);
        return (backward.Count == 0, text);
    }
}
