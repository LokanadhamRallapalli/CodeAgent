using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace UseCaseAgent;

public sealed record AvroResult(string FullName, string Json, IReadOnlyList<string> Notes);

/// <summary>Turns a C# class, record or struct into an Avro schema. The same class always gives the same schema.</summary>
public sealed partial class AvroGenerator(PathGuard guard)
{
    private const int DefaultPrecision = 18, DefaultScale = 4;

    /// <summary>One type, with all its partial declarations.</summary>
    private sealed record Found(string Namespace, string Name, List<BaseTypeDeclarationSyntax> Parts)
    { public string FullName => Namespace == "" ? Name : Namespace + "." + Name; }

    private readonly record struct Mapped(JsonNode Schema, bool IsReference, string Simple);

    private readonly Dictionary<string, SyntaxNode> _files = [];
    private readonly Dictionary<string, bool> _nullableByFolder = [];
    private readonly Dictionary<string, string> _defined = []; // Avro full name -> C# full name
    private readonly List<string> _notes = [];
    private readonly List<string> _errors = [];
    private readonly SortedSet<string> _guessedDecimals = [];
    private SyntaxNode? _pasted;
    private string? _forcedNamespace;
    private string _rootNamespace = "";

    public AvroResult FromFile(string path, string? className = null, string? avroNamespace = null)
    {
        var full = guard.Resolve(path);
        if (!File.Exists(full)) throw new ToolException("File not found: " + path);
        return Generate(Load(full), className, avroNamespace);
    }

    public AvroResult FromText(string code, string? className = null, string? avroNamespace = null)
    {
        _pasted = Parse(code, "");
        return Generate(_pasted, className, avroNamespace);
    }

    private AvroResult Generate(SyntaxNode root, string? className, string? avroNamespace)
    {
        if (root.GetDiagnostics().FirstOrDefault(d => d.Severity == DiagnosticSeverity.Error) is { } broken)
            throw new ToolException($"The C# code has a syntax error on line {broken.Location.GetLineSpan().StartLinePosition.Line + 1}: {broken.GetMessage()}");
        _forcedNamespace = string.IsNullOrWhiteSpace(avroNamespace) ? null : avroNamespace.Trim();
        if (_forcedNamespace is not null && !AvroSchema.IsNamespace(_forcedNamespace)) throw new ToolException("The Avro namespace isn't valid. Use names separated by dots.");

        var type = PickRoot(root, className);
        _rootNamespace = type.Namespace;
        if (type.Namespace == "" && _forcedNamespace is null) _notes.Add("The class has no namespace, so the schema has none. Set an Avro namespace if other teams use this topic.");
        var schema = Record(type);
        if (_errors.Count > 0) throw new ToolException("These parts can't be turned into Avro:\n- " + string.Join("\n- ", _errors.Distinct()));
        if (_guessedDecimals.Count > 0)
            _notes.Add($"Decimal size is assumed as precision {DefaultPrecision}, scale {DefaultScale} for {string.Join(", ", _guessedDecimals)}. Set it with [Precision(18, 2)] on the property. Changing it later breaks existing messages.");

        var json = schema.ToJsonString(new JsonSerializerOptions { WriteIndented = true, NewLine = "\n", Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping }) + "\n";
        return new(AvroSchema.Parse(json).FullName, json, _notes.Distinct().ToList());
    }

    private Found PickRoot(SyntaxNode root, string? className)
    {
        var all = root.DescendantNodes().OfType<TypeDeclarationSyntax>().Where(t => t is not InterfaceDeclarationSyntax && !Has(t, SyntaxKind.StaticKeyword)).ToList();
        if (all.Count == 0) throw new ToolException("No C# class, record or struct was found.");
        if (!string.IsNullOrWhiteSpace(className))
        {
            var named = all.FirstOrDefault(t => t.Identifier.ValueText == className.Trim()) ?? throw new ToolException($"The class '{className.Trim()}' wasn't found. Found: {Names(all)}.");
            return Group(named);
        }
        // The message is the type that no other type here uses.
        var used = all.SelectMany(t => t.DescendantNodes().OfType<SimpleNameSyntax>().Select(n => n.Identifier.ValueText).Where(n => n != t.Identifier.ValueText)).ToHashSet();
        var roots = all.Where(t => !used.Contains(t.Identifier.ValueText)).DistinctBy(t => t.Identifier.ValueText).ToList();
        return roots.Count == 1 ? Group(roots[0]) : throw new ToolException($"Several classes could be the message. Enter one class name: {Names(roots.Count == 0 ? all : roots)}.");
        static string Names(IEnumerable<TypeDeclarationSyntax> t) => string.Join(", ", t.Select(x => x.Identifier.ValueText).Distinct());
    }

