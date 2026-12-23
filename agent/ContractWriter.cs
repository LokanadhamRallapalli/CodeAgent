using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace UseCaseAgent;

public sealed record ServiceContract(string Entity, AvroResult Avro, string Code, string IdName, string IdType, string SampleJson);

/// <summary>Writes a clean copy of the message class for a new service: data only, one file, and the same Avro schema.</summary>
public sealed partial class AvroGenerator
{
    private sealed record Member(string Name, string AvroName, TypeSyntax Type, bool Nullable, bool NeedsValue, ExpressionSyntax? Initial,
        SyntaxList<AttributeListSyntax> Attributes, string? Doc, JsonNode Schema);

    private static readonly HashSet<string> Validation = ["Range", "StringLength", "MaxLength", "MinLength", "Length", "EmailAddress",
        "Phone", "Url", "RegularExpression", "AllowedValues", "DeniedValues", "Base64String", "CreditCard"];

    private readonly Dictionary<List<JsonObject>, List<Member>> _collecting = [];
    private readonly List<(Found Type, List<Member> Members)> _records = [];
    private readonly Dictionary<string, Found> _enums = [];

    private void Remember(List<JsonObject> fields, int at, Member member)
    {
        if (!_collecting.TryGetValue(fields, out var members)) _collecting[fields] = members = [];
        if (at >= 0) members[at] = member; else members.Add(member);
    }

