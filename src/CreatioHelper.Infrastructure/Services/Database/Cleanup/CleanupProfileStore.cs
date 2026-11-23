using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using CreatioHelper.Application.Interfaces;
using CreatioHelper.Domain.Entities;
using CreatioHelper.Domain.Entities.Cleanup;

namespace CreatioHelper.Infrastructure.Services.Database.Cleanup;

public sealed class CleanupProfileStore : ICleanupProfileStore
{
    private const string ResourcePrefix = "CreatioHelper.Infrastructure.Resources.CleanupProfiles.";

    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNameCaseInsensitive = true,
        Converters = { new JsonStringEnumConverter() }
    };

    private readonly Lazy<IReadOnlyList<CleanupDecisionProfile>> _profiles = new(Load);

    public IReadOnlyList<CleanupDecisionProfile> All()
    {
        return _profiles.Value;
    }

    public CleanupDecisionProfile? Resolve(CreatioProductInfo product)
    {
        if (string.IsNullOrWhiteSpace(product.Product) || string.IsNullOrWhiteSpace(product.ConfigurationVersion))
        {
            return null;
        }

        string major = MajorVersion(product.ConfigurationVersion);
        return _profiles.Value.FirstOrDefault(profile =>
            string.Equals(profile.Product, product.Product, StringComparison.OrdinalIgnoreCase)
            && string.Equals(MajorVersion(profile.Version), major, StringComparison.OrdinalIgnoreCase));
    }

    private static string MajorVersion(string version)
    {
        var parts = version.Split('.', StringSplitOptions.RemoveEmptyEntries);
        return parts.Length >= 2 ? parts[0] + "." + parts[1] : version;
    }

    private static IReadOnlyList<CleanupDecisionProfile> Load()
    {
        var assembly = Assembly.GetExecutingAssembly();
        var profiles = new List<CleanupDecisionProfile>();
        foreach (var name in assembly.GetManifestResourceNames().Where(n => n.StartsWith(ResourcePrefix, StringComparison.Ordinal)))
        {
            using var stream = assembly.GetManifestResourceStream(name);
            if (stream is null)
            {
                continue;
            }

            using var reader = new StreamReader(stream);
            var profile = JsonSerializer.Deserialize<CleanupDecisionProfile>(reader.ReadToEnd(), Options);
            if (profile is not null)
            {
                profiles.Add(profile);
            }
        }

        return profiles;
    }
}
