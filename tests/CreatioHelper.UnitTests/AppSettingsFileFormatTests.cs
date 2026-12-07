using System.Text.Encodings.Web;
using System.Text.Json;
using CreatioHelper.Domain.Entities;
using CreatioHelper.Domain.Enums;
using CreatioHelper.Infrastructure.Services;
using Xunit;

namespace CreatioHelper.Tests;

[Collection("CurrentDirectory")]
public class AppSettingsFileFormatTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "ch-settings-" + Guid.NewGuid().ToString("N"));
    private readonly string _previous = Directory.GetCurrentDirectory();

    public AppSettingsFileFormatTests()
    {
        Directory.CreateDirectory(_root);
        Directory.SetCurrentDirectory(_root);
    }

    public void Dispose()
    {
        Directory.SetCurrentDirectory(_previous);
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, true);
        }
    }

    private static readonly JsonSerializerOptions Reflection = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private static AppSettings Sample() => new()
    {
        SitePath = @"R:\Веб\Астана & Моторс",
        SelectedIisSiteName = "Сайт+1",
        PackagesPath = @"C:\Установка",
        IsIisMode = true,
        RollingRestartBatchSize = 2,
        UpdateChannel = UpdateChannel.Beta
    };

    [Fact]
    public void WrittenFileMatchesTheFormatWrittenBefore()
    {
        var settings = Sample();

        AppSettingsService.Save(settings);
        var written = File.ReadAllText(Path.Combine(_root, "settings.json"));

        var expected = JsonSerializer.Serialize(settings.ToDto(), Reflection);
        Assert.Equal(expected, written);
    }

    [Fact]
    public void NonAsciiTextStaysReadable()
    {
        AppSettingsService.Save(Sample());

        var written = File.ReadAllText(Path.Combine(_root, "settings.json"));

        Assert.Contains("Астана & Моторс", written);
        Assert.DoesNotContain("\\u0410", written);
        Assert.DoesNotContain("\\u0026", written);
    }

    [Fact]
    public void SavedSettingsAreReadBack()
    {
        AppSettingsService.Save(Sample());

        var loaded = AppSettingsService.Load();

        Assert.Equal(@"R:\Веб\Астана & Моторс", loaded.SitePath);
        Assert.Equal("Сайт+1", loaded.SelectedIisSiteName);
        Assert.Equal(2, loaded.RollingRestartBatchSize);
        Assert.Equal(UpdateChannel.Beta, loaded.UpdateChannel);
    }

    [Fact]
    public void ChannelIsStoredAsText()
    {
        AppSettingsService.Save(Sample());

        var written = File.ReadAllText(Path.Combine(_root, "settings.json"));

        Assert.Contains("\"UpdateChannel\": \"Beta\"", written);
    }
}
