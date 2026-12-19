using CreatioHelper.Application.Interfaces;
using CreatioHelper.Domain.Entities;
using CreatioHelper.Services;
using CreatioHelper.Shared.Interfaces;
using Moq;
using Xunit;

namespace CreatioHelper.UnitTests;

public class SiteProductCacheTests
{
    private static CreatioProductInfo Product(string name) => new(name, "8.1", "en-US");

    [Fact]
    public async Task IgnoresCancelledRead()
    {
        var pending = new TaskCompletionSource<CreatioProductInfo>(TaskCreationOptions.RunContinuationsAsynchronously);
        var reader = new Mock<ICreatioProductReader>();
        reader.SetupSequence(r => r.ReadForSiteAsync("site", It.IsAny<CancellationToken>()))
            .Returns(pending.Task).ReturnsAsync(Product("Sales"));
        var output = new Mock<IOutputWriter>();
        var cache = new SiteProductCache(reader.Object, output.Object);
        using var cancellation = new CancellationTokenSource();

        var first = cache.ReadAsync("site", cancellation.Token);
        cancellation.Cancel();
        pending.SetException(new InvalidOperationException("The batch is aborted by the client."));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
        output.Verify(o => o.WriteLine(It.IsAny<string>()), Times.Never);
        Assert.Equal("Sales", await cache.ReadAsync("site", CancellationToken.None));
    }

    [Fact]
    public async Task KeepsLatestProduct()
    {
        var pending = new TaskCompletionSource<CreatioProductInfo>(TaskCreationOptions.RunContinuationsAsynchronously);
        var reader = new Mock<ICreatioProductReader>();
        reader.SetupSequence(r => r.ReadForSiteAsync("site", It.IsAny<CancellationToken>()))
            .Returns(pending.Task).ReturnsAsync(Product("New product"));
        var cache = new SiteProductCache(reader.Object, Mock.Of<IOutputWriter>());
        using var cancellation = new CancellationTokenSource();

        var old = cache.ReadAsync("site", cancellation.Token);
        cancellation.Cancel();
        cache.Invalidate();
        Assert.Equal("New product", await cache.ReadAsync("site", CancellationToken.None));
        pending.SetResult(Product("Old product"));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => old);
        Assert.Equal("New product", await cache.ReadAsync("site", CancellationToken.None));
    }

    [Fact]
    public async Task RetriesFailedRead()
    {
        var reader = new Mock<ICreatioProductReader>();
        reader.SetupSequence(r => r.ReadForSiteAsync("site", It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("Database unavailable"))
            .ReturnsAsync(Product("Recovered"));
        var output = new Mock<IOutputWriter>();
        var clock = new Clock();
        var cache = new SiteProductCache(reader.Object, output.Object, clock);

        Assert.Equal("", await cache.ReadAsync("site", CancellationToken.None));
        Assert.Equal("", await cache.ReadAsync("site", CancellationToken.None));
        reader.Verify(r => r.ReadForSiteAsync("site", It.IsAny<CancellationToken>()), Times.Once);
        clock.Now = clock.Now.AddSeconds(31);
        Assert.Equal("Recovered", await cache.ReadAsync("site", CancellationToken.None));
        output.Verify(o => o.WriteLine(It.Is<string>(s => s.Contains("Database unavailable"))), Times.Once);
    }

    [Fact]
    public async Task InvalidationRetriesFailure()
    {
        var reader = new Mock<ICreatioProductReader>();
        reader.SetupSequence(r => r.ReadForSiteAsync("site", It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("Database unavailable"))
            .ReturnsAsync(Product("Recovered"));
        var cache = new SiteProductCache(reader.Object, Mock.Of<IOutputWriter>(), new Clock());
        Assert.Equal("", await cache.ReadAsync("site", CancellationToken.None));
        cache.Invalidate();
        Assert.Equal("Recovered", await cache.ReadAsync("site", CancellationToken.None));
    }

    [Fact]
    public async Task ReloadsInvalidatedProduct()
    {
        var reader = new Mock<ICreatioProductReader>();
        reader.SetupSequence(r => r.ReadForSiteAsync("site", It.IsAny<CancellationToken>()))
            .ReturnsAsync(Product("Before")).ReturnsAsync(Product("After"));
        var cache = new SiteProductCache(reader.Object, Mock.Of<IOutputWriter>());

        Assert.Equal("Before", await cache.ReadAsync("site", CancellationToken.None));
        Assert.Equal("Before", await cache.ReadAsync("site", CancellationToken.None));
        cache.Invalidate();
        Assert.Equal("After", await cache.ReadAsync("site", CancellationToken.None));
    }

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = DateTimeOffset.UnixEpoch;
        public override DateTimeOffset GetUtcNow() => Now;
    }
}
