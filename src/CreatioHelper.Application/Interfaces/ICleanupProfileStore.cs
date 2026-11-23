using System.Collections.Generic;
using CreatioHelper.Domain.Entities;
using CreatioHelper.Domain.Entities.Cleanup;

namespace CreatioHelper.Application.Interfaces;

public interface ICleanupProfileStore
{
    IReadOnlyList<CleanupDecisionProfile> All();

    CleanupDecisionProfile? Resolve(CreatioProductInfo product);
}
