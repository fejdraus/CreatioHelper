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
using CreatioHelper.Domain.Serialization;

namespace CreatioHelper.Infrastructure.Services.Database.Cleanup;

public sealed class FileCleanupSettingsProfileStore : ICleanupSettingsProfileStore
{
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

        var profile = await ReadAsync(path, cancellationToken);
        if (profile is null || profile.Id != Guid.Empty)
        {
            return profile;
        }

        var stamped = profile with { Id = Guid.NewGuid() };
        await SaveAsync(scope, stamped, cancellationToken);
        return stamped;
    }

    public async Task<CleanupSettingsProfile?> LoadByIdAsync(string scope, Guid id, CancellationToken cancellationToken)
    {
        if (id == Guid.Empty)
        {
            return null;
        }

        string folder = FolderFor(scope);
        if (!Directory.Exists(folder))
        {
            return null;
        }

        foreach (string path in Directory.EnumerateFiles(folder, "*.json"))
        {
            var profile = await ReadAsync(path, cancellationToken);
            if (profile is not null && profile.Id == id)
            {
                return profile;
            }
        }

        return null;
    }

    private static async Task<CleanupSettingsProfile?> ReadAsync(string path, CancellationToken cancellationToken)
    {
        await using var stream = File.OpenRead(path);
        return await JsonSerializer.DeserializeAsync(stream, CleanupJsonContext.Default.CleanupSettingsProfile, cancellationToken);
    }

    public async Task SaveAsync(string scope, CleanupSettingsProfile profile, CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(FolderFor(scope));
        var stored = profile.Id == Guid.Empty ? profile with { Id = Guid.NewGuid() } : profile;
        string json = JsonSerializer.Serialize(stored, CleanupJsonContext.Default.CleanupSettingsProfile);
        await File.WriteAllTextAsync(PathFor(scope, stored.Name), json, new UTF8Encoding(false), cancellationToken);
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
        return await JsonSerializer.DeserializeAsync(stream, CleanupJsonContext.Default.CleanupSettingsProfile, cancellationToken);
    }

    public async Task WriteFileAsync(string path, CleanupSettingsProfile profile, CancellationToken cancellationToken)
    {
        string? folder = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(folder))
        {
            Directory.CreateDirectory(folder);
        }

        string json = JsonSerializer.Serialize(profile, CleanupJsonContext.Default.CleanupSettingsProfile);
        await File.WriteAllTextAsync(path, json, new UTF8Encoding(false), cancellationToken);
    }

    public Task<int> ImportFolderAsync(string scope, string folder, CancellationToken cancellationToken)
    {
        return Task.FromResult(0);
    }


    public static string LegacyFolderFor(string sitePath)
    {
        return Path.Combine(DefaultFolder(), ScopeFolderName(sitePath));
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
