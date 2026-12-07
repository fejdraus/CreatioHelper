using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using CreatioHelper.Application.Interfaces;
using CreatioHelper.Domain.Entities.Cleanup;
using CreatioHelper.Domain.Serialization;
using Microsoft.Data.SqlClient;

namespace CreatioHelper.Infrastructure.Services.Database.Cleanup;

public sealed class MsSqlCleanupSettingsProfileStore : ICleanupSettingsProfileStore
{
    private const string Table = "_ch_cleanup_profile";

    public async Task<IReadOnlyList<string>> ListAsync(string scope, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(scope, cancellationToken);
        if (connection is null)
        {
            return Array.Empty<string>();
        }

        await EnsureTableAsync(connection, cancellationToken);
        var names = new List<string>();
        await using var command = new SqlCommand($"SELECT Name FROM {Table} ORDER BY Name", connection);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            names.Add(reader.GetString(0));
        }

        return names;
    }

    public async Task<CleanupSettingsProfile?> LoadAsync(string scope, string name, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(scope, cancellationToken);
        if (connection is null)
        {
            return null;
        }

        await EnsureTableAsync(connection, cancellationToken);
        await using var command = new SqlCommand($"SELECT Id, ProfileJson FROM {Table} WHERE Name = @name", connection);
        command.Parameters.AddWithValue("@name", name);
        return await ReadOneAsync(command, cancellationToken);
    }

    public async Task<CleanupSettingsProfile?> LoadByIdAsync(string scope, Guid id, CancellationToken cancellationToken)
    {
        if (id == Guid.Empty)
        {
            return null;
        }

        await using var connection = await OpenAsync(scope, cancellationToken);
        if (connection is null)
        {
            return null;
        }

        await EnsureTableAsync(connection, cancellationToken);
        await using var command = new SqlCommand($"SELECT Id, ProfileJson FROM {Table} WHERE Id = @id", connection);
        command.Parameters.AddWithValue("@id", id);
        return await ReadOneAsync(command, cancellationToken);
    }

    public async Task SaveAsync(string scope, CleanupSettingsProfile profile, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(scope, cancellationToken);
        if (connection is null)
        {
            throw new InvalidOperationException("the profile cannot be saved: this site has no connection string the cleanup can read");
        }

        await EnsureTableAsync(connection, cancellationToken);
        var stored = profile.Id == Guid.Empty ? profile with { Id = Guid.NewGuid() } : profile;
        const string sql = @"
MERGE _ch_cleanup_profile AS target
USING (SELECT @id AS Id, @name AS Name) AS source ON target.Id = source.Id OR target.Name = source.Name
WHEN MATCHED THEN UPDATE SET Name = @name, SavedOn = @savedOn, ProfileJson = @json
WHEN NOT MATCHED THEN INSERT (Id, Name, SavedOn, ProfileJson) VALUES (@id, @name, @savedOn, @json);";
        await using var command = new SqlCommand(sql, connection);
        command.Parameters.AddWithValue("@id", stored.Id);
        command.Parameters.AddWithValue("@name", stored.Name);
        command.Parameters.AddWithValue("@savedOn", stored.SavedOn);
        command.Parameters.AddWithValue("@json", JsonSerializer.Serialize(stored, CleanupJsonContext.Default.CleanupSettingsProfile));
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task DeleteAsync(string scope, string name, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(scope, cancellationToken);
        if (connection is null)
        {
            return;
        }

        await EnsureTableAsync(connection, cancellationToken);
        await using var command = new SqlCommand($"DELETE FROM {Table} WHERE Name = @name", connection);
        command.Parameters.AddWithValue("@name", name);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<CleanupSettingsProfile?> ReadFileAsync(string path, CancellationToken cancellationToken)
    {
        if (!File.Exists(path))
        {
            return null;
        }

        await using var stream = File.OpenRead(path);
        return await JsonSerializer.DeserializeAsync(stream, CleanupJsonContext.Default.CleanupSettingsProfile, cancellationToken);
    }

    public async Task WriteFileAsync(string path, CleanupSettingsProfile profile, CancellationToken cancellationToken)
    {
        string json = JsonSerializer.Serialize(profile, CleanupJsonContext.Default.CleanupSettingsProfile);
        await File.WriteAllTextAsync(path, json, new UTF8Encoding(false), cancellationToken);
    }

    public async Task<int> ImportFolderAsync(string scope, string folder, CancellationToken cancellationToken)
    {
        if (!Directory.Exists(folder))
        {
            return 0;
        }

        var existing = await ListAsync(scope, cancellationToken);
        var known = new HashSet<string>(existing, StringComparer.OrdinalIgnoreCase);
        int moved = 0;
        foreach (string path in Directory.EnumerateFiles(folder, "*.json"))
        {
            var profile = await ReadFileAsync(path, cancellationToken);
            if (profile is null)
            {
                continue;
            }

            if (known.Contains(profile.Name))
            {
                continue;
            }

            await SaveAsync(scope, profile, cancellationToken);
            moved++;
            MarkMoved(path);
        }

        return moved;
    }

    private static void MarkMoved(string path)
    {
        string moved = path + ".moved";
        if (File.Exists(moved))
        {
            File.Delete(moved);
        }

        File.Move(path, moved);
    }

    private static async Task<CleanupSettingsProfile?> ReadOneAsync(SqlCommand command, CancellationToken cancellationToken)
    {
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            return null;
        }

        var id = reader.GetGuid(0);
        var profile = JsonSerializer.Deserialize(reader.GetString(1), CleanupJsonContext.Default.CleanupSettingsProfile);
        return profile is null ? null : profile with { Id = id };
    }

    private static async Task<SqlConnection?> OpenAsync(string scope, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(scope))
        {
            return null;
        }

        SqlConnectionStringBuilder builder;
        try
        {
            builder = new SqlConnectionStringBuilder(MsSqlConnectionStrings.Normalize(scope));
        }
        catch (ArgumentException)
        {
            return null;
        }

        var connection = new SqlConnection(builder.ConnectionString);
        await connection.OpenAsync(cancellationToken);
        return connection;
    }

    private static async Task EnsureTableAsync(SqlConnection connection, CancellationToken cancellationToken)
    {
        const string sql = @"
IF OBJECT_ID('_ch_cleanup_profile', 'U') IS NULL
CREATE TABLE _ch_cleanup_profile (
    Id uniqueidentifier NOT NULL PRIMARY KEY,
    Name nvarchar(200) NOT NULL,
    SavedOn datetimeoffset NOT NULL,
    ProfileJson nvarchar(max) NOT NULL);
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'UX_ch_cleanup_profile_Name' AND object_id = OBJECT_ID('_ch_cleanup_profile'))
CREATE UNIQUE INDEX UX_ch_cleanup_profile_Name ON _ch_cleanup_profile (Name);";
        await using var command = new SqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }
}
