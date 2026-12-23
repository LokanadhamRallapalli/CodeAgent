using System.Collections;
using System.Globalization;
using System.Numerics;
using System.Reflection;
using System.Runtime.Serialization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Avro;
using Avro.Generic;
using Avro.Util;

namespace __Service__.Messaging;

/// <summary>Converts between the C# contract and Avro records, following Contracts/__Entity__.avsc.</summary>
public static class AvroMapper
{
    private static readonly JsonSerializerOptions Json = new() { Converters = { new JsonStringEnumConverter() } };

    public static RecordSchema Schema { get; } = Load();

    private static RecordSchema Load()
    {
        using var stream = typeof(AvroMapper).Assembly.GetManifestResourceStream("message.avsc")!;
        using var reader = new StreamReader(stream);
        return (RecordSchema)Avro.Schema.Parse(reader.ReadToEnd());
    }

    public static GenericRecord ToAvro(Contracts.__Entity__ item) => ToRecord(item, Schema);

    public static Contracts.__Entity__ FromAvro(GenericRecord record) =>
        ToJson(record, typeof(Contracts.__Entity__)).Deserialize<Contracts.__Entity__>(Json)!;

    public static string? FindProblem(Contracts.__Entity__ item)
    {
        try { ToAvro(item); return null; }
        catch (Exception e) when (e is AvroException or OverflowException) { return e.Message; }
    }

    private static Dictionary<string, PropertyInfo> Properties(Type type) =>
        type.GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .ToDictionary(p => p.GetCustomAttribute<DataMemberAttribute>()?.Name ?? p.Name);

    private static GenericRecord ToRecord(object item, RecordSchema schema)
    {
        var record = new GenericRecord(schema);
        var properties = Properties(item.GetType());
        foreach (var field in schema.Fields)
            record.Add(field.Name, ToValue(properties[field.Name].GetValue(item), field.Schema, field.Name));
        return record;
    }

    private static object? ToValue(object? value, Avro.Schema schema, string name)
    {
        if (schema is UnionSchema union)
            return value is null ? null : ToValue(value, union.Schemas.First(s => s.Tag != Avro.Schema.Type.Null), name);
        if (value is null) throw new AvroException($"{name} can't be null.");
        return schema switch
        {
            LogicalSchema logical => logical.LogicalTypeName switch
            {
                "decimal" => ToDecimal(Convert.ToDecimal(value, CultureInfo.InvariantCulture),
                    int.Parse(logical.GetProperty("precision")), int.Parse(logical.GetProperty("scale") ?? "0"), name),
                "timestamp-millis" => value is DateTimeOffset offset ? offset.UtcDateTime : ToUtc((DateTime)value),
                "date" => ((DateOnly)value).ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc),
                "time-millis" => ((TimeOnly)value).ToTimeSpan(),
                _ => value,
            },
            RecordSchema record => ToRecord(value, record),
            EnumSchema e => e.Contains(value.ToString()!) ? new GenericEnum(e, value.ToString()!) : throw new AvroException($"{name}: {value} isn't a known value."),
            ArraySchema array => ((IEnumerable)value).Cast<object?>().Select(x => ToValue(x, array.ItemSchema, name)).ToArray(),
            MapSchema map => ((IEnumerable)value).Cast<object>().ToDictionary(
                x => (string)x.GetType().GetProperty("Key")!.GetValue(x)!,
                x => ToValue(x.GetType().GetProperty("Value")!.GetValue(x), map.ValueSchema, name)!),
            _ => schema.Tag switch
            {
                Avro.Schema.Type.Int => Convert.ToInt32(value),
                Avro.Schema.Type.Long => value is TimeSpan span ? (long)span.TotalMilliseconds : Convert.ToInt64(value),
                Avro.Schema.Type.String => value.ToString(),
                Avro.Schema.Type.Bytes => value is ReadOnlyMemory<byte> memory ? memory.ToArray() : value is Memory<byte> m ? m.ToArray() : value,
                _ => value,
            },
        };
    }

    // A time without a zone is taken as UTC rather than the server's local time.
    private static DateTime ToUtc(DateTime value) =>
        value.Kind == DateTimeKind.Unspecified ? DateTime.SpecifyKind(value, DateTimeKind.Utc) : value.ToUniversalTime();

    /// <summary>Never rounds: a value with too many decimals or digits is an error.</summary>
    private static AvroDecimal ToDecimal(decimal value, int precision, int scale, string name)
    {
        var bits = decimal.GetBits(value);
        var number = (new BigInteger((uint)bits[2]) << 64) + (new BigInteger((uint)bits[1]) << 32) + (uint)bits[0];
        if (value < 0) number = -number;
        for (var extra = value.Scale - scale; extra > 0; extra--)
        {
            number = BigInteger.DivRem(number, 10, out var lost);
            if (lost != 0) throw new AvroException($"{name}: {value.ToString(CultureInfo.InvariantCulture)} has more than {scale} decimals.");
        }
        if (scale > value.Scale) number *= BigInteger.Pow(10, scale - value.Scale);
        if (BigInteger.Abs(number) >= BigInteger.Pow(10, precision)) throw new AvroException($"{name}: the number has too many digits.");
        return new AvroDecimal(number, scale);
    }

    /// <summary>Goes through JSON, so defaults, required properties and enums follow the same rules as the API.</summary>
    private static JsonNode? ToJson(object? value, Type type)
    {
        type = Nullable.GetUnderlyingType(type) ?? type;
        switch (value)
        {
            case null: return null;
            case GenericRecord record:
                var result = new JsonObject();
                foreach (var (name, property) in Properties(type))
                    if (record.TryGetValue(name, out var field)) result[property.Name] = ToJson(field, property.PropertyType);
                return result;
            case GenericEnum e: return e.Value;
            case AvroDecimal d: return JsonValue.Create(AvroDecimal.ToDecimal(d));
            case DateTime date when type == typeof(DateOnly): return JsonSerializer.SerializeToNode(DateOnly.FromDateTime(date));
            case TimeSpan time when type == typeof(TimeOnly): return JsonSerializer.SerializeToNode(TimeOnly.FromTimeSpan(time));
            case long ms when type == typeof(TimeSpan): return JsonSerializer.SerializeToNode(TimeSpan.FromMilliseconds(ms));
            case byte[] or string: return JsonSerializer.SerializeToNode(value);
            case IDictionary<string, object> map:
                var item = type.GetGenericArguments()[1];
                return new JsonObject(map.Select(x => KeyValuePair.Create(x.Key, ToJson(x.Value, item))));
            case IEnumerable list:
                var element = type.IsArray ? type.GetElementType()! : type.GetGenericArguments()[0];
                return new JsonArray(list.Cast<object?>().Select(x => ToJson(x, element)).ToArray());
            default: return JsonSerializer.SerializeToNode(value);
        }
    }
}
