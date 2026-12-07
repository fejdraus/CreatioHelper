using System.Buffers;
using System.Text;
using System.Text.Json;
using CreatioHelper.Domain.Entities.Events;
using Xunit;

namespace CreatioHelper.Tests.Sync;

public class EventPayloadShapeTests
{
    private static readonly JsonSerializerOptions TheShapeTheOldWriterUsed = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull
    };

    private static string WriteWithReflection(object? payload)
    {
        return JsonSerializer.Serialize(new { data = payload }, TheShapeTheOldWriterUsed);
    }

    [Fact]
    public void AnonymousPayloadKeepsItsFields()
    {
        var payload = new { BuffersUsed = 90, MaxBuffers = 100 };

        var before = WriteWithReflection(payload);
        var after = WriteThroughTheNewWriter(payload);

        Assert.Equal(before, after);
    }

    [Fact]
    public void DictionaryPayloadKeepsItsEntries()
    {
        var payload = new Dictionary<string, object?> { ["folderId"] = "f1", ["files"] = 3 };

        Assert.Equal(WriteWithReflection(payload), WriteThroughTheNewWriter(payload));
    }

    private static string WriteThroughTheNewWriter(object? payload)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WritePropertyName("data");
            var method = typeof(SyncEvent).Assembly.GetType("CreatioHelper.Infrastructure.Services.Sync.JsonValueWriter")
                ?? Type.GetType("CreatioHelper.Infrastructure.Services.Sync.JsonValueWriter, CreatioHelper.Infrastructure");
            method!.GetMethod("Write")!.Invoke(null, new object?[] { writer, payload });
            writer.WriteEndObject();
        }

        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }
}