using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Xml;
using CreatioHelper.Application.Interfaces;
using CreatioHelper.Shared.Interfaces;
using CreatioHelper.Shared.Utils;

namespace CreatioHelper.Infrastructure.Services.Workspace;

public class WorkspacePreparer : IWorkspacePreparer
{
    private readonly IOutputWriter _output;

    public WorkspacePreparer(IOutputWriter output)
    {
        _output = output ?? throw new ArgumentNullException(nameof(output));
    }

    public async Task PrepareAsync(string sitePath, CancellationToken cancellationToken = default)
    {
        var (_, quartzIsActiveOriginal) = await PrepareInternalAsync(sitePath, cancellationToken).ConfigureAwait(false);
    }

    public void Prepare(string sitePath, out bool quartzIsActiveOriginal)
    {
        (_, quartzIsActiveOriginal) = PrepareInternalAsync(sitePath).GetAwaiter().GetResult();
    }

    private async Task<(bool success, bool quartzIsActiveOriginal)> PrepareInternalAsync(string sitePath, CancellationToken cancellationToken = default)
    {
        bool quartzIsActiveOriginal = true;
        if (string.IsNullOrWhiteSpace(sitePath) || !Directory.Exists(sitePath))
        {
            _output.WriteLine("❌ SitePath is not provided or does not exist.");
            return (false, quartzIsActiveOriginal);
        }

        sitePath = sitePath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

        bool isFramework = IsDotNetFramework(sitePath);
        string appDllPath = isFramework
            ? Path.Combine(sitePath, "bin", "Terrasoft.Common.dll")
            : Path.Combine(sitePath, "Terrasoft.Common.dll");
        string consoleDllPath = isFramework
            ? Path.Combine(sitePath, "Terrasoft.WebApp", "DesktopBin", "WorkspaceConsole", "Terrasoft.Tools.Common.dll")
            : Path.Combine(sitePath, "WorkspaceConsole", "Terrasoft.Tools.Common.dll");

        string? appDllVersion = GetDllVersion(appDllPath);
        string? consoleDllVersion = GetDllVersion(consoleDllPath);

        if (appDllVersion == null || consoleDllVersion == null)
            return (false, quartzIsActiveOriginal);

        if (appDllVersion != consoleDllVersion)
        {
            _output.WriteLine("Version mismatch detected:");
            _output.WriteLine($"- Application: {appDllVersion}");
            _output.WriteLine($"- WorkspaceConsole: {consoleDllVersion}");
            return (false, quartzIsActiveOriginal);
        }

        if (!CheckRequiredConfigFiles(sitePath, isFramework))
            return (false, quartzIsActiveOriginal);

        var connectionStringsConfig = Path.Combine(sitePath, "ConnectionStrings.config");
        var connectionString = GetDatabaseConnectionString(connectionStringsConfig);
        if (connectionString == null)
            return (false, quartzIsActiveOriginal);

        var webConfigPath = isFramework
            ? Path.Combine(sitePath, "Web.config")
            : Path.Combine(sitePath, "Terrasoft.WebHost.dll.config");
        var (useStaticFileContent, fileDesignModeEnabled, quartzIsActive) = ReadWebConfigSettings(webConfigPath);
        UpdateOutConfig(webConfigPath, true);
        quartzIsActiveOriginal = quartzIsActive;
        if (useStaticFileContent == null || fileDesignModeEnabled == null)
            return (false, quartzIsActiveOriginal);

        var consoleConfigPath = isFramework
            ? Path.Combine(sitePath, "Terrasoft.WebApp", "DesktopBin", "WorkspaceConsole", "Terrasoft.Tools.WorkspaceConsole.exe.config")
            : Path.Combine(sitePath, "WorkspaceConsole", "Terrasoft.Tools.WorkspaceConsole.dll.config");
        UpdateWorkspaceConsoleConfig(consoleConfigPath, connectionString, useStaticFileContent, fileDesignModeEnabled);

        UnblockWorkspaceConsole(consoleConfigPath);

        GrantAccessViaIcacls(connectionStringsConfig, "R");
        GrantAccessViaIcacls(webConfigPath, "R");
        GrantAccessViaIcacls(consoleConfigPath, "F");

        if (isFramework)
        {
            await ExecuteModifiedBatchIfNeededAsync(sitePath, "PrepareWorkspaceConsole.x64.bat", Path.Combine("Bin", "Roslyn", "VBCSCompiler.exe"), cancellationToken).ConfigureAwait(false);
        }

        return (true, quartzIsActiveOriginal);
    }

    private void UnblockWorkspaceConsole(string consoleConfigPath)
    {
        var consoleDirectory = Path.GetDirectoryName(consoleConfigPath);
        if (string.IsNullOrEmpty(consoleDirectory))
        {
            return;
        }

        var removed = FileSystem.ZoneIdentifierRemover.RemoveFrom(consoleDirectory);
        if (removed > 0)
        {
            _output.WriteLine($"Cleared the internet zone marker from {removed} WorkspaceConsole files; .NET refuses to load an assembly that carries it.");
        }
    }

    private string GetWorkspaceConsoleExePath(string sitePath)
    {
        if (string.IsNullOrEmpty(sitePath)) throw new ArgumentNullException(nameof(sitePath));
        return IsDotNetFramework(sitePath)
            ? Path.Combine(sitePath, "Terrasoft.WebApp", "DesktopBin", "WorkspaceConsole", "Terrasoft.Tools.WorkspaceConsole.exe")
            : Path.Combine(sitePath, "WorkspaceConsole", "Terrasoft.Tools.WorkspaceConsole.dll");
    }

