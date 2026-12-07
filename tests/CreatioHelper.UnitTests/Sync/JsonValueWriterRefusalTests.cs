using System;
using System.Buffers;
using System.Text;
using System.Text.Json;
using CreatioHelper.Domain.Entities.Events;
using Xunit;

namespace CreatioHelper.Tests.Sync;

public class JsonValueWriterRefusalTests
{
    private sealed class Loop
    {
        public string Name { get; set; } = "a";

        public Loop? Self { get; set; }
    }

    [Fact]
    public void APayloadTheSerializerRefusesBecomesAMarkerInsteadOfThrowing()
    {
        var loop = new Loop();
        loop.Self = loop;

        string json = Write(loop);

        Assert.Contains("unserializable", json);
        Assert.Contains(nameof(Loop), json);
        using var parsed = JsonDocument.Parse(json);
        Assert.True(parsed.RootElement.TryGetProperty("Data", out _));
    }

    [Fact]
    public void AnOrdinaryPayloadIsStillWrittenWhole()
    {
        string json = Write(new { FilesSent = 3 });

        Assert.Contains("filesSent", json);
        Assert.DoesNotContain("unserializable", json);
    }

    [Fact]
    public void ABareNonFiniteNumberStaysReadableInsteadOfBreakingTheDocument()
    {
        string json = Write(double.NaN);

        Assert.Contains("NaN", json);
        using var parsed = JsonDocument.Parse(json);
        Assert.Equal("NaN", parsed.RootElement.GetProperty("Data").GetString());
    }

    [Fact]
    public void ANonFiniteNumberInsideAPayloadBecomesAMarkerInsteadOfThrowing()
    {
        string json = Write(new System.Collections.Generic.Dictionary<string, object> { ["rate"] = double.NaN });

        using var parsed = JsonDocument.Parse(json);
        Assert.True(parsed.RootElement.TryGetProperty("Data", out _));
        Assert.Contains("unserializable", json);
    }

    private static string Write(object? payload)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WritePropertyName("Data");
            var type = typeof(SyncEvent).Assembly.GetType("CreatioHelper.Infrastructure.Services.Sync.JsonValueWriter")
                ?? Type.GetType("CreatioHelper.Infrastructure.Services.Sync.JsonValueWriter, CreatioHelper.Infrastructure");
            type!.GetMethod("Write")!.Invoke(null, new object?[] { writer, payload });
            writer.WriteEndObject();
        }

        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }
}
