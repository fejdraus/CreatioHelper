using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

using CreatioHelper.Domain.Entities;
using CreatioHelper.Domain.Serialization;

namespace CreatioHelper.Infrastructure.Services
{
    public static class AppSettingsService
    {
        private const string SettingsFile = "settings.json";

        private static readonly JsonTypeInfo<DtoAppSettings> WriteTypeInfo = BuildWriteTypeInfo();

        private static JsonTypeInfo<DtoAppSettings> BuildWriteTypeInfo()
        {
            var options = new JsonSerializerOptions(AppSettingsJsonContext.Default.Options)
            {
                Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
            };

            return (JsonTypeInfo<DtoAppSettings>)options.GetTypeInfo(typeof(DtoAppSettings));
        }
        public static async Task<AppSettings> LoadAsync(CancellationToken cancellationToken = default)
        {
            if (!File.Exists(SettingsFile))
                return new AppSettings();

            try
            {
                string json = await File.ReadAllTextAsync(SettingsFile, cancellationToken).ConfigureAwait(false);
                var dtoAppSettings = JsonSerializer.Deserialize(json, AppSettingsJsonContext.Default.DtoAppSettings) ?? new DtoAppSettings();
                return dtoAppSettings.ToSettings();
            }
            catch (Exception)
            {
                // Exception logging can be added here
                return new AppSettings();
            }
        }

        public static AppSettings Load()
        {
            return Load(SettingsFile);
        }

        public static AppSettings Load(string path)
        {
            if (!File.Exists(path))
                return new AppSettings();

            try
            {
                string json = File.ReadAllText(path);
                var dtoAppSettings = JsonSerializer.Deserialize(json, AppSettingsJsonContext.Default.DtoAppSettings) ?? new DtoAppSettings();
                return dtoAppSettings.ToSettings();
            }
            catch (Exception)
            {
                // Exception logging can be added here
                return new AppSettings();
            }
        }

        public static async Task SaveAsync(AppSettings settings, CancellationToken cancellationToken = default)
        {
            try
            {
                var newSettings = settings.ToDto();
                string json = JsonSerializer.Serialize(newSettings, WriteTypeInfo);
                await File.WriteAllTextAsync(SettingsFile, json, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception)
            {
                // Exception logging can be added here
            }
        }

        public static void Save(AppSettings settings)
        {
            try
            {
                var newSettings = settings.ToDto();
                string json = JsonSerializer.Serialize(newSettings, WriteTypeInfo);
                File.WriteAllText(SettingsFile, json);
            }
            catch (Exception)
            {
                // Exception logging can be added here
            }
        }

        public static bool SettingsFileExists() => File.Exists(SettingsFile);
    }
}