using System;
using System.Threading.Tasks;

namespace CreatioHelper.Application.Interfaces;

public interface IWindowsFeaturesService
{
    Task EnableCreatioFeaturesAsync(IProgress<double>? progress = null);
}