    // ---- Records and enums ----

    private JsonObject Record(Found type)
    {
        var fields = new List<JsonObject>();
        var schema = Named("record", type);
        Collect(type, fields, []);
        if (fields.Count == 0) _errors.Add($"{type.Name}: it has no public properties.");
        if (_collecting.Remove(fields, out var members)) _records.Add((type, members));
        schema["fields"] = new JsonArray(fields.ToArray<JsonNode>());
        return schema;
    }

    private JsonObject Named(string kind, Found type)
    {
        var space = _forcedNamespace ?? (type.Namespace == "" ? _rootNamespace : type.Namespace);
        var avro = space == "" ? type.Name : space + "." + type.Name;
        if (!avro.Split('.').All(AvroSchema.IsName)) _errors.Add($"{type.FullName}: Avro names allow only English letters, digits and underscores.");
        if (!_defined.TryAdd(avro, type.FullName)) _errors.Add($"{type.FullName} and {_defined[avro]} would both be named {avro} in Avro.");
        var o = new JsonObject { ["type"] = kind, ["name"] = type.Name };
        if (space != "") o["namespace"] = space;
        if (type.Parts.Select(p => Doc(p)).FirstOrDefault(d => d is not null) is { } doc) o["doc"] = doc;
        return o;
    }

    private void Collect(Found type, List<JsonObject> fields, HashSet<string> visited)
    {
        if (!visited.Add(type.FullName)) return;
        if (type.Parts.OfType<TypeDeclarationSyntax>().Any(p => p.TypeParameterList is not null))
        { _errors.Add($"{type.Name}: generic classes aren't supported. Make a class with concrete types."); return; }

        foreach (var baseType in type.Parts.SelectMany(p => p.BaseList?.Types.Select(t => (t.Type, Part: p)) ?? []))
        {
            var name = Rightmost(baseType.Type).Identifier.ValueText;
            var parent = Find(name, baseType.Part);
            if (parent?.Parts[0] is InterfaceDeclarationSyntax) continue;
            if (parent?.Parts[0] is ClassDeclarationSyntax or RecordDeclarationSyntax) Collect(parent, fields, visited);
            else if (parent is null && type.Parts[0] is not StructDeclarationSyntax && !(name.Length > 1 && name[0] == 'I' && char.IsUpper(name[1])))
                _notes.Add($"The base class {name} of {type.Name} wasn't found, so any properties it has are missing.");
        }

        foreach (var part in type.Parts.OfType<TypeDeclarationSyntax>())
        {
            if (part is RecordDeclarationSyntax { ParameterList: { } parameters })
                foreach (var p in parameters.Parameters)
                    AddField(fields, type, part, p.Identifier.ValueText, p.Type!, p.AttributeLists, p.Default?.Value, false, ParamDoc(part, p.Identifier.ValueText));
            foreach (var member in part.Members)
            {
                var hidden = !Has(member, SyntaxKind.PublicKeyword) || Has(member, SyntaxKind.StaticKeyword) || Has(member, SyntaxKind.ConstKeyword);
                if (member is PropertyDeclarationSyntax prop && !hidden)
                {
                    var automatic = prop.ExpressionBody is null && prop.AccessorList!.Accessors.All(a => a.Body is null && a.ExpressionBody is null);
                    var settable = prop.AccessorList?.Accessors.Any(a => a.Keyword.ValueText is "set" or "init") == true;
                    if (!automatic && !settable) { _notes.Add($"{type.Name}.{prop.Identifier.ValueText} is calculated, so it was left out."); continue; }
                    AddField(fields, type, part, prop.Identifier.ValueText, prop.Type, prop.AttributeLists, prop.Initializer?.Value, Has(prop, SyntaxKind.RequiredKeyword), Doc(prop));
                }
                else if (member is FieldDeclarationSyntax field && !hidden)
                    foreach (var v in field.Declaration.Variables)
                        AddField(fields, type, part, v.Identifier.ValueText, field.Declaration.Type, field.AttributeLists, v.Initializer?.Value, Has(field, SyntaxKind.RequiredKeyword), Doc(field));
            }
        }
    }

