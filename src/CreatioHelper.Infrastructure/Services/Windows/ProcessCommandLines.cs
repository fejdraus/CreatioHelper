using CreatioHelper.Shared.Utils;

namespace CreatioHelper.Infrastructure.Services.Windows;

public static class ProcessCommandLines
{
    public static IReadOnlyDictionary<int, string> ReadFor(string processName)
    {
        return ReadFor(processName, out _);
    }

    public static IReadOnlyDictionary<int, string> ReadFor(string processName, out IReadOnlyList<int> unreadable)
    {
        if (!OperatingSystem.IsWindows())
        {
            return ReadFromProcFileSystem(processName, out unreadable);
        }

        unreadable = Array.Empty<int>();
        var query = "Get-CimInstance Win32_Process -Filter \\\"Name='" + processName + ".exe'\\\" "
            + "| ForEach-Object { \\\"$($_.ProcessId)`t$($_.CommandLine)\\\" }";

        var result = PowerShellRunner.RunAsync(PowerShellRunner.Utf8OutputPrologue + query, useUtf8: true)
            .GetAwaiter()
            .GetResult();

        return Parse(result?.Output);
    }

    public static IReadOnlyDictionary<int, string> Parse(string? output)
    {
        var lines = new Dictionary<int, string>();
        if (string.IsNullOrWhiteSpace(output))
        {
            return lines;
        }

        foreach (var line in output.Split('\n'))
        {
            var separator = line.IndexOf('\t');
            if (separator <= 0)
            {
                continue;
            }

            if (int.TryParse(line[..separator].Trim(), out var id))
            {
                lines[id] = line[(separator + 1)..].Trim();
            }
        }

        return lines;
    }

    private static Dictionary<int, string> ReadFromProcFileSystem(string processName, out IReadOnlyList<int> unreadable)
    {
        var lines = new Dictionary<int, string>();
        var missed = new List<int>();
        foreach (var process in System.Diagnostics.Process.GetProcessesByName(processName))
        {
            try
            {
                var path = $"/proc/{process.Id}/cmdline";
                if (File.Exists(path))
                {
                    lines[process.Id] = File.ReadAllText(path).Replace('\0', ' ');
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                missed.Add(process.Id);
            }
        }

        unreadable = missed;
        return lines;
    }
}