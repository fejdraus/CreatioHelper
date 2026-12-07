using CreatioHelper.Domain.Entities;

namespace CreatioHelper.Application.Interfaces;

public interface ICreatioProductRepository
{
    string DbType { get; }

    Task<CreatioProductInfo> ReadAsync(string connectionString, CancellationToken cancellationToken = default);
}