    private void AddField(List<JsonObject> fields, Found owner, TypeDeclarationSyntax part, string name, TypeSyntax syntax,
        SyntaxList<AttributeListSyntax> attributes, ExpressionSyntax? initial, bool required, string? doc)
    {
        if (Attribute(attributes, "AvroIgnore", "IgnoreDataMember", "JsonIgnore", "NotMapped") is not null) return;
        var where = $"{owner.Name}.{name}";
        var avroName = Text(Attribute(attributes, "AvroField"), null) ?? Text(Attribute(attributes, "DataMember"), "Name") ?? name;
        if (!AvroSchema.IsName(avroName)) { _errors.Add($"{where}: '{avroName}' isn't a valid Avro name."); return; }

        var nullable = false;
        if (syntax is NullableTypeSyntax n) { nullable = true; syntax = n.ElementType; }
        else if (syntax is GenericNameSyntax { Identifier.ValueText: "Nullable" } g) { nullable = true; syntax = g.TypeArgumentList.Arguments[0]; }
        if (Map(syntax, part, where, attributes) is not { } mapped) return;
        // Without nullable reference types, any reference may be null unless it is marked as required.
        if (!nullable && mapped.IsReference && !required && Attribute(attributes, "Required") is null && !NullableEnabled(part)) nullable = true;

        var hasDefault = Default(initial, mapped, part, out var value, out var carried);
        if (!carried) _notes.Add($"{where}: its starting value couldn't be carried over as an Avro default.");
        JsonNode type = mapped.Schema;
        var needsValue = !nullable && (mapped.IsReference || required || mapped.Simple == "record");
        if (nullable)
        {
            // Avro requires the default to match the first type in the union.
            var nullFirst = !hasDefault || value is null;
            type = nullFirst ? new JsonArray("null", type) : new JsonArray(type, "null");
            hasDefault = true;
        }
        var field = new JsonObject { ["name"] = avroName, ["type"] = type };
        if (doc is not null) field["doc"] = doc;
        if (hasDefault) field["default"] = value;

        var at = fields.FindIndex(f => (string?)f["name"] == avroName);
        Remember(fields, at, new(name, avroName, syntax, nullable, needsValue, initial, attributes, doc, type));
        if (at >= 0) fields[at] = field; // redeclared: the most derived version wins
        else fields.Add(field);
    }

    // ---- Types ----

