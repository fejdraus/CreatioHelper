using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Runtime.Versioning;
using System.Security.Principal;
using System.Threading.Tasks;
using CreatioHelper.Application.Interfaces;
using CreatioHelper.Shared.Interfaces;

using CreatioHelper.Shared.Utils;
using CreatioHelper.Infrastructure.Services.Windows;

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

        featuresToEnable.Add(IsServerInstallation() ? "MSMQ" : "MSMQ-Container");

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

    private static bool IsServerInstallation()
    {
        if (!OperatingSystem.IsWindows())
        {
            return false;
        }

        try
        {
            using var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(
                @"SOFTWARE\Microsoft\Windows NT\CurrentVersion");
            var installation = key?.GetValue("InstallationType") as string;
            return !string.IsNullOrEmpty(installation)
                && !string.Equals(installation, "Client", StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private async Task<HashSet<string>?> ReadEnabledFeaturesAsync()
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = "dism.exe",
            Arguments = "/English /online /Get-Features /Format:Table",
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };

        try
        {
            var result = await ShellRunner.RunAsync(startInfo).ConfigureAwait(false);
            if (result is null || result.ExitCode != 0)
            {
                _output.WriteLine($"[WARN] Could not read feature states: DISM ended with code {result?.ExitCode}.");
                return null;
            }

            var enabled = DismFeatureTable.ReadEnabled(result.Output);
            if (enabled.Count == 0)
            {
                _output.WriteLine("[WARN] Could not read feature states: DISM listed no enabled feature.");
                return null;
            }

            return enabled;
        }
        catch (Exception ex)
        {
            _output.WriteLine($"[WARN] Could not read feature states: {ex.Message}");
            return null;
        }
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
