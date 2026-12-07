using System.Diagnostics;
using System.Text;
using CreatioHelper.Shared.Interfaces;

namespace CreatioHelper.Shared.Utils
{
    public static class ProcessHelper
    {
        private static readonly Job Job = new();

        public static int Run(string exePath, string arguments, IOutputWriter output)
        {
            var workingDirectory = Path.GetDirectoryName(exePath);
            return Run(exePath, arguments, output, workingDirectory);
        }

        public static int Run(string exePath, string arguments, IOutputWriter output, string? workingDirectory)
        {
            if (string.IsNullOrWhiteSpace(exePath))
            {
                throw new ArgumentNullException(nameof(exePath));
            }

            ArgumentNullException.ThrowIfNull(arguments);
            ArgumentNullException.ThrowIfNull(output);
            var process = StartAndReturn(exePath, arguments, output, workingDirectory);
            Job.AddProcess(process.Handle);
            process.WaitForExit();
            return process.ExitCode;
        }

        public static int RunQuiet(string exePath, string arguments, out IReadOnlyList<string> lines)
        {
            if (string.IsNullOrWhiteSpace(exePath))
            {
                throw new ArgumentNullException(nameof(exePath));
            }

            ArgumentNullException.ThrowIfNull(arguments);

            var captured = new List<string>();

            using var process = new Process();
            process.StartInfo = BuildStartInfo(exePath, arguments, Path.GetDirectoryName(exePath));
            process.OutputDataReceived += (sender, e) =>
            {
                if (!string.IsNullOrEmpty(e.Data))
                {
                    lock (captured)
                    {
                        captured.Add(e.Data);
                    }
                }
            };
            process.ErrorDataReceived += (sender, e) =>
            {
                if (!string.IsNullOrEmpty(e.Data))
                {
                    lock (captured)
                    {
                        captured.Add("[ERROR] " + e.Data);
                    }
                }
            };

            process.Start();
            Job.AddProcess(process.Handle);
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();
            process.WaitForExit();

            lock (captured)
            {
                lines = captured.ToList();
            }

            return process.ExitCode;
        }

        private static ProcessStartInfo BuildStartInfo(string exePath, string arguments, string? workingDirectory)
        {
            var encoding = OperatingSystem.IsWindows()
                ? Encoding.GetEncoding("cp866")
                : Encoding.UTF8;

            return new ProcessStartInfo
            {
                FileName = exePath,
                Arguments = arguments,
                WorkingDirectory = workingDirectory ?? Environment.CurrentDirectory,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
                StandardOutputEncoding = encoding,
                StandardErrorEncoding  = encoding
            };
        }

        private static Process StartAndReturn(string exePath, string arguments, IOutputWriter output, string? workingDirectory = null)
        {
            var process = new Process();
            process.StartInfo = BuildStartInfo(exePath, arguments, workingDirectory);
            process.OutputDataReceived += (sender, e) =>
            {
                if (!string.IsNullOrEmpty(e.Data))
                {
                    Task.Run(() => output.WriteLine(e.Data));
                }
            };
            process.ErrorDataReceived += (sender, e) =>
            {
                if (!string.IsNullOrEmpty(e.Data))
                {
                    Task.Run(() => output.WriteLine($"[ERROR] {e.Data}"));
                }
            };
            process.Start();
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();

            return process;
        }
    }
}