    private Mapped? Map(TypeSyntax syntax, SyntaxNode context, string where, SyntaxList<AttributeListSyntax> attributes = default)
    {
        Mapped? Fail(string why) { _errors.Add($"{where}: {why}"); return null; }
        Mapped? Plain(string type, bool reference = false) => new(JsonValue.Create(type), reference, type);
        Mapped? Logical(string type, string logical) => new(new JsonObject { ["type"] = type, ["logicalType"] = logical }, false, "");
        JsonNode? Element(TypeSyntax t)
        {
            var inner = t is NullableTypeSyntax q ? q.ElementType : t;
            return Map(inner, context, where, attributes) is not { } m ? null : t is NullableTypeSyntax ? new JsonArray("null", m.Schema) : m.Schema;
        }

        if (syntax is NullableTypeSyntax) return Fail("this nullable type isn't supported here.");
        if (syntax is ArrayTypeSyntax array)
        {
            if (array.RankSpecifiers.Any(r => r.Rank != 1)) return Fail("arrays with several dimensions aren't supported.");
            var depth = array.RankSpecifiers.Count;
            JsonNode? item;
            if (array.ElementType is PredefinedTypeSyntax { Keyword.ValueText: "byte" }) { item = JsonValue.Create("bytes"); depth--; if (depth == 0) return Plain("bytes", true); }
            else item = Element(array.ElementType);
            for (; item is not null && depth > 0; depth--) item = new JsonObject { ["type"] = "array", ["items"] = item };
            return item is null ? null : new(item, true, "array");
        }
        if (syntax is TupleTypeSyntax) return Fail("tuples aren't supported. Use a small record.");
        if (syntax is not (PredefinedTypeSyntax or NameSyntax)) return Fail($"the type {syntax} isn't supported.");

        var name = syntax is PredefinedTypeSyntax p ? p.Keyword.ValueText : Rightmost((NameSyntax)syntax).Identifier.ValueText;
        if (syntax is NameSyntax ns && Rightmost(ns) is GenericNameSyntax generic)
        {
            var args = generic.TypeArgumentList.Arguments;
            switch (name)
            {
                case "Memory" or "ReadOnlyMemory" when args[0].ToString() == "byte": return Plain("bytes");
                case "List" or "IList" or "IReadOnlyList" or "ICollection" or "IReadOnlyCollection" or "IEnumerable" or "HashSet" or "ISet" or "IReadOnlySet"
                    or "SortedSet" or "Collection" or "ReadOnlyCollection" or "ObservableCollection" or "ImmutableArray" or "ImmutableList" or "ImmutableHashSet":
                    return Element(args[0]) is { } item ? new(new JsonObject { ["type"] = "array", ["items"] = item }, name != "ImmutableArray", "array") : null;
                case "Dictionary" or "IDictionary" or "IReadOnlyDictionary" or "SortedDictionary" or "ConcurrentDictionary" or "ImmutableDictionary" or "FrozenDictionary":
                    if (args[0].ToString() is not ("string" or "String")) return Fail("Avro map keys must be strings. Use a list of small records instead.");
                    return Element(args[1]) is { } val ? new(new JsonObject { ["type"] = "map", ["values"] = val }, true, "map") : null;
                default: return Fail($"the generic type {syntax} isn't supported.");
            }
        }

        switch (name)
        {
            case "string" or "String": return Plain("string", true);
            case "bool" or "Boolean": return Plain("boolean");
            case "int" or "short" or "ushort" or "byte" or "sbyte" or "Int32" or "Int16" or "UInt16" or "Byte" or "SByte": return Plain("int");
            case "long" or "uint" or "Int64" or "UInt32": return Plain("long");
            case "float" or "Single": return Plain("float");
            case "double" or "Double": return Plain("double");
            case "char" or "Char": return Plain("string");
            case "ulong" or "UInt64":
                _notes.Add($"{where}: ulong doesn't fit an Avro long, so it is a decimal with 20 digits.");
                return new(new JsonObject { ["type"] = "bytes", ["logicalType"] = "decimal", ["precision"] = 20, ["scale"] = 0 }, false, "");
            case "decimal" or "Decimal":
                var (precision, scale) = DecimalSize(attributes, where);
                return new(new JsonObject { ["type"] = "bytes", ["logicalType"] = "decimal", ["precision"] = precision, ["scale"] = scale }, false, "");
            case "Guid": return Logical("string", "uuid");
            case "DateTime": return Logical("long", "timestamp-millis");
            case "DateTimeOffset":
                _notes.Add($"{where}: the time is kept as UTC; the original offset is lost.");
                return Logical("long", "timestamp-millis");
            case "DateOnly": return Logical("int", "date");
            case "TimeOnly": return Logical("int", "time-millis");
            case "TimeSpan":
                _notes.Add($"{where}: a TimeSpan is sent as a number of milliseconds (long).");
                return Plain("long");
            case "Uri": return new(JsonValue.Create("string"), true, "");
            case "object" or "dynamic" or "Object" or "JsonElement" or "JsonNode" or "JsonObject" or "JsonDocument":
                return Fail($"{name} has no fixed shape. Use a specific type.");
        }

        var type = Find(name, context);
        if (_errors.Count > 0 && type is null && _errors[^1].StartsWith(name + " is ambiguous")) return null;
        if (type is null) return Fail($"the type {name} wasn't found. Include its class, or keep it in the open folder.");
        if (type.Parts[0] is InterfaceDeclarationSyntax || type.Parts.Any(x => Has(x, SyntaxKind.AbstractKeyword)))
            return Fail($"{name} is abstract, so the actual fields aren't known. Use a concrete class.");
        if (type.Parts.Any(x => Attribute(x.AttributeLists, "JsonDerivedType", "KnownType") is not null))
            _notes.Add($"{where}: {name} has derived classes. Only the fields of {name} itself are included.");

        var isReference = type.Parts[0] is ClassDeclarationSyntax || type.Parts[0] is RecordDeclarationSyntax r && !r.ClassOrStructKeyword.IsKind(SyntaxKind.StructKeyword);
        if (type.Parts[0] is EnumDeclarationSyntax e)
        {
            _enums[type.Name] = _enums.TryGetValue(type.Name, out var same) && same.FullName != type.FullName
                ? throw new ToolException($"Two different enums are named {type.Name}. Rename one.") : type;
            if (Attribute(e.AttributeLists, "Flags") is not null)
            {
                _notes.Add($"{where}: {name} is a [Flags] enum, so it is sent as a number.");
                return e.BaseList?.Types[0].Type.ToString() is "long" or "ulong" or "uint" ? new(JsonValue.Create("long"), false, "") : new(JsonValue.Create("int"), false, "");
            }
            if (_defined.ContainsValue(type.FullName)) return new(JsonValue.Create(AvroNameOf(type)), false, "enum:" + name);
            var symbols = e.Members.Select(m => m.Identifier.ValueText).ToList();
            if (symbols.FirstOrDefault(s => !AvroSchema.IsName(s)) is { } bad) return Fail($"{name}.{bad} isn't a valid Avro symbol.");
            if (symbols.Count == 0) return Fail($"{name} has no values.");
            var schema = Named("enum", type);
            schema["symbols"] = new JsonArray(symbols.Select(s => (JsonNode)s).ToArray());
            if (symbols.FirstOrDefault(s => s is "Unknown" or "None" or "Unspecified" or "Undefined") is { } fallback) schema["default"] = fallback;
            else _notes.Add($"{name} has no Unknown value. Without one, old consumers fail when you add a new value later.");
            return new(schema, false, "enum:" + name);
        }
        return new(_defined.ContainsValue(type.FullName) ? JsonValue.Create(AvroNameOf(type)) : Record(type), isReference, "record");
    }

