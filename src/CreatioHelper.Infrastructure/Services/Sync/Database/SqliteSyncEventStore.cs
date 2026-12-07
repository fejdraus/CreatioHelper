using System.Buffers;
using System.Text;
using System.Text.Json;
using CreatioHelper.Application.Interfaces;
using CreatioHelper.Infrastructure.Services.Sync;
using CreatioHelper.Domain.Entities.Events;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;

namespace CreatioHelper.Infrastructure.Services.Sync.Database;

public partial class SqliteSyncEventStore : ISyncEventStore
{
    private readonly ILogger<SqliteSyncEventStore> _logger;
    private readonly string _connectionString;

    public SqliteSyncEventStore(ILogger<SqliteSyncEventStore> logger, string connectionString)
    {
        _logger = logger;
        _connectionString = connectionString;
    }

    public async Task AppendAsync(IReadOnlyList<SyncEvent> events, CancellationToken cancellationToken = default)
    {
        if (events.Count == 0)
        {
            return;
        }

        using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);

        using var transaction = await connection.BeginTransactionAsync(cancellationToken);

        using var command = connection.CreateCommand();
        command.Transaction = (SqliteTransaction)transaction;
        command.CommandText = @"
            INSERT INTO sync_events (event_type, folder_id, device_id, file_name, event_data, timestamp)
            VALUES (@type, @folder, @device, @file, @data, @timestamp)";

        var typeParameter = command.Parameters.Add("@type", SqliteType.Text);
        var folderParameter = command.Parameters.Add("@folder", SqliteType.Text);
        var deviceParameter = command.Parameters.Add("@device", SqliteType.Text);
        var fileParameter = command.Parameters.Add("@file", SqliteType.Text);
        var dataParameter = command.Parameters.Add("@data", SqliteType.Text);
        var timestampParameter = command.Parameters.Add("@timestamp", SqliteType.Text);

        foreach (var syncEvent in events)
        {
            typeParameter.Value = syncEvent.Type.ToString();
            folderParameter.Value = (object?)syncEvent.FolderId ?? DBNull.Value;
            deviceParameter.Value = (object?)syncEvent.DeviceId ?? DBNull.Value;
            fileParameter.Value = (object?)syncEvent.FilePath ?? DBNull.Value;
            dataParameter.Value = Serialize(syncEvent);
            timestampParameter.Value = syncEvent.Time.ToString("O");

            await command.ExecuteNonQueryAsync(cancellationToken);
        }

        await transaction.CommitAsync(cancellationToken);
    }

    public async Task<List<SyncEvent>> LoadRecentAsync(int limit, CancellationToken cancellationToken = default)
    {
        var events = new List<SyncEvent>();

        using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);

        using var command = connection.CreateCommand();
        command.CommandText = @"
            SELECT event_type, folder_id, device_id, file_name, event_data, timestamp
            FROM sync_events
            ORDER BY id DESC
            LIMIT @limit";
        command.Parameters.AddWithValue("@limit", limit);

        using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var syncEvent = Deserialize(reader.IsDBNull(4) ? null : reader.GetString(4));

            if (Enum.TryParse<SyncEventType>(reader.GetString(0), out var eventType))
            {
                syncEvent.Type = eventType;
            }

            syncEvent.FolderId = reader.IsDBNull(1) ? null : reader.GetString(1);
            syncEvent.DeviceId = reader.IsDBNull(2) ? null : reader.GetString(2);
            syncEvent.FilePath = reader.IsDBNull(3) ? null : reader.GetString(3);

            if (DateTime.TryParse(reader.GetString(5), null, System.Globalization.DateTimeStyles.RoundtripKind, out var timestamp))
            {
                syncEvent.Time = timestamp;
            }

            events.Add(syncEvent);
        }

        events.Reverse();
        return events;
    }

    private string Serialize(SyncEvent syncEvent)
    {
        try
        {
            return Write(syncEvent, syncEvent.Data);
        }
        catch (Exception ex) when (ex is NotSupportedException or JsonException)
        {
            _logger.LogDebug(ex, "Event payload of type {Type} could not be serialized", syncEvent.Type);
            return Write(syncEvent, null);
        }
    }

    private static string Write(SyncEvent syncEvent, object? data)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            WriteNullableString(writer, "Message", syncEvent.Message);
            WriteNullableString(writer, "Priority", syncEvent.Priority.ToString());
            writer.WritePropertyName("Data");
            JsonValueWriter.Write(writer, data);
            writer.WriteEndObject();
        }

        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    private static void WriteNullableString(Utf8JsonWriter writer, string name, string? value)
    {
        if (value == null)
        {
            writer.WriteNull(name);
        }
        else
        {
            writer.WriteString(name, value);
        }
    }

    private static SyncEvent Deserialize(string? json)
    {
        var syncEvent = new SyncEvent();

        if (string.IsNullOrEmpty(json))
        {
            return syncEvent;
        }

        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;

            if (root.TryGetProperty("Message", out var message) && message.ValueKind == JsonValueKind.String)
            {
                syncEvent.Message = message.GetString() ?? string.Empty;
            }

            if (root.TryGetProperty("Data", out var data) && data.ValueKind != JsonValueKind.Null)
            {
                syncEvent.Data = data.Clone();
            }

            if (root.TryGetProperty("Priority", out var priorityText)
                && Enum.TryParse<EventPriority>(priorityText.GetString(), out var priority))
            {
                syncEvent.Priority = priority;
            }
        }
        catch (JsonException)
        {
        }

        return syncEvent;
    }
}
