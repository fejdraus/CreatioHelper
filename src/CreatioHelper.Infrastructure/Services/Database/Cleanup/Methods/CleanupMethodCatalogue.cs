using System.Collections.Generic;
using System.Linq;
using CreatioHelper.Application.Interfaces.Cleanup;
using CreatioHelper.Domain.Entities.Cleanup;

namespace CreatioHelper.Infrastructure.Services.Database.Cleanup.Methods;

public sealed class CleanupMethodCatalogue
{
    public static CleanupMethodCatalogue Default { get; } = new(new ICleanupDeleteMethod[]
    {
        new TruncateWholeTableMethod(),
        new ReloadSurvivorsMethod(),
        new BatchedDeleteWithoutIndexesMethod(),
        new BatchedDeleteMethod()
    });

    private readonly IReadOnlyList<ICleanupDeleteMethod> _methods;

    public CleanupMethodCatalogue(IReadOnlyList<ICleanupDeleteMethod> methods)
    {
        _methods = methods.OrderBy(method => method.Rank).ToList();
    }

    public IReadOnlyList<ICleanupDeleteMethod> Methods => _methods;

    public CleanupMethodChoice Choose(CleanupMethodContext context)
    {
        var verdicts = _methods.Select(method => method.Decide(context)).ToList();
        var chosen = verdicts
            .Where(verdict => verdict.CanRun)
            .OrderBy(verdict => verdict.EstimatedMilliseconds)
            .ThenBy(verdict => verdict.Rank)
            .First();
        var rejected = verdicts
            .Where(verdict => !ReferenceEquals(verdict, chosen))
            .ToList();
        return new CleanupMethodChoice(chosen, rejected);
    }
}