    private string AvroNameOf(Found t) => _defined.First(d => d.Value == t.FullName).Key;

    private (int, int) DecimalSize(SyntaxList<AttributeListSyntax> attributes, string where)
    {
        int precision = 0, scale = 0;
        if (Attribute(attributes, "Precision") is { ArgumentList: { } args })
        {
            var n = args.Arguments.Select(a => a.Expression is LiteralExpressionSyntax { Token.Value: int i } ? i : -1).ToList();
            (precision, scale) = (n.ElementAtOrDefault(0), n.ElementAtOrDefault(1));
        }
        else if (Text(Attribute(attributes, "Column"), "TypeName") is { } column && ColumnSize().Match(column) is { Success: true } m)
            (precision, scale) = (int.Parse(m.Groups[1].Value), m.Groups[2].Success ? int.Parse(m.Groups[2].Value) : 0);
        if (precision > 0 && scale >= 0 && scale <= precision) return (precision, scale);
        _guessedDecimals.Add(where);
        return (DefaultPrecision, DefaultScale);
    }

    [GeneratedRegex(@"^(?:decimal|numeric)\s*\(\s*(\d{1,3})\s*(?:,\s*(\d{1,3})\s*)?\)$", RegexOptions.IgnoreCase)]
    private static partial Regex ColumnSize();

