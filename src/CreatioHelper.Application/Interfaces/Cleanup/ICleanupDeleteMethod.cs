using CreatioHelper.Domain.Entities.Cleanup;
using CreatioHelper.Domain.Enums;

namespace CreatioHelper.Application.Interfaces.Cleanup;

public interface ICleanupDeleteMethod
{
    string Name { get; }

    CleanupStrategy Strategy { get; }

    int Rank { get; }

    IReadOnlyList<string> Requirements { get; }

    long EstimateMilliseconds(CleanupMethodContext context);

    CleanupMethodVerdict Decide(CleanupMethodContext context);
}
