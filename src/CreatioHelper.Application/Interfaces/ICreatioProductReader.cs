using System.Threading;
using System.Threading.Tasks;
using CreatioHelper.Domain.Entities;

namespace CreatioHelper.Application.Interfaces;

public interface ICreatioProductReader
{
    Task<CreatioProductInfo> ReadForSiteAsync(string sitePath, CancellationToken cancellationToken = default);
}