    /// <summary>Carries simple starting values over, such as "= 0", "= []" or "= Status.New".</summary>
    private static bool Default(ExpressionSyntax? e, Mapped type, SyntaxNode context, out JsonNode? value, out bool carried)
    {
        value = null; carried = true;
        if (e is PostfixUnaryExpressionSyntax { RawKind: (int)SyntaxKind.SuppressNullableWarningExpression } bang) e = bang.Operand;
        if (e is null || e.IsKind(SyntaxKind.NullLiteralExpression) || e.IsKind(SyntaxKind.DefaultLiteralExpression)) return false;

        var negative = e is PrefixUnaryExpressionSyntax { RawKind: (int)SyntaxKind.UnaryMinusExpression };
        var literal = ((negative ? ((PrefixUnaryExpressionSyntax)e).Operand : e) as LiteralExpressionSyntax)?.Token.Value;
        try
        {
            value = type.Simple switch
            {
                "boolean" when e.IsKind(SyntaxKind.TrueLiteralExpression) => true,
                "boolean" when e.IsKind(SyntaxKind.FalseLiteralExpression) => false,
                "string" when literal is string or char => literal.ToString(),
                "string" when e.ToString() is "string.Empty" or "String.Empty" => "",
                "int" or "long" when literal is int or uint or long => negative ? -Convert.ToInt64(literal) : Convert.ToInt64(literal),
                "float" or "double" when literal is int or long or float or double => negative ? -Convert.ToDouble(literal) : Convert.ToDouble(literal),
                "bytes" when IsEmpty(e) => "",
                "array" when IsEmpty(e) => new JsonArray(),
                "map" when IsEmpty(e) => new JsonObject(),
                _ when type.Simple.StartsWith("enum:") && e is MemberAccessExpressionSyntax m && Name(m.Expression) == type.Simple[5..] => m.Name.Identifier.ValueText,
                _ => null,
            };
        }
        catch (OverflowException) { value = null; }
        carried = value is not null;
        return carried;

        static string Name(ExpressionSyntax x) => x is MemberAccessExpressionSyntax m ? m.Name.Identifier.ValueText : x.ToString();
        static bool IsEmpty(ExpressionSyntax x) => x switch
        {
            CollectionExpressionSyntax c => c.Elements.Count == 0,
            BaseObjectCreationExpressionSyntax n => n.Initializer is null && (n.ArgumentList?.Arguments.Count ?? 0) == 0,
            InvocationExpressionSyntax i => i.Expression.ToString() is var s && (s.StartsWith("Array.Empty<") || s.StartsWith("Enumerable.Empty<")),
            _ => false,
        };
    }

    // ---- Finding types ----

