using System;
using System.Threading;
using System.Threading.Tasks;
using CreatioHelper.Application.Interfaces;
using CreatioHelper.Shared.Interfaces;

namespace CreatioHelper.Services;

public sealed class SiteProductCache(ICreatioProductReader reader, IOutputWriter output, TimeProvider? clock = null)
{
    private (string SitePath, string Product) _cached = ("", "");
    private (string? SitePath, DateTimeOffset RetryOn) _failed;
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;

    public void Invalidate()
    {
        _cached = ("", "");
        _failed = default;
    }

    public async Task<string> ReadAsync(string? sitePath, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(sitePath))
        {
            Invalidate();
            return "";
        }

        if (string.Equals(_cached.SitePath, sitePath, StringComparison.OrdinalIgnoreCase))
        {
            return _cached.Product;
        }
        if (string.Equals(_failed.SitePath, sitePath, StringComparison.OrdinalIgnoreCase) && _clock.GetUtcNow() < _failed.RetryOn)
        {
            return "";
        }

        try
        {
            var info = await reader.ReadForSiteAsync(sitePath, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            _cached = (sitePath, info.Product);
            _failed = default;
            return info.Product;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            cancellationToken.ThrowIfCancellationRequested();
            _failed = (sitePath, _clock.GetUtcNow().AddSeconds(30));
            output.WriteLine($"Could not read the installed product: {ex.Message}");
            return "";
        }
    }
}