    private string? GetDllVersion(string dllPath)
    {
        if (string.IsNullOrEmpty(dllPath)) throw new ArgumentNullException(nameof(dllPath));

        if (!File.Exists(dllPath))
        {
            _output.WriteLine($"DLL not found: {dllPath}");
            return null;
        }
        return FileVersionInfo.GetVersionInfo(dllPath).FileVersion;
    }

    private bool CheckRequiredConfigFiles(string sitePath, bool isFramework)
    {
        if (string.IsNullOrEmpty(sitePath)) throw new ArgumentNullException(nameof(sitePath));

        string[] configFiles = isFramework
            ? new[]
            {
                Path.Combine(sitePath, "ConnectionStrings.config"),
                Path.Combine(sitePath, "Web.config"),
                Path.Combine(sitePath, "Terrasoft.WebApp", "Web.config"),
                Path.Combine(sitePath, "Terrasoft.WebApp", "DesktopBin", "WorkspaceConsole", "Terrasoft.Tools.WorkspaceConsole.exe.config")
            }
            : new[]
            {
                Path.Combine(sitePath, "ConnectionStrings.config"),
                Path.Combine(sitePath, "Terrasoft.WebHost.dll.config"),
                Path.Combine(sitePath, "WorkspaceConsole", "Terrasoft.Tools.WorkspaceConsole.dll.config")
            };

        foreach (string file in configFiles)
        {
            if (!File.Exists(file))
            {
                _output.WriteLine($"Missing required config file: {file}");
                return false;
            }
        }
        return true;
    }

    private string? GetDatabaseConnectionString(string configPath)
    {
        if (string.IsNullOrEmpty(configPath)) throw new ArgumentNullException(nameof(configPath));

        var xmlDoc = new XmlDocument();
        xmlDoc.Load(configPath);
        return xmlDoc.SelectSingleNode("/connectionStrings/add[@name='db']") is XmlElement element
            ? element.GetAttribute("connectionString")
            : null;
    }

    private (string? UseStaticFileContent, string? FileDesignModeEnabled, bool quartzIsActive) ReadWebConfigSettings(string webConfigPath)
    {
        if (string.IsNullOrEmpty(webConfigPath)) throw new ArgumentNullException(nameof(webConfigPath));

        var xmlDoc = LoadShared(webConfigPath);

        var useStaticFileContent = xmlDoc.SelectSingleNode("/configuration/appSettings/add[@key='UseStaticFileContent']") is XmlElement useStaticFileContentValue
            ? useStaticFileContentValue.GetAttribute("value")
            : null;

        var fileDesignModeEnabled = xmlDoc.SelectSingleNode("/configuration/terrasoft/fileDesignMode") is XmlElement fileDesignModeNode
            ? fileDesignModeNode.GetAttribute("enabled")
            : null;

        var quartzIsActive = xmlDoc.SelectSingleNode("//quartzConfig[@defaultScheduler='BPMonlineQuartzScheduler']/quartz") is XmlElement quartzNode
            ? quartzNode.GetAttribute("isActive")
            : null;

        return (useStaticFileContent, fileDesignModeEnabled, quartzIsActive != null && bool.Parse(quartzIsActive));
    }

    private void UpdateWorkspaceConsoleConfig(string configPath, string connectionString, string useStaticFileContent, string fileDesignModeEnabled)
    {
        if (string.IsNullOrEmpty(configPath)) throw new ArgumentNullException(nameof(configPath));
        ArgumentNullException.ThrowIfNull(connectionString);
        ArgumentNullException.ThrowIfNull(useStaticFileContent);
        ArgumentNullException.ThrowIfNull(fileDesignModeEnabled);

        var xmlDoc = new XmlDocument();
        xmlDoc.Load(configPath);

        if (xmlDoc.SelectSingleNode("/configuration/connectionStrings/add[@name='db']") is XmlElement dbNode)
            dbNode.SetAttribute("connectionString", connectionString);

        if (xmlDoc.SelectSingleNode("/configuration/appSettings/add[@key='UseStaticFileContent']") is XmlElement staticContentNode)
            staticContentNode.SetAttribute("value", useStaticFileContent);

        if (xmlDoc.SelectSingleNode("/configuration/terrasoft/fileDesignMode") is XmlElement designModeNode)
            designModeNode.SetAttribute("enabled", fileDesignModeEnabled);

        if (xmlDoc.SelectSingleNode("//quartzConfig[@defaultScheduler='BPMonlineQuartzScheduler']/quartz") is XmlElement quartzNode)
            quartzNode.SetAttribute("isActive", "true");

        xmlDoc.Save(configPath);
    }