    private Found? Find(string name, SyntaxNode context)
    {
        if (_pasted is not null && Pick(name, Declarations(_pasted, name), context) is { } here) return here;
        var all = new List<BaseTypeDeclarationSyntax>();
        foreach (var file in guard.Files(guard.Root).Where(f => f.EndsWith(".cs", StringComparison.OrdinalIgnoreCase)))
        {
            if (!_files.ContainsKey(file))
            {
                string text;
                try { text = File.ReadAllText(file); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { continue; }
                if (!text.Contains(name)) continue;
            }
            all.AddRange(Declarations(Load(file), name));
        }
        return Pick(name, all, context);
    }

    private Found? Pick(string name, IEnumerable<BaseTypeDeclarationSyntax> declarations, SyntaxNode context)
    {
        var groups = declarations.GroupBy(NamespaceOf).Select(g => new Found(g.Key, name, g.ToList())).ToList();
        if (groups.Count < 2) return groups.FirstOrDefault();
        // The nearest namespace wins, then the ones the file imports.
        for (var space = NamespaceOf(context); ; space = space.Contains('.') ? space[..space.LastIndexOf('.')] : "")
        {
            if (groups.FirstOrDefault(g => g.Namespace == space) is { } near) return near;
            if (space == "") break;
        }
        var usings = context.SyntaxTree.GetRoot().DescendantNodes().OfType<UsingDirectiveSyntax>().Select(u => u.Name?.ToString()).ToHashSet();
        var imported = groups.Where(g => usings.Contains(g.Namespace)).ToList();
        if (imported.Count == 1) return imported[0];
        _errors.Add($"{name} is ambiguous. It exists in {string.Join(" and ", groups.Select(g => g.Namespace))}.");
        return null;
    }

    private Found Group(BaseTypeDeclarationSyntax type)
    {
        var (name, space) = (type.Identifier.ValueText, NamespaceOf(type));
        if (!Has(type, SyntaxKind.PartialKeyword)) return new(space, name, [type]);
        return Find(name, type) is { } found && found.Namespace == space ? found : new(space, name, [type]);
    }

    private static IEnumerable<BaseTypeDeclarationSyntax> Declarations(SyntaxNode root, string name) =>
        root.DescendantNodes().OfType<BaseTypeDeclarationSyntax>().Where(t => t.Identifier.ValueText == name);

    private SyntaxNode Load(string file) => _files.TryGetValue(file, out var root) ? root : _files[file] = Parse(File.ReadAllText(file), file);

    private static SyntaxNode Parse(string text, string path) =>
        CSharpSyntaxTree.ParseText(text, new CSharpParseOptions(LanguageVersion.Preview, DocumentationMode.Parse), path).GetRoot();

    private static string NamespaceOf(SyntaxNode node) =>
        string.Join('.', node.Ancestors().OfType<BaseNamespaceDeclarationSyntax>().Reverse().Select(n => n.Name.ToString()));

    private bool NullableEnabled(SyntaxNode node)
    {
        var last = node.SyntaxTree.GetRoot().DescendantTrivia(descendIntoTrivia: false).Where(t => t.SpanStart < node.SpanStart)
            .Select(t => t.GetStructure()).OfType<NullableDirectiveTriviaSyntax>().LastOrDefault();
        if (last is not null && !last.SettingToken.IsKind(SyntaxKind.RestoreKeyword)) return last.SettingToken.IsKind(SyntaxKind.EnableKeyword);
        var file = node.SyntaxTree.FilePath;
        if (file == "")
        {
            _notes.Add("The pasted code was read with nullable reference types on: a string without ? can't be null.");
            return true;
        }
        var folder = Path.GetDirectoryName(file)!;
        if (_nullableByFolder.TryGetValue(folder, out var known)) return known;
        for (var dir = folder; dir is not null && (dir + Path.DirectorySeparatorChar).StartsWith(guard.Root + Path.DirectorySeparatorChar); dir = Path.GetDirectoryName(dir))
            foreach (var project in Directory.GetFiles(dir, "*.csproj").Concat(Directory.GetFiles(dir, "Directory.Build.props")))
                if (NullableSetting().Match(File.ReadAllText(project)) is { Success: true } m)
                    return _nullableByFolder[folder] = m.Groups[1].Value.ToLowerInvariant() is "enable" or "annotations";
        _notes.Add("Nullable reference types are off in this project, so strings, lists and classes may be null unless marked [Required] or required.");
        return _nullableByFolder[folder] = false;
    }

    [GeneratedRegex(@"<Nullable>\s*(\w+)\s*</Nullable>", RegexOptions.IgnoreCase)]
    private static partial Regex NullableSetting();

    // ---- Small helpers ----

    private static bool Has(MemberDeclarationSyntax m, SyntaxKind kind) => m.Modifiers.Any(kind);

    private static SimpleNameSyntax Rightmost(TypeSyntax t) => t switch
    {
        QualifiedNameSyntax q => q.Right,
        AliasQualifiedNameSyntax a => a.Name,
        SimpleNameSyntax s => s,
        _ => SyntaxFactory.IdentifierName(t.ToString()),
    };

    private static AttributeSyntax? Attribute(SyntaxList<AttributeListSyntax> lists, params string[] names) =>
        lists.SelectMany(l => l.Attributes).FirstOrDefault(a =>
        {
            var name = Rightmost(a.Name).Identifier.ValueText;
            return names.Contains(name) || (name.EndsWith("Attribute") && names.Contains(name[..^9]));
        });

    private static string? Text(AttributeSyntax? a, string? argument) =>
        a?.ArgumentList?.Arguments.FirstOrDefault(x => x.NameEquals?.Name.Identifier.ValueText == argument)?.Expression is LiteralExpressionSyntax { Token.Value: string s } ? s : null;

    private static string? Doc(SyntaxNode node) => XmlText(node, e => e.StartTag.Name.ToString() == "summary");

    private static string? ParamDoc(SyntaxNode node, string name) => XmlText(node, e => e.StartTag.Name.ToString() == "param"
        && e.StartTag.Attributes.OfType<XmlNameAttributeSyntax>().Any(a => a.Identifier.ToString() == name));

    private static string? XmlText(SyntaxNode node, Func<XmlElementSyntax, bool> pick)
    {
        var element = node.GetLeadingTrivia().Select(t => t.GetStructure()).OfType<DocumentationCommentTriviaSyntax>()
            .SelectMany(d => d.Content.OfType<XmlElementSyntax>()).FirstOrDefault(pick);
        if (element is null) return null;
        var text = string.Concat(element.Content.Select(c => c switch
        {
            XmlTextSyntax t => string.Concat(t.TextTokens.Select(x => x.ValueText)),
            XmlEmptyElementSyntax e => e.Attributes.Select(a => a switch { XmlCrefAttributeSyntax r => r.Cref.ToString(), XmlNameAttributeSyntax r => r.Identifier.ToString(), _ => "" }).FirstOrDefault() ?? "",
            XmlElementSyntax e => string.Concat(e.Content.OfType<XmlTextSyntax>().SelectMany(t => t.TextTokens).Select(x => x.ValueText)),
            _ => "",
        }));
        text = string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return text == "" ? null : text;
    }
}
