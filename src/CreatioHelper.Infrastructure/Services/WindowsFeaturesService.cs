using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Management;
using System.Runtime.Versioning;
using System.Security.Principal;
using System.Threading.Tasks;
using CreatioHelper.Application.Interfaces;
using CreatioHelper.Shared.Interfaces;

namespace CreatioHelper.Infrastructure.Services;

[SupportedOSPlatform("windows")]
public class WindowsFeaturesService : IWindowsFeaturesService
{
    private readonly IOutputWriter _output;

    public WindowsFeaturesService(IOutputWriter output)
    {
        _output = output;
    }

    public async Task EnableCreatioFeaturesAsync(IProgress<double>? progress = null)
    {
        var principal = new WindowsPrincipal(WindowsIdentity.GetCurrent());
        if (!principal.IsInRole(WindowsBuiltInRole.Administrator))
        {
            _output.WriteLine("[ERROR] Administrator rights required. Please restart CreatioHelper as administrator.");
            return;
        }

        _output.WriteLine("[INFO] Enabling Windows features for Creatio (.NET Framework)...");

        var featuresToEnable = new List<string>(BaseWindowsFeatures);

        await Task.Run(() =>
        {
            try
            {
                using var searcher = new ManagementObjectSearcher("SELECT ProductType FROM Win32_OperatingSystem");
                var productType = (uint)searcher.Get().Cast<ManagementObject>().First()["ProductType"];
                featuresToEnable.Add(productType is 2 or 3 ? "MSMQ" : "MSMQ-Container");
            }
            catch
            {
                featuresToEnable.Add("MSMQ-Container");
            }
        });

        var toEnable = new List<string>();
        var alreadyEnabled = await ReadEnabledFeaturesAsync() ?? new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var feature in featuresToEnable)
        {
            if (alreadyEnabled.Contains(feature))
            {
                _output.WriteLine($"{feature} is already enabled.");
            }
            else
            {
                toEnable.Add(feature);
            }
        }

        if (toEnable.Count == 0)
        {
            _output.WriteLine("[OK] All features are already enabled.");
            return;
        }

        _output.WriteLine($"[INFO] Enabling {toEnable.Count} feature(s) via DISM: {string.Join(", ", toEnable)}");
        progress?.Report(0);

        var featureArgs = string.Join(" ", toEnable.Select(f => $"/FeatureName:{f}"));
        var psi = new ProcessStartInfo
        {
            FileName = "dism.exe",
            Arguments = $"/online /Enable-Feature {featureArgs} /All /NoRestart",
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };

        using var process = new Process { StartInfo = psi };
        process.OutputDataReceived += (_, e) =>
        {
            if (e.Data == null)
            {
                return;
            }

            if (TryReadPercent(e.Data, out var percent))
            {
                progress?.Report(percent);
                return;
            }

            if (e.Data.Trim().Length > 0)
            {
                _output.WriteLine(e.Data);
            }
        };
        process.ErrorDataReceived += (_, e) => { if (e.Data != null) { _output.WriteLine($"[ERROR] {e.Data}"); } };

        process.Start();
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        await process.WaitForExitAsync();

        if (process.ExitCode is 0 or 3010)
        {
            progress?.Report(100);
        }

        _output.WriteLine(process.ExitCode switch
        {
            0 => "[OK] Features enabled successfully.",
            3010 => "[OK] Features enabled. Restart required.",
            _ => $"[ERROR] DISM exited with code {process.ExitCode}.",
        });

        await ReportEnabledAsync(toEnable);
    }

    private async Task ReportEnabledAsync(IReadOnlyList<string> requested)
    {
        var enabled = await ReadEnabledFeaturesAsync();
        if (enabled is null || enabled.Count == 0)
        {
            _output.WriteLine("[WARN] Windows reported no enabled features, so this run cannot say which of the requested ones went through.");
            return;
        }

        foreach (var feature in requested)
        {
            _output.WriteLine(enabled.Contains(feature)
                ? $"[OK] {feature} is enabled."
                : $"[WARN] {feature} is still not enabled.");
        }
    }

    private async Task<HashSet<string>?> ReadEnabledFeaturesAsync()
    {
        HashSet<string>? enabled = null;
        await Task.Run(() =>
        {
            var found = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            try
            {
                using var searcher = new ManagementObjectSearcher(
                    "SELECT Name FROM Win32_OptionalFeature WHERE InstallState=1");
                foreach (ManagementObject obj in searcher.Get())
                {
                    found.Add((string)obj["Name"]);
                }

                enabled = found;
            }
            catch (Exception ex)
            {
                _output.WriteLine($"[WARN] Could not read feature states via WMI: {ex.Message}");
            }
        });

        return enabled;
    }

    private static bool TryReadPercent(string line, out double percent)
    {
        percent = 0;
        var trimmed = line.Trim();
        if (!trimmed.StartsWith('['))
        {
            return false;
        }

        var mark = trimmed.IndexOf('%');
        if (mark < 0)
        {
            return false;
        }

        var start = mark;
        while (start > 0 && (char.IsDigit(trimmed[start - 1]) || trimmed[start - 1] == '.' || trimmed[start - 1] == ','))
        {
            start--;
        }

        var number = trimmed[start..mark].Replace(',', '.');
        return double.TryParse(number, NumberStyles.Float, CultureInfo.InvariantCulture, out percent);
    }

    private static readonly string[] BaseWindowsFeatures =
    [
        "NetFx3",
        "WCF-Services45",
        "WCF-HTTP-Activation45",
        "WCF-TCP-Activation45",
        "WCF-Pipe-Activation45",
        "WCF-MSMQ-Activation45",
        "WCF-TCP-PortSharing45",
        "IIS-WebServerRole",
        "IIS-WebServer",
        "IIS-CommonHttpFeatures",
        "IIS-HttpErrors",
        "IIS-HttpRedirect",
        "IIS-ApplicationDevelopment",
        "IIS-Security",
        "IIS-RequestFiltering",
        "IIS-NetFxExtensibility",
        "IIS-NetFxExtensibility45",
        "IIS-HealthAndDiagnostics",
        "IIS-HttpLogging",
        "IIS-LoggingLibraries",
        "IIS-RequestMonitor",
        "IIS-HttpTracing",
        "IIS-IPSecurity",
        "IIS-Performance",
        "IIS-WebServerManagementTools",
        "WAS-WindowsActivationService",
        "WAS-ProcessModel",
        "WAS-NetFxEnvironment",
        "WAS-ConfigurationAPI",
        "WCF-HTTP-Activation",
        "WCF-NonHTTP-Activation",
        "IIS-StaticContent",
        "IIS-DefaultDocument",
        "IIS-WebSockets",
        "IIS-ApplicationInit",
        "IIS-ISAPIFilter",
        "IIS-ISAPIExtensions",
        "IIS-ASPNET",
        "IIS-ASPNET45",
        "IIS-CustomLogging",
        "IIS-BasicAuthentication",
        "IIS-HttpCompressionStatic",
        "IIS-ManagementConsole",
        "MSMQ-Server",
    ];
}
