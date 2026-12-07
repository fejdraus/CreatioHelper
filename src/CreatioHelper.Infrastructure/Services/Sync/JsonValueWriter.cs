using System.Buffers;
using System.Globalization;
using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace CreatioHelper.Infrastructure.Services.Sync;

internal static class JsonValueWriter
{
    private static readonly JsonSerializerOptions StructuredShape = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    [UnconditionalSuppressMessage("Trimming", "IL2026",
        Justification = "Event payloads carry caller-supplied shapes. A shape the serializer refuses is written as an object naming the type instead, so no caller has to guess which exception the runtime raises.")]
    [UnconditionalSuppressMessage("AOT", "IL3050",
        Justification = "Event payloads carry caller-supplied shapes. A shape the serializer refuses is written as an object naming the type instead, so no caller has to guess which exception the runtime raises.")]
    private static void WriteStructured(Utf8JsonWriter writer, object value)
    {
        var shaped = new ArrayBufferWriter<byte>();
        try
        {
            using var probe = new Utf8JsonWriter(shaped);
            JsonSerializer.Serialize(probe, value, value.GetType(), StructuredShape);
        }
        catch (Exception ex) when (ex is NotSupportedException or JsonException or InvalidOperationException or ArgumentException)
        {
            writer.WriteStartObject();
            writer.WriteString("unserializable", value.GetType().Name);
            writer.WriteString("why", ex.GetType().Name);
            writer.WriteEndObject();
            return;
        }

        writer.WriteRawValue(shaped.WrittenSpan);
    }

    private static void WriteNumber(Utf8JsonWriter writer, double number)
    {
        if (double.IsFinite(number))
        {
            writer.WriteNumberValue(number);
            return;
        }

        writer.WriteStringValue(number.ToString(CultureInfo.InvariantCulture));
    }

    public static void Write(Utf8JsonWriter writer, object? value)
    {
        switch (value)
        {
            case null:
                writer.WriteNullValue();
                break;
            case string text:
                writer.WriteStringValue(text);
                break;
            case bool flag:
                writer.WriteBooleanValue(flag);
                break;
            case int number:
                writer.WriteNumberValue(number);
                break;
            case long number:
                writer.WriteNumberValue(number);
                break;
            case double number:
                WriteNumber(writer, number);
                break;
            case float number:
                WriteNumber(writer, number);
                break;
            case decimal number:
                writer.WriteNumberValue(number);
                break;
            case DateTime moment:
                writer.WriteStringValue(moment);
                break;
            case DateTimeOffset moment:
                writer.WriteStringValue(moment);
                break;
            case TimeSpan span:
                writer.WriteStringValue(span.ToString());
                break;
            case Guid id:
                writer.WriteStringValue(id);
                break;
            case JsonElement element:
                element.WriteTo(writer);
                break;
            default:
                WriteStructured(writer, value);
                break;
        }
    }
}