    public void UpdateOutConfig(string configPath, bool quartzIsActive)
    {
        if (string.IsNullOrEmpty(configPath)) throw new ArgumentNullException(nameof(configPath));

        var xmlDoc = LoadShared(configPath);

        if (xmlDoc.SelectSingleNode("//quartzConfig[@defaultScheduler='BPMonlineQuartzScheduler']/quartz") is not XmlElement quartzNode)
        {
            return;
        }

        var wanted = quartzIsActive.ToString().ToLowerInvariant();
        if (string.Equals(quartzNode.GetAttribute("isActive"), wanted, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        quartzNode.SetAttribute("isActive", wanted);
        SaveWhileOthersReadIt(xmlDoc, configPath);
        _output.WriteLine($"Set the Quartz scheduler to isActive={wanted} in {Path.GetFileName(configPath)}.");
    }

    private static readonly int[] WriteRetryDelaysMs = { 100, 200, 400, 800 };

    private void SaveWhileOthersReadIt(XmlDocument xmlDoc, string configPath)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                using var stream = OpenShared(configPath, FileAccess.ReadWrite);
                stream.SetLength(0);
                xmlDoc.Save(stream);
                if (attempt > 0)
                {
                    _output.WriteLine($"[INFO] {Path.GetFileName(configPath)} was held by another process; the write went through on attempt {attempt + 1}.");
                }
                return;
            }
            catch (IOException ex)
            {
                if (attempt >= WriteRetryDelaysMs.Length)
                {
                    throw new IOException(
                        $"Could not write {configPath} after {attempt + 1} attempts - another process keeps it open and refuses to share writing. " +
                        "The IIS worker process reads this file while the site runs, so retrying usually gets through; it did not this time.",
                        ex);
                }

                Thread.Sleep(WriteRetryDelaysMs[attempt]);
            }
        }
    }

    private static FileStream OpenShared(string path, FileAccess access)
    {
        return new FileStream(path, FileMode.Open, access, FileShare.ReadWrite | FileShare.Delete);
    }

    private static XmlDocument LoadShared(string path)
    {
        using var stream = OpenShared(path, FileAccess.Read);
        var xmlDoc = new XmlDocument();
        xmlDoc.Load(stream);
        return xmlDoc;
    }

    private async Task ExecuteModifiedBatchIfNeededAsync(string sitePath, string batchFileName, string targetFileRelativePath, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrEmpty(sitePath)) throw new ArgumentNullException(nameof(sitePath));
        if (string.IsNullOrEmpty(batchFileName)) throw new ArgumentNullException(nameof(batchFileName));
        if (string.IsNullOrEmpty(targetFileRelativePath)) throw new ArgumentNullException(nameof(targetFileRelativePath));

        var consoleDir = Path.GetDirectoryName(GetWorkspaceConsoleExePath(sitePath));
        if (consoleDir == null)
            return;

        var targetFilePath = Path.Combine(consoleDir, targetFileRelativePath);
        var batchFilePath = Path.Combine(consoleDir, batchFileName);

        if (File.Exists(targetFilePath))
        {
            return;
        }

        if (!File.Exists(batchFilePath))
        {
            return;
        }

        var siteBinDirectory = Path.GetFullPath(Path.Combine(consoleDir, "..", "..", "bin"));
        var targetWasReachable = Directory.Exists(Path.Combine(siteBinDirectory, "Roslyn"))
                                 || Directory.Exists(Path.Combine(consoleDir, "Roslyn"));

        string originalBatchContent = await File.ReadAllTextAsync(batchFilePath, cancellationToken).ConfigureAwait(false);
        string modifiedBatchContent = originalBatchContent.Replace("pause", "REM pause");
        await File.WriteAllTextAsync(batchFilePath, modifiedBatchContent, cancellationToken).ConfigureAwait(false);

        var batchOutput = new List<string>();

        try
        {
            using var process = Process.Start(new ProcessStartInfo
            {
                FileName = "cmd.exe",
                Arguments = $"/c \"{batchFileName}\"",
                WorkingDirectory = consoleDir,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            });

            if (process == null) return;
            process.OutputDataReceived += (_, e) =>
            {
                if (e.Data != null)
                {
                    lock (batchOutput)
                    {
                        batchOutput.Add(e.Data);
                    }
                }
            };
            process.ErrorDataReceived += (_, e) =>
            {
                if (e.Data != null)
                {
                    lock (batchOutput)
                    {
                        batchOutput.Add($"[ERROR] {e.Data}");
                    }
                }
            };
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();
            await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            await File.WriteAllTextAsync(batchFilePath, originalBatchContent, cancellationToken).ConfigureAwait(false);
        }

        if (!targetWasReachable || File.Exists(targetFilePath))
        {
            return;
        }

        _output.WriteLine($"[ERROR] {batchFileName} did not produce {targetFileRelativePath}; its output follows.");
        lock (batchOutput)
        {
            foreach (var line in batchOutput)
            {
                _output.WriteLine(line);
            }
        }
    }

    private int GrantAccessViaIcacls(string filePath, string permission)
    {
        if (string.IsNullOrEmpty(filePath)) throw new ArgumentNullException(nameof(filePath));
        if (string.IsNullOrEmpty(permission)) throw new ArgumentNullException(nameof(permission));

        if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
        {
            _output.WriteLine($"Skipping access grant for non-Windows OS: {filePath}");
            return 0;
        }

        if (!File.Exists(filePath))
        {
            _output.WriteLine($"File not found: {filePath}");
            return 0;
        }

        string userName = Environment.UserName;
        var exitCode = ProcessHelper.RunQuiet("icacls", $"\"{filePath}\" /grant \"{userName}\":{permission}", out var lines);
        if (exitCode != 0)
        {
            _output.WriteLine($"[ERROR] Could not grant {permission} on {filePath} to {userName}; icacls ended with code {exitCode}.");
            foreach (var line in lines)
            {
                _output.WriteLine(line);
            }
        }

        return exitCode;
    }

    public int InstallFromRepository(string sitePath, string packagesPath)
    {
        if (string.IsNullOrEmpty(sitePath)) throw new ArgumentNullException(nameof(sitePath));
        if (string.IsNullOrEmpty(packagesPath)) throw new ArgumentNullException(nameof(packagesPath));

        packagesPath = packagesPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        string consoleExePath = GetWorkspaceConsoleExePath(sitePath);

        if (!File.Exists(consoleExePath))
        {
            _output.WriteLine($"Executable not found: {consoleExePath}");
            return 0;
        }

        var consoleDir = Path.GetDirectoryName(consoleExePath);
        if (consoleDir == null)
        {
            return 0;
        }
        var tempPackagesPath = Path.Combine(packagesPath, "TempPackages");
        if (Directory.Exists(tempPackagesPath))
        {
            try
            {
                Directory.Delete(tempPackagesPath, true);
            }
            catch (Exception ex)
            {
                _output.WriteLine($"[ERROR] Failed to delete temp directory '{tempPackagesPath}': {ex.Message}");
                return 0;
            }
        }
        var appDirectory = Path.GetDirectoryName(Environment.ProcessPath) ?? Environment.CurrentDirectory;
        var logPath = Path.Combine(appDirectory, "WSCLog");
        _output.WriteLine($"Path to log file: {logPath}");
        var webAppPath = GetWebAppPath(sitePath);
        var configPath = GetConfigurationPath(sitePath);
        var arguments = $"-operation=\"InstallFromRepository\" -workspaceName=\"Default\" -confRuntimeParentDirectory=\"{SafePath(webAppPath)}\" -sourcePath=\"{SafePath(packagesPath)}\" -destinationPath=\"{SafePath(tempPackagesPath)}\" -skipConstraints=\"false\" -skipValidateActions=\"true\" -regenerateSchemaSources=\"true\" -updateDBStructure=\"true\" -updateSystemDBStructure=\"true\" -installPackageSqlScript=\"true\" -installPackageData=\"true\" -continueIfError=\"true\" -webApplicationPath=\"{SafePath(sitePath)}\" -logPath=\"{SafePath(logPath)}\" -configurationPath=\"{SafePath(configPath)}\" -autoExit=\"true\"";
        return RunWorkspaceConsole(sitePath, arguments, consoleDir);
    }

    public int RegenerateSchemaSources(string sitePath)
    {
        if (string.IsNullOrEmpty(sitePath)) throw new ArgumentNullException(nameof(sitePath));

        sitePath = sitePath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        string consoleExePath = GetWorkspaceConsoleExePath(sitePath);

        if (!File.Exists(consoleExePath))
        {
            _output.WriteLine($"Executable not found: {consoleExePath}");
            return 0;
        }
        var consoleDir = Path.GetDirectoryName(consoleExePath);
        var appDirectory = Path.GetDirectoryName(Environment.ProcessPath) ?? Environment.CurrentDirectory;
        var logPath = Path.Combine(appDirectory, "WSCLog");
        _output.WriteLine($"Path to log file: {logPath}");
        var webAppPath = GetWebAppPath(sitePath);
        var configPath = GetConfigurationPath(sitePath);
        var arguments = $"-operation=\"RegenerateSchemaSources\" -workspaceName=\"Default\" -configurationPath=\"{SafePath(configPath)}\" -confRuntimeParentDirectory=\"{SafePath(webAppPath)}\" -logPath=\"{SafePath(logPath)}\" -autoExit=\"true\"";
        _output.WriteLine("Starting Regenerate Schema Sources...");
        return RunWorkspaceConsole(sitePath, arguments, consoleDir);
    }

    public int RebuildWorkspace(string sitePath)
    {
        if (string.IsNullOrEmpty(sitePath)) throw new ArgumentNullException(nameof(sitePath));

        sitePath = sitePath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        string consoleExePath = GetWorkspaceConsoleExePath(sitePath);

        if (!File.Exists(consoleExePath))
        {
            _output.WriteLine($"Executable not found: {consoleExePath}");
            return 0;
        }

        var consoleDir = Path.GetDirectoryName(consoleExePath);
        if (consoleDir == null)
        {
            return 0;
        }
        var appDirectory = Path.GetDirectoryName(Environment.ProcessPath) ?? Environment.CurrentDirectory;
        var logPath = Path.Combine(appDirectory, "WSCLog");
        _output.WriteLine($"Path to log file: {logPath}");
        var webAppPath = GetWebAppPath(sitePath);
        var configPath = GetConfigurationPath(sitePath);
        var arguments = $"-operation=\"RebuildWorkspace\" -workspaceName=\"Default\" -webApplicationPath=\"{SafePath(sitePath)}\" -configurationPath=\"{SafePath(configPath)}\" -confRuntimeParentDirectory=\"{SafePath(webAppPath)}\" -logPath=\"{SafePath(logPath)}\" -autoExit=\"true\"";
        _output.WriteLine("Starting Rebuild Workspace...");
        return RunWorkspaceConsole(sitePath, arguments, consoleDir);
    }

    public int BuildConfiguration(string sitePath, bool force = true)
    {
        if (string.IsNullOrEmpty(sitePath)) throw new ArgumentNullException(nameof(sitePath));

        sitePath = sitePath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        string consoleExePath = GetWorkspaceConsoleExePath(sitePath);

        if (!File.Exists(consoleExePath))
        {
            _output.WriteLine($"Executable not found: {consoleExePath}");
            return 0;
        }

        string? consoleDir = Path.GetDirectoryName(consoleExePath);
        if (consoleDir == null)
        {
            return 0;
        }
        var appDirectory = Path.GetDirectoryName(Environment.ProcessPath) ?? Environment.CurrentDirectory;
        string logPath = Path.Combine(appDirectory, "WSCLog");
        _output.WriteLine($"Path to log file: {logPath}");
        string webAppPath = GetWebAppPath(sitePath);
        string configPath = GetConfigurationPath(sitePath);
        string forceFlag = force ? "True" : "False";
        string arguments = $"-operation=\"BuildConfiguration\" -force=\"{forceFlag}\" -workspaceName=\"Default\" -destinationPath=\"{SafePath(webAppPath)}\" -configurationPath=\"{SafePath(configPath)}\" -confRuntimeParentDirectory=\"{SafePath(webAppPath)}\" -logPath=\"{SafePath(logPath)}\" -autoExit=\"true\"";
        _output.WriteLine(force ? "Starting Build Configuration (force=True, full rebuild)..." : "Starting Build Configuration (force=False, incremental)...");
        return RunWorkspaceConsole(sitePath, arguments, consoleDir);
    }

    public int Compile(string sitePath)
    {
        if (SupportsFastCompile(sitePath))
        {
            int buildCode = RunBuildOperation(sitePath);
            if (buildCode != 0)
            {
                return buildCode;
            }
            return BuildConfiguration(sitePath, force: false);
        }

        _output.WriteLine($"[INFO] Creatio below {Constants.MinimumVersionForFastCompile} has no Build operation; compiling through RegenerateSchemaSources.");

        int code = RegenerateSchemaSources(sitePath);
        if (code != 0)
        {
            return code;
        }
        return BuildConfiguration(sitePath, force: false);
    }

    public bool SupportsFastCompile(string sitePath)
    {
        var version = CreatioSiteLayout.GetSiteVersion(sitePath);
        return version != null && version >= Constants.MinimumVersionForFastCompile;
    }

    public int CompileFast(string sitePath)
    {
        if (!SupportsFastCompile(sitePath))
        {
            _output.WriteLine($"[WARN] Fast compile requires Creatio {Constants.MinimumVersionForFastCompile} or later; falling back to Compile.");
            return Compile(sitePath);
        }

        int code = RunBuildOperation(sitePath);
        if (code != 0)
        {
            return code;
        }
        return BuildConfiguration(sitePath, force: false);
    }

    private int RunBuildOperation(string sitePath)
    {
        if (string.IsNullOrEmpty(sitePath)) throw new ArgumentNullException(nameof(sitePath));

        sitePath = sitePath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        string consoleExePath = GetWorkspaceConsoleExePath(sitePath);

        if (!File.Exists(consoleExePath))
        {
            _output.WriteLine($"Executable not found: {consoleExePath}");
            return 0;
        }

        string? consoleDir = Path.GetDirectoryName(consoleExePath);
        if (consoleDir == null)
        {
            return 0;
        }

        var appDirectory = Path.GetDirectoryName(Environment.ProcessPath) ?? Environment.CurrentDirectory;
        string logPath = Path.Combine(appDirectory, "WSCLog");
        _output.WriteLine($"Path to log file: {logPath}");
        string webAppPath = GetWebAppPath(sitePath);
        string configPath = GetConfigurationPath(sitePath);
        string arguments = $"-operation=\"Build\" -workspaceName=\"Default\" -webApplicationPath=\"{SafePath(sitePath)}\" -destinationPath=\"{SafePath(webAppPath)}\" -configurationPath=\"{SafePath(configPath)}\" -confRuntimeParentDirectory=\"{SafePath(webAppPath)}\" -logPath=\"{SafePath(logPath)}\" -autoExit=\"true\"";
        _output.WriteLine("Starting Fast compile: server assembly (changed schemas)...");
        return RunWorkspaceConsole(sitePath, arguments, consoleDir);
    }

    private int RunRebuildOperation(string sitePath)
    {
        if (string.IsNullOrEmpty(sitePath)) throw new ArgumentNullException(nameof(sitePath));

        sitePath = sitePath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        string consoleExePath = GetWorkspaceConsoleExePath(sitePath);

        if (!File.Exists(consoleExePath))
        {
            _output.WriteLine($"Executable not found: {consoleExePath}");
            return 0;
        }

        string? consoleDir = Path.GetDirectoryName(consoleExePath);
        if (consoleDir == null)
        {
            return 0;
        }

        var appDirectory = Path.GetDirectoryName(Environment.ProcessPath) ?? Environment.CurrentDirectory;
        string logPath = Path.Combine(appDirectory, "WSCLog");
        _output.WriteLine($"Path to log file: {logPath}");
        string webAppPath = GetWebAppPath(sitePath);
        string configPath = GetConfigurationPath(sitePath);
        string arguments = $"-operation=\"Rebuild\" -workspaceName=\"Default\" -webApplicationPath=\"{SafePath(sitePath)}\" -destinationPath=\"{SafePath(webAppPath)}\" -configurationPath=\"{SafePath(configPath)}\" -confRuntimeParentDirectory=\"{SafePath(webAppPath)}\" -logPath=\"{SafePath(logPath)}\" -autoExit=\"true\"";
        _output.WriteLine("Starting Compile all: server assembly (all schemas)...");
        return RunWorkspaceConsole(sitePath, arguments, consoleDir);
    }

    public int CompileAll(string sitePath)
    {
        if (!SupportsFastCompile(sitePath))
        {
            _output.WriteLine($"[WARN] Compile all requires Creatio {Constants.MinimumVersionForFastCompile} or later; falling back to Extra Compile.");
            return CompileExtra(sitePath);
        }

        int rebuildCode = RunRebuildOperation(sitePath);
        if (rebuildCode != 0)
        {
            return rebuildCode;
        }
        return BuildConfiguration(sitePath, force: true);
    }

    public int CompileExtra(string sitePath)
    {
        int code = RegenerateSchemaSources(sitePath);
        if (code != 0)
        {
            return code;
        }

        code = RebuildWorkspace(sitePath);
        if (code != 0)
        {
            return code;
        }
        return BuildConfiguration(sitePath, force: true);
    }

    public int DeletePackages(string sitePath, string packageList)
    {
        if (string.IsNullOrEmpty(sitePath)) throw new ArgumentNullException(nameof(sitePath));
        if (string.IsNullOrEmpty(packageList)) throw new ArgumentNullException(nameof(packageList));

        sitePath = sitePath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        string consoleExePath = GetWorkspaceConsoleExePath(sitePath);

        if (!File.Exists(consoleExePath))
        {
            _output.WriteLine($"[ERROR] WorkspaceConsole not found: {consoleExePath}");
            return 0;
        }

        string? consoleDir = Path.GetDirectoryName(consoleExePath);
        if (consoleDir == null)
        {
            return 0;
        }
        var appDirectory = Path.GetDirectoryName(Environment.ProcessPath) ?? Environment.CurrentDirectory;
        string logPath = Path.Combine(appDirectory, "WSCLog");
        _output.WriteLine($"Path to log file: {logPath}");
        string webAppPath = GetWebAppPath(sitePath);
        string configPath = GetConfigurationPath(sitePath);
        string arguments = $"-operation=\"DeletePackages\" -workspaceName=\"Default\" -packagesToDelete=\"{string.Join(",", packageList.Split(new[] { '\n', '\r' }, StringSplitOptions.RemoveEmptyEntries))}\" -continueIfError=\"true\" -webApplicationPath=\"{SafePath(sitePath)}\" -configurationPath=\"{SafePath(configPath)}\" -confRuntimeParentDirectory=\"{SafePath(webAppPath)}\" -logPath=\"{SafePath(logPath)}\" -autoExit=\"true\"";
        _output.WriteLine($"Deleting packages: {packageList}");
        return RunWorkspaceConsole(sitePath, arguments, consoleDir);
    }

    public int LoadLicResponse(string sitePath, string licFilePath)
    {
        if (string.IsNullOrEmpty(sitePath)) throw new ArgumentNullException(nameof(sitePath));
        if (string.IsNullOrEmpty(licFilePath)) throw new ArgumentNullException(nameof(licFilePath));

        sitePath = sitePath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        string consoleExePath = GetWorkspaceConsoleExePath(sitePath);

        if (!File.Exists(consoleExePath))
        {
            _output.WriteLine($"Executable not found: {consoleExePath}");
            return 0;
        }

        string? consoleDir = Path.GetDirectoryName(consoleExePath);
        if (consoleDir == null) return 0;

        var appDirectory = Path.GetDirectoryName(Environment.ProcessPath) ?? Environment.CurrentDirectory;
        string logPath = Path.Combine(appDirectory, "WSCLog");
        _output.WriteLine($"Path to log file: {logPath}");
        string configPath = GetConfigurationPath(sitePath);
        string licFullPath = Path.GetFullPath(licFilePath);
        string licSourcePath = Path.GetDirectoryName(licFullPath) ?? string.Empty;
        string licFileName = Path.GetFileName(licFullPath);
        string arguments = $"-operation=\"LoadLicResponse\" -sourcePath=\"{SafePath(licSourcePath)}\" -fileName=\"{SafePath(licFileName)}\" -webApplicationPath=\"{SafePath(sitePath)}\" -configurationPath=\"{SafePath(configPath)}\" -logPath=\"{SafePath(logPath)}\" -autoExit=\"true\"";
        _output.WriteLine("Starting Load License Response...");
        return RunWorkspaceConsole(sitePath, arguments, consoleDir);
    }

    public int RestoreConfiguration(string sitePath, string backupPath, bool installPackageData = true, bool ignoreSqlScriptBackwardCompatibilityCheck = false)
    {
        if (string.IsNullOrEmpty(sitePath)) throw new ArgumentNullException(nameof(sitePath));
        if (string.IsNullOrEmpty(backupPath)) throw new ArgumentNullException(nameof(backupPath));

        sitePath = sitePath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

        var version = CreatioSiteLayout.GetSiteVersion(sitePath);
        if (version == null || version < Constants.MinimumVersionForRestoreConfiguration)
        {
            _output.WriteLine($"[ERROR] Restore requires Creatio {Constants.MinimumVersionForRestoreConfiguration} or later.");
            return -1;
        }

        string consoleExePath = GetWorkspaceConsoleExePath(sitePath);

        if (!File.Exists(consoleExePath))
        {
            _output.WriteLine($"Executable not found: {consoleExePath}");
            return 0;
        }

        string? consoleDir = Path.GetDirectoryName(consoleExePath);
        if (consoleDir == null) return 0;

        var appDirectory = Path.GetDirectoryName(Environment.ProcessPath) ?? Environment.CurrentDirectory;
        string logPath = Path.Combine(appDirectory, "WSCLog");
        _output.WriteLine($"Path to log file: {logPath}");
        string webAppPath = GetWebAppPath(sitePath);
        string configPath = GetConfigurationPath(sitePath);
        string installData = installPackageData ? "true" : "false";
        string ignoreSqlCheck = ignoreSqlScriptBackwardCompatibilityCheck ? "true" : "false";
        string arguments = $"-operation=\"RestoreConfiguration\" -workspaceName=\"Default\" -backupPath=\"{SafePath(backupPath)}\" -installPackageData=\"{installData}\" -ignoreSqlScriptBackwardCompatibilityCheck=\"{ignoreSqlCheck}\" -webApplicationPath=\"{SafePath(sitePath)}\" -configurationPath=\"{SafePath(configPath)}\" -confRuntimeParentDirectory=\"{SafePath(webAppPath)}\" -logPath=\"{SafePath(logPath)}\" -autoExit=\"true\"";
        _output.WriteLine("Starting Restore Configuration...");
        return RunWorkspaceConsole(sitePath, arguments, consoleDir);
    }

    public int PrevalidateInstallFromRepository(string sitePath, string packagesPath)
    {
        if (string.IsNullOrEmpty(sitePath)) throw new ArgumentNullException(nameof(sitePath));
        if (string.IsNullOrEmpty(packagesPath)) throw new ArgumentNullException(nameof(packagesPath));

        packagesPath = packagesPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        sitePath = sitePath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        string consoleExePath = GetWorkspaceConsoleExePath(sitePath);

        if (!File.Exists(consoleExePath))
        {
            _output.WriteLine($"Executable not found: {consoleExePath}");
            return 0;
        }

        string? consoleDir = Path.GetDirectoryName(consoleExePath);
        if (consoleDir == null) return 0;

        var tempPackagesPath = Path.Combine(packagesPath, "TempPackages");
        var appDirectory = Path.GetDirectoryName(Environment.ProcessPath) ?? Environment.CurrentDirectory;
        string logPath = Path.Combine(appDirectory, "WSCLog");
        _output.WriteLine($"Path to log file: {logPath}");
        string webAppPath = GetWebAppPath(sitePath);
        string configPath = GetConfigurationPath(sitePath);
        string arguments = $"-operation=\"PrevalidateInstallFromRepository\" -workspaceName=\"Default\" -sourcePath=\"{SafePath(packagesPath)}\" -destinationPath=\"{SafePath(tempPackagesPath)}\" -webApplicationPath=\"{SafePath(sitePath)}\" -configurationPath=\"{SafePath(configPath)}\" -confRuntimeParentDirectory=\"{SafePath(webAppPath)}\" -logPath=\"{SafePath(logPath)}\" -autoExit=\"true\"";
        _output.WriteLine("Starting Pre-validation of Install From Repository...");
        return RunWorkspaceConsole(sitePath, arguments, consoleDir);
    }

    public bool IsFileDesignModeEnabled(string sitePath)
    {
        if (string.IsNullOrWhiteSpace(sitePath) || !Directory.Exists(sitePath))
            return false;

        sitePath = sitePath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        bool isFramework = IsDotNetFramework(sitePath);
        var webConfigPath = isFramework
            ? Path.Combine(sitePath, "Web.config")
            : Path.Combine(sitePath, "Terrasoft.WebHost.dll.config");

        if (!File.Exists(webConfigPath))
            return false;

        try
        {
            var (_, fileDesignModeEnabled, _) = ReadWebConfigSettings(webConfigPath);
            return string.Equals(fileDesignModeEnabled, "true", StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex)
        {
            _output.WriteLine($"[WARN] Could not read FileDesignMode from {webConfigPath}, assuming disabled: {ex.Message}");
            return false;
        }
    }

    public string GetPkgPath(string sitePath)
    {
        if (string.IsNullOrEmpty(sitePath)) throw new ArgumentNullException(nameof(sitePath));
        return Path.Combine(GetConfigurationPath(sitePath), "Pkg");
    }

    public int DownloadPackages(string sitePath, string destinationPath)
    {
        if (string.IsNullOrEmpty(sitePath)) throw new ArgumentNullException(nameof(sitePath));

        sitePath = sitePath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        string consoleExePath = GetWorkspaceConsoleExePath(sitePath);

        if (!File.Exists(consoleExePath))
        {
            _output.WriteLine($"Executable not found: {consoleExePath}");
            return 0;
        }

        string? consoleDir = Path.GetDirectoryName(consoleExePath);
        if (consoleDir == null) return 0;

        var appDirectory = Path.GetDirectoryName(Environment.ProcessPath) ?? Environment.CurrentDirectory;
        string logPath = Path.Combine(appDirectory, "WSCLog");
        _output.WriteLine($"Path to log file: {logPath}");
        string webAppPath = GetWebAppPath(sitePath);
        string configPath = GetConfigurationPath(sitePath);
        string arguments = $"-operation=\"LoadPackagesToFileSystem\" -webApplicationPath=\"{SafePath(sitePath)}\" -configurationPath=\"{SafePath(configPath)}\" -confRuntimeParentDirectory=\"{SafePath(webAppPath)}\" -logPath=\"{SafePath(logPath)}\" -autoExit=\"true\"";
        _output.WriteLine("Starting Load Packages To File System (DB → FS)...");
        return RunWorkspaceConsole(sitePath, arguments, consoleDir);
    }

    public int LoadPackagesToDb(string sitePath)
    {
        if (string.IsNullOrEmpty(sitePath)) throw new ArgumentNullException(nameof(sitePath));

        sitePath = sitePath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        string consoleExePath = GetWorkspaceConsoleExePath(sitePath);

        if (!File.Exists(consoleExePath))
        {
            _output.WriteLine($"Executable not found: {consoleExePath}");
            return 0;
        }

        string? consoleDir = Path.GetDirectoryName(consoleExePath);
        if (consoleDir == null) return 0;

        var appDirectory = Path.GetDirectoryName(Environment.ProcessPath) ?? Environment.CurrentDirectory;
        string logPath = Path.Combine(appDirectory, "WSCLog");
        _output.WriteLine($"Path to log file: {logPath}");
        string webAppPath = GetWebAppPath(sitePath);
        string configPath = GetConfigurationPath(sitePath);
        string arguments = $"-operation=\"LoadPackagesToDB\" -webApplicationPath=\"{SafePath(sitePath)}\" -configurationPath=\"{SafePath(configPath)}\" -confRuntimeParentDirectory=\"{SafePath(webAppPath)}\" -logPath=\"{SafePath(logPath)}\" -autoExit=\"true\"";
        _output.WriteLine("Starting Load Packages To DB (FS → DB)...");
        return RunWorkspaceConsole(sitePath, arguments, consoleDir);
    }

    public int SaveLicenseRequest(string sitePath, string destinationPath, string customerId, string fileName)
    {
        if (string.IsNullOrEmpty(sitePath)) throw new ArgumentNullException(nameof(sitePath));
        if (string.IsNullOrEmpty(destinationPath)) throw new ArgumentNullException(nameof(destinationPath));
        if (string.IsNullOrEmpty(customerId)) throw new ArgumentNullException(nameof(customerId));

        sitePath = sitePath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        string consoleExePath = GetWorkspaceConsoleExePath(sitePath);

        if (!File.Exists(consoleExePath))
        {
            _output.WriteLine($"Executable not found: {consoleExePath}");
            return 0;
        }

        string? consoleDir = Path.GetDirectoryName(consoleExePath);
        if (consoleDir == null) return 0;

        var appDirectory = Path.GetDirectoryName(Environment.ProcessPath) ?? Environment.CurrentDirectory;
        string logPath = Path.Combine(appDirectory, "WSCLog");
        _output.WriteLine($"Path to log file: {logPath}");
        string configPath = GetConfigurationPath(sitePath);
        string fileNamePart = string.IsNullOrEmpty(fileName) ? "" : $" -fileName=\"{fileName}\"";
        string arguments = $"-operation=\"SaveLicenseRequest\" -destinationPath=\"{SafePath(destinationPath)}\" -customerId=\"{customerId}\"{fileNamePart} -webApplicationPath=\"{SafePath(sitePath)}\" -configurationPath=\"{SafePath(configPath)}\" -logPath=\"{SafePath(logPath)}\" -autoExit=\"true\"";
        _output.WriteLine("Starting Save License Request...");
        return RunWorkspaceConsole(sitePath, arguments, consoleDir);
    }

    private int RunWorkspaceConsole(string sitePath, string arguments, string? workingDirectory)
    {
        string exePath = GetWorkspaceConsoleExePath(sitePath);
        _output.WriteLine($"Running dotnet with args: {Quote(exePath)} {arguments}");

        var startedAt = DateTime.Now.AddSeconds(-5);
        int exitCode = StartWorkspaceConsole(sitePath, arguments, workingDirectory, exePath);
        ReportWorkspaceConsoleLog(arguments, startedAt);
        return exitCode;
    }

    private int StartWorkspaceConsole(string sitePath, string arguments, string? workingDirectory, string exePath)
    {
        bool isUnc = OperatingSystem.IsWindows() &&
                     (exePath.StartsWith(@"\\", StringComparison.Ordinal) ||
                      exePath.StartsWith("//", StringComparison.Ordinal));

        if (IsDotNetFramework(sitePath))
        {
            if (isUnc)
            {
                var dir = Path.GetDirectoryName(exePath)!;
                var name = Path.GetFileName(exePath);
                return ProcessHelper.Run("cmd.exe", $"/c pushd \"{dir}\" && \"{name}\" {arguments}", _output, null);
            }
            return ProcessHelper.Run(exePath, arguments, _output, workingDirectory);
        }

        if (isUnc)
        {
            var dir = Path.GetDirectoryName(exePath)!;
            var name = Path.GetFileName(exePath);
            return ProcessHelper.Run("cmd.exe", $"/c pushd \"{dir}\" && dotnet \"{name}\" {arguments}", _output, null);
        }
        return ProcessHelper.Run("dotnet", $"{Quote(exePath)} {arguments}", _output, workingDirectory);
    }

    private const int MaxReportedProblems = 15;
    private const int MaxReportedDetailLines = 3;

    private void ReportWorkspaceConsoleLog(string arguments, DateTime startedAt)
    {
        try
        {
            var logDirectory = WorkspaceConsoleLogReader.ReadArgument(arguments, "logPath");
            var operation = WorkspaceConsoleLogReader.ReadArgument(arguments, "operation");
            if (logDirectory == null)
            {
                return;
            }

            var file = WorkspaceConsoleLogReader.FindLatestLog(logDirectory, operation ?? string.Empty, startedAt);
            if (file == null)
            {
                _output.WriteLine("[WARN] WorkspaceConsole wrote no log file for this run.");
                return;
            }

            var report = WorkspaceConsoleLogReader.Read(file);
            var name = Path.GetFileName(file);

            if (report.Problems.Count == 0)
            {
                _output.WriteLine($"[INFO] WorkspaceConsole log {name}: {report.LineCount} line(s), nothing reported as a problem.");
                return;
            }

            _output.WriteLine($"[WARN] WorkspaceConsole log {name} reports {report.Problems.Count} problem(s) that never reached this window:");
            foreach (var problem in report.Problems.Take(MaxReportedProblems))
            {
                _output.WriteLine($"  {problem.Header}");
                foreach (var detail in problem.Details.Take(MaxReportedDetailLines))
                {
                    _output.WriteLine($"      {detail}");
                }

                var hidden = problem.Details.Count - MaxReportedDetailLines;
                if (hidden > 0)
                {
                    _output.WriteLine($"      (+{hidden} more line(s))");
                }
            }

            var remaining = report.Problems.Count - MaxReportedProblems;
            if (remaining > 0)
            {
                _output.WriteLine($"  (+{remaining} more problem(s))");
            }

            _output.WriteLine($"  Full log: {file}");
        }
        catch (Exception ex)
        {
            _output.WriteLine($"[WARN] Could not read the WorkspaceConsole log: {ex.Message}");
        }
    }

    private static string Quote(string path) => $"\"{path}\"";

    private string GetWebAppPath(string sitePath) => CreatioSiteLayout.GetWebAppPath(sitePath);

    private string GetConfigurationPath(string sitePath) => CreatioSiteLayout.GetConfigurationPath(sitePath);

    private bool IsDotNetFramework(string sitePath) => CreatioSiteLayout.IsDotNetFramework(sitePath);

    string SafePath(string path) => path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

}