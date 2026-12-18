using System.Net;
using System.Runtime.InteropServices;
using System.Text.Json;
using CreatioHelper.Application.Interfaces;
using CreatioHelper.Application.Services.Updates;
using CreatioHelper.Domain.Entities;
using CreatioHelper.Domain.Enums;
using CreatioHelper.Infrastructure.Services.Updates;
using CreatioHelper.Shared.Interfaces;
using Moq;
using Xunit;

namespace CreatioHelper.UnitTests;

public class UpdateFeedTests
{
    private static object Release(string tag, bool prerelease = false, bool draft = false)
    {
        var rid = RuntimeInformation.IsOSPlatform(OSPlatform.Windows) ? "win-x64" : "linux-x64";
        var prefix = DesktopUpdateAssets.RunningEditionIsAot
            ? "CreatioHelper-AOT-Edition-Desktop-" : DesktopUpdateAssets.LegacySingleFilePrefix;
        var name = $"{prefix}{rid}-{tag}.zip";
        return new
        {
            tag_name = tag, prerelease, draft,
            html_url = $"https://github.com/fejdraus/CreatioHelper/releases/tag/{tag}",
            assets = new[] { new { name, browser_download_url = $"https://github.com/fejdraus/CreatioHelper/releases/download/{tag}/{name}" } }
        };
    }

    [Theory]
    [InlineData(UpdateChannel.Stable, "9999.0.0")]
    [InlineData(UpdateChannel.Beta, "9999.1.0-beta.1")]
    public async Task DesktopUsesStaticFeedAndPreservesChannelAndAsset(UpdateChannel channel, string expected)
    {
        using var handler = new FeedHandler(JsonSerializer.Serialize(new[]
        {
            Release("cli-v9999.9.0"), Release("desktop-v9999.0.0"),
            Release("desktop-v9999.1.0-beta.1", prerelease: true),
            Release("desktop-v9999.2.0", draft: true)
        }));
        using var http = new HttpClient(handler);
        var factory = new Mock<IHttpClientFactory>();
        factory.Setup(f => f.CreateClient(It.IsAny<string>())).Returns(http);
        var settings = new Mock<IAppSettingsManager>();
        settings.Setup(s => s.Load()).Returns(new AppSettings { UpdateCheckEnabled = true, UpdateChannel = channel });
        using var service = new UpdateService(factory.Object, settings.Object, Mock.Of<IOutputWriter>());

        await service.CheckNowAsync();

        var available = Assert.IsType<UpdateState.Available>(service.State);
        Assert.Equal(expected, available.Version);
        Assert.StartsWith($"https://github.com/fejdraus/CreatioHelper/releases/download/desktop-v{expected}/", available.AssetUrl);
        Assert.Equal(channel == UpdateChannel.Beta, available.IsPrerelease);
        Assert.Equal(1, handler.RequestCount);
    }

    [Theory]
    [InlineData(UpdateChannel.Stable, "9999.0.0")]
    [InlineData(UpdateChannel.Beta, "9999.1.0-beta.1")]
    public async Task CliUsesStaticFeedAndFindsReleasesBeyondFirstTwenty(UpdateChannel channel, string expected)
    {
        var releases = Enumerable.Range(0, 25).Select(i => Release($"desktop-v9999.0.{i}"))
            .Concat(new[] { Release("cli-v9999.0.0"), Release("cli-v9999.1.0-beta.1", prerelease: true), Release("cli-v9999.2.0", draft: true) });
        using var handler = new FeedHandler(JsonSerializer.Serialize(releases));
        using var http = new HttpClient(handler);
        var factory = new Mock<IHttpClientFactory>();
        factory.Setup(f => f.CreateClient(It.IsAny<string>())).Returns(http);
        var service = new CliUpdateCheck(factory.Object);

        Assert.Equal(expected, await service.GetNewerVersionAsync(channel));
        Assert.Equal(1, handler.RequestCount);
    }

    [Theory]
    [InlineData("[]", HttpStatusCode.OK)]
    [InlineData("not json", HttpStatusCode.OK)]
    [InlineData("{}", HttpStatusCode.OK)]
    [InlineData("not found", HttpStatusCode.NotFound)]
    public async Task CliHandlesMissingOrInvalidFeedWithoutApiFallback(string content, HttpStatusCode status)
    {
        using var handler = new FeedHandler(content, status);
        using var http = new HttpClient(handler);
        var factory = new Mock<IHttpClientFactory>();
        factory.Setup(f => f.CreateClient(It.IsAny<string>())).Returns(http);

        Assert.Null(await new CliUpdateCheck(factory.Object).GetNewerVersionAsync(UpdateChannel.Stable));
        Assert.Equal(1, handler.RequestCount);
    }

    private sealed class FeedHandler(string content, HttpStatusCode status = HttpStatusCode.OK) : HttpMessageHandler
    {
        public int RequestCount { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            RequestCount++;
            // Any API call fails this assertion, including a fallback when the feed is unavailable.
            Assert.Equal("https://raw.githubusercontent.com/fejdraus/CreatioHelper/update-feed/releases.json", request.RequestUri!.AbsoluteUri);
            return Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(content) });
        }
    }
}