    /// <summary>Call after FromFile or FromText.</summary>
    public ServiceContract Contract(AvroResult avro, string codeNamespace)
    {
        var (root, members) = _records[^1]; // nested records finish first, so the message is last
        var twice = _records.Select(r => r.Type.Name).Concat(_enums.Values.Select(e => e.Name)).GroupBy(n => n).FirstOrDefault(g => g.Count() > 1);
        if (twice is not null) throw new ToolException($"Two different types are named {twice.Key}. Rename one before creating a service.");

        var id = members.FirstOrDefault(m => m.Name == "Id") ?? members.FirstOrDefault(m => m.Name == root.Name + "Id")
            ?? throw new ToolException($"{root.Name} needs an ID to be stored and sent. Add a property named Id or {root.Name}Id.");
        var idType = SimpleType(id.Type) switch
        {
            "Guid" => "Guid", "string" or "String" => "string", "int" or "Int32" => "int", "long" or "Int64" => "long",
            var other => throw new ToolException($"{root.Name}.{id.Name} is a {other}. The ID must be a Guid, string, int or long."),
        };
        if (id.Nullable) throw new ToolException($"{root.Name}.{id.Name} may be null. The ID must always have a value.");

        var code = new StringBuilder($"""
            using System.ComponentModel.DataAnnotations;
            using System.ComponentModel.DataAnnotations.Schema;
            using System.Runtime.Serialization;

            namespace {codeNamespace};

            """);
        foreach (var (type, list) in Enumerable.Reverse(_records)) WriteRecord(code, type, list);
        foreach (var type in _enums.Values) WriteEnum(code, type);
        var sample = Sample(JsonNode.Parse(avro.Json)!, null, null, [])!.ToJsonString(
            new JsonSerializerOptions { WriteIndented = true, NewLine = "\n", Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
        return new(root.Name, avro with { Notes = _notes.Distinct().ToList() }, code.ToString().Replace("\r\n", "\n"), id.Name, idType, sample);
    }

    private void WriteRecord(StringBuilder code, Found type, List<Member> members)
    {
        code.Append('\n');
        WriteDoc(code, "", type.Parts.Select(p => Doc(p)).FirstOrDefault(d => d is not null));
        code.Append($"public sealed record {type.Name}\n{{\n");
        foreach (var m in members)
        {
            WriteDoc(code, "    ", m.Doc);
            foreach (var a in m.Attributes.SelectMany(l => l.Attributes))
            {
                var name = Rightmost(a.Name).Identifier.ValueText;
                if (name.EndsWith("Attribute")) name = name[..^9];
                if (Validation.Contains(name) && (a.ArgumentList?.Arguments.All(x => IsConstant(x.Expression)) ?? true))
                    code.Append($"    [{name}{a.ArgumentList}]\n");
                else if (Validation.Contains(name)) _notes.Add($"{type.Name}.{m.Name}: [{name}] uses a constant from your code, so it wasn't copied.");
            }
            if (m.AvroName != m.Name) code.Append($"    [DataMember(Name = \"{m.AvroName}\")]\n");
            var size = m.Schema is JsonObject o && (string?)o["logicalType"] == "decimal" && SimpleType(m.Type) is "decimal" or "Decimal" ? (JsonObject)m.Schema : null;
            if (size is not null) code.Append($"    [Column(TypeName = \"decimal({size["precision"]},{size["scale"]})\")]\n");
            var initial = Initial(m.Initial);
            var required = m.NeedsValue && initial is null ? "required " : "";
            code.Append($"    public {required}{TypeText(m.Type)}{(m.Nullable ? "?" : "")} {Escape(m.Name)} {{ get; init; }}{(initial is null ? "" : $" = {initial};")}\n");
        }
        code.Append("}\n");
    }

    private static void WriteEnum(StringBuilder code, Found type)
    {
        var e = (EnumDeclarationSyntax)type.Parts[0];
        code.Append('\n');
        WriteDoc(code, "", Doc(e));
        if (Attribute(e.AttributeLists, "Flags") is not null) code.Append("[Flags]\n");
        code.Append($"public enum {type.Name}{(e.BaseList is null ? "" : " : " + e.BaseList.Types[0].Type)}\n{{\n");
        foreach (var m in e.Members) code.Append($"    {m.Identifier.Text}{(m.EqualsValue is null ? "" : $" = {m.EqualsValue.Value}")},\n");
        code.Append("}\n");
    }

    private static void WriteDoc(StringBuilder code, string indent, string? doc)
    {
        if (doc is not null) code.Append($"{indent}/// <summary>{doc.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;")}</summary>\n");
    }

    private static string Escape(string name) => SyntaxFacts.GetKeywordKind(name) == SyntaxKind.None ? name : "@" + name;

    private static bool IsConstant(ExpressionSyntax e) => e is LiteralExpressionSyntax or TypeOfExpressionSyntax { Type: PredefinedTypeSyntax }
        || (e is PrefixUnaryExpressionSyntax { RawKind: (int)SyntaxKind.UnaryMinusExpression } minus && minus.Operand is LiteralExpressionSyntax);

    /// <summary>Starting values that mean the same outside the original class.</summary>
    private static string? Initial(ExpressionSyntax? e)
    {
        if (e is null || e.IsKind(SyntaxKind.NullLiteralExpression) || e.IsKind(SyntaxKind.DefaultLiteralExpression)) return null;
        var text = e.ToString();
        if (IsConstant(e) || text is "string.Empty" or "String.Empty" or "DateTime.UtcNow" or "DateTimeOffset.UtcNow" or "Guid.NewGuid()" or "Guid.CreateVersion7()") return text;
        if (e is CollectionExpressionSyntax { Elements.Count: 0 } || text.StartsWith("Array.Empty<") || text.StartsWith("Enumerable.Empty<")) return "[]";
        if (e is BaseObjectCreationExpressionSyntax { Initializer: null } n && (n.ArgumentList?.Arguments.Count ?? 0) == 0) return "new()";
        return e is MemberAccessExpressionSyntax m && m.Expression is IdentifierNameSyntax or MemberAccessExpressionSyntax && char.IsUpper(text[0])
            ? string.Join('.', text.Split('.')[^2..]) : null;
    }

    /// <summary>All copied types share one namespace, so their namespace prefixes are dropped.</summary>
    private string TypeText(TypeSyntax type)
    {
        var copied = _records.Select(r => r.Type.Name).Concat(_enums.Values.Select(e => e.Name)).ToHashSet();
        return ((TypeSyntax)new Shorten(copied).Visit(type)).WithoutTrivia().ToString();
    }

    private sealed class Shorten(HashSet<string> names) : CSharpSyntaxRewriter
    {
        public override SyntaxNode? VisitQualifiedName(QualifiedNameSyntax node) =>
            names.Contains(node.Right.Identifier.ValueText) ? node.Right : base.VisitQualifiedName(node);
    }

    private static string SimpleType(TypeSyntax t) => t is PredefinedTypeSyntax p ? p.Keyword.ValueText : t is NameSyntax ? Rightmost(t).Identifier.ValueText : t.ToString();

    // ---- Sample data for tests and example calls ----

    private JsonNode? Sample(JsonNode schema, TypeSyntax? type, Member? member, HashSet<string> open)
    {
        if (type is NullableTypeSyntax n) type = n.ElementType;
        var name = type is null ? "" : SimpleType(type);
        if (schema is JsonArray union)
        {
            var real = union.First(x => (string?)(x as JsonValue) != "null")!;
            // Leave optional objects empty: it keeps the sample short and stops recursive types.
            return RecordFor(real) is not null ? null : Sample(real, type, member, open);
        }
        if (RecordFor(schema) is { } record)
        {
            if (!open.Add(record.Type.FullName)) return null;
            var result = new JsonObject();
            foreach (var m in record.Members) result[m.Name] = Sample(m.Schema, m.Type, m, open);
            open.Remove(record.Type.FullName);
            return result;
        }
        if (_enums.TryGetValue(name, out var e) && Attribute(e.Parts[0].AttributeLists, "Flags") is null)
            return ((EnumDeclarationSyntax)e.Parts[0]).Members[0].Identifier.ValueText;
        if (schema is JsonObject o)
        {
            var element = type is ArrayTypeSyntax a ? a.RankSpecifiers.Count == 1 ? a.ElementType : null : (type is NameSyntax g ? Rightmost(g) as GenericNameSyntax : null)?.TypeArgumentList.Arguments[^1];
            if ((string?)o["type"] == "array") return new JsonArray(Sample(o["items"]!, element, null, open));
            if ((string?)o["type"] == "map") return new JsonObject { ["key"] = Sample(o["values"]!, element, null, open) };
            switch ((string?)o["logicalType"])
            {
                case "uuid": return "6f1b1d0a-3c52-4d0b-9f0e-2a7c5d8e1b34";
                case "date": return "2026-01-15";
                case "time-millis": return "10:30:00";
                case "timestamp-millis": return "2026-01-15T10:30:00Z";
                case "decimal":
                    int precision = (int)o["precision"]!, scale = (int)o["scale"]!;
                    return LowerLimit(member) is { } low ? JsonNode.Parse(low) : precision == scale ? JsonNode.Parse("0") : scale == 0 ? JsonNode.Parse("1") : JsonNode.Parse("1.5");
            }
        }
        var attributes = member?.Attributes ?? default;
        return (string?)(schema as JsonValue) switch
        {
            "boolean" => true,
            "int" or "long" or "float" or "double" => name == "TimeSpan" ? "00:05:00" : JsonNode.Parse(LowerLimit(member) ?? "1"),
            "bytes" => "AQID",
            _ => name is "char" or "Char" ? "A" : name == "Uri" || Attribute(attributes, "Url") is not null ? "https://example.com/"
                : Attribute(attributes, "EmailAddress") is not null ? "name@example.com" : Attribute(attributes, "Phone") is not null ? "+1 555 0100" : "Sample",
        };
    }

    private static string? LowerLimit(Member? m) => m is null ? null :
        Attribute(m.Attributes, "Range")?.ArgumentList?.Arguments is { Count: >= 2 } a
            && decimal.TryParse(a[^2].Expression.ToString().Trim('"', 'm', 'd', 'f'), System.Globalization.CultureInfo.InvariantCulture, out var low)
            ? low.ToString(System.Globalization.CultureInfo.InvariantCulture) : null;

    private (Found Type, List<Member> Members)? RecordFor(JsonNode? schema)
    {
        var name = schema is JsonObject o && (string?)o["type"] == "record" ? (string?)o["namespace"] is { } ns ? ns + "." + o["name"] : (string?)o["name"]
            : schema is JsonValue v ? (string?)v : null;
        if (name is null || !_defined.TryGetValue(name, out var full)) return null;
        var found = _records.FirstOrDefault(r => r.Type.FullName == full);
        return found.Type is null ? null : found;
    }
}
