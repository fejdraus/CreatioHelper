using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using CreatioHelper.Application.Interfaces;
using CreatioHelper.Domain.Entities.Cleanup;

namespace CreatioHelper.Infrastructure.Services.Database.Cleanup;

public sealed class FileCleanupSettingsProfileStore : ICleanupSettingsProfileStore
{
    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        WriteIndented = true
    };

    private readonly string _root;

    public FileCleanupSettingsProfileStore()
        : this(DefaultFolder())
    {
    }

    public FileCleanupSettingsProfileStore(string root)
    {
        _root = root;
    }

    public static string DefaultFolder()
    {
        var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        return Path.Combine(appData, "CreatioHelper", "cleanup-profiles");
    }

    public Task<IReadOnlyList<string>> ListAsync(string scope, CancellationToken cancellationToken)
    {
        string folder = FolderFor(scope);
        if (!Directory.Exists(folder))
        {
            return Task.FromResult<IReadOnlyList<string>>(Array.Empty<string>());
        }

        var names = Directory.EnumerateFiles(folder, "*.json")
            .Select(Path.GetFileNameWithoutExtension)
            .Where(name => !string.IsNullOrWhiteSpace(name))
            .Select(name => name!)
            .OrderBy(name => name, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
        return Task.FromResult<IReadOnlyList<string>>(names);
    }

    public async Task<CleanupSettingsProfile?> LoadAsync(string scope, string name, CancellationToken cancellationToken)
    {
        string path = PathFor(scope, name);
        if (!File.Exists(path))
        {
            return null;
        }

        await using var stream = File.OpenRead(path);
        return await JsonSerializer.DeserializeAsync<CleanupSettingsProfile>(stream, SerializerOptions, cancellationToken);
    }

    public async Task SaveAsync(string scope, CleanupSettingsProfile profile, CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(FolderFor(scope));
        string json = JsonSerializer.Serialize(profile, SerializerOptions);
        await File.WriteAllTextAsync(PathFor(scope, profile.Name), json, new UTF8Encoding(false), cancellationToken);
    }

    public Task DeleteAsync(string scope, string name, CancellationToken cancellationToken)
    {
        string path = PathFor(scope, name);
        if (File.Exists(path))
        {
            File.Delete(path);
        }

        return Task.CompletedTask;
    }

    public async Task<CleanupSettingsProfile?> ReadFileAsync(string path, CancellationToken cancellationToken)
    {
        await using var stream = File.OpenRead(path);
        return await JsonSerializer.DeserializeAsync<CleanupSettingsProfile>(stream, SerializerOptions, cancellationToken);
    }

    public async Task WriteFileAsync(string path, CleanupSettingsProfile profile, CancellationToken cancellationToken)
    {
        string? folder = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(folder))
        {
            Directory.CreateDirectory(folder);
        }

        string json = JsonSerializer.Serialize(profile, SerializerOptions);
        await File.WriteAllTextAsync(path, json, new UTF8Encoding(false), cancellationToken);
    }

    private string FolderFor(string scope)
    {
        return Path.Combine(_root, ScopeFolderName(scope));
    }

    private string PathFor(string scope, string name)
    {
        return Path.Combine(FolderFor(scope), Safe(name) + ".json");
    }

    private static string ScopeFolderName(string scope)
    {
        string trimmed = (scope ?? string.Empty).Trim();
        if (trimmed.Length == 0)
        {
            return "no-site";
        }

        string label = Safe(Path.GetFileName(trimmed.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)));
        if (label.Length == 0)
        {
            label = "site";
        }

        byte[] digest = SHA256.HashData(Encoding.UTF8.GetBytes(trimmed.ToLowerInvariant()));
        return label + "-" + Convert.ToHexString(digest, 0, 4).ToLowerInvariant();
    }

    private static string Safe(string value)
    {
        var builder = new StringBuilder(value.Length);
        var invalid = Path.GetInvalidFileNameChars();
        foreach (char symbol in value.Trim())
        {
            builder.Append(invalid.Contains(symbol) ? '_' : symbol);
        }

        string safe = builder.ToString();
        if (safe.Length == 0)
        {
            throw new InvalidOperationException("the profile name has no characters a file name can hold");
        }

        return safe;
    }
}
