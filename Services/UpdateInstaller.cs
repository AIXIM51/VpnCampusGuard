using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using VpnCampusGuard.Contracts;

namespace VpnCampusGuard.Services;

internal static class UpdateInstaller
{
    private const string ScriptName = "apply_update.ps1";
    private const string LogName = "update-apply.log";
    internal const string BackupDirectoryName = ".update_backup";
    private const string PendingBackupMarker = ".pending";
    private static readonly UTF8Encoding Utf8WithoutBom = new(false);

    public static AppDistributionKind DetectDistributionKind(string? currentExePath)
    {
        try
        {
            if (!string.IsNullOrWhiteSpace(currentExePath) && Path.GetDirectoryName(Path.GetFullPath(currentExePath)) is { } directory
                && (File.Exists(Path.Combine(directory, AppVersionInfo.InstallMarkerFileName))
                    || File.Exists(Path.Combine(directory, AppVersionInfo.UninstallerFileName))))
                return AppDistributionKind.Installed;
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or NotSupportedException) { }
        return AppDistributionKind.Portable;
    }

    public static OperationResult CheckInstallPreconditions(string? currentExePath, AppDistributionKind kind)
    {
        if (string.IsNullOrWhiteSpace(currentExePath) || !Path.IsPathFullyQualified(currentExePath)
            || !string.Equals(Path.GetFileName(currentExePath), AppVersionInfo.AppExecutableFileName, StringComparison.OrdinalIgnoreCase)
            || !File.Exists(currentExePath))
            return OperationResult.Fail("找不到正在运行的程序文件。请在浏览器中手动下载新版。");

        var directory = Path.GetDirectoryName(currentExePath)!;
        var probe = Path.Combine(directory, $".update-{Guid.NewGuid():N}.probe");
        try
        {
            if (kind == AppDistributionKind.Portable && !CanReplacePortableDirectory(directory, AppPaths.Current.DataDirectory))
                return OperationResult.Fail("这个程序文件夹不能自动替换。请在浏览器中手动下载新版。");
            using (new FileStream(probe, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose)) { }
            return OperationResult.Ok("可以在当前文件夹安装更新。");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return OperationResult.Fail("当前程序文件夹不能写入。请在浏览器中手动下载新版。");
        }
    }

    public static ProcessStartInfo Prepare(AppPaths paths, string currentExePath, string readyPackagePath, string sha256,
        AppDistributionKind kind)
    {
        var ready = Path.GetFullPath(readyPackagePath);
        var suffix = kind == AppDistributionKind.Installed ? ".ready.exe" : ".ready.zip";
        if (!string.Equals(Path.GetDirectoryName(ready), paths.UpdatesDirectory, StringComparison.OrdinalIgnoreCase)
            || !IsPackageFile(Path.GetFileName(ready), kind, suffix) || !File.Exists(ready) || !UpdateService.IsSha256(sha256)
            || (kind == AppDistributionKind.Portable
                && !CanReplacePortableDirectory(Path.GetDirectoryName(Path.GetFullPath(currentExePath))!, paths.DataDirectory)))
            throw new InvalidDataException("Invalid verified update path.");

        // 使用系统 PowerShell，通过固定引导代码先验证脚本内容，再执行同一份已验证字节。
        // 脚本位于用户可写目录，而应用以管理员权限运行，直接使用 -File 会信任磁盘上的任意内容。
        Directory.CreateDirectory(paths.UpdatesDirectory);
        var scriptPath = Path.Combine(paths.UpdatesDirectory, ScriptName);
        var script = Utf8WithoutBom.GetBytes(BuildApplyScriptContent());
        UpdateService.TryDelete(scriptPath);
        using (var output = new FileStream(scriptPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            output.Write(script);

        var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe"))
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            WindowStyle = ProcessWindowStyle.Hidden,
            WorkingDirectory = Environment.SystemDirectory,
            RedirectStandardInput = true,
            RedirectStandardOutput = true
        };
        foreach (var arg in new[] { "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-WindowStyle", "Hidden",
                     "-EncodedCommand", Convert.ToBase64String(Encoding.Unicode.GetBytes(Bootstrap)) })
            start.ArgumentList.Add(arg);
        start.Environment["VCG_UPDATE_SCRIPT"] = scriptPath;
        start.Environment["VCG_UPDATE_SCRIPT_HASH"] = Convert.ToHexString(SHA256.HashData(script));
        start.Environment["VCG_UPDATE_PID"] = Environment.ProcessId.ToString(CultureInfo.InvariantCulture);
        start.Environment["VCG_UPDATE_TARGET"] = currentExePath;
        start.Environment["VCG_UPDATE_READY"] = ready;
        start.Environment["VCG_UPDATE_KIND"] = kind.ToString();
        start.Environment["VCG_UPDATE_STAGING"] = Path.Combine(paths.UpdatesDirectory, $"staging-{Guid.NewGuid():N}");
        start.Environment["VCG_UPDATE_DATA"] = paths.DataDirectory;
        start.Environment["VCG_UPDATE_LOG"] = Path.Combine(paths.UpdatesDirectory, LogName);
        start.Environment["VCG_UPDATE_SHA256"] = sha256;
        return start;
    }

    private const string Bootstrap = """
        $ErrorActionPreference = 'Stop'
        $ProgressPreference = 'SilentlyContinue'
        $PSModuleAutoloadingPreference = 'None'
        try {
            $file = [IO.File]::OpenRead($env:VCG_UPDATE_SCRIPT)
            try {
                if ($file.Length -gt 16384) { exit 1 }
                $buffer = [IO.BinaryReader]::new($file)
                try { $bytes = $buffer.ReadBytes([int]$file.Length) } finally { $buffer.Dispose() }
            } finally { $file.Dispose() }
            $sha = [Security.Cryptography.SHA256]::Create()
            try { $actual = [BitConverter]::ToString($sha.ComputeHash($bytes)).Replace('-', '') }
            finally { $sha.Dispose() }
            if ($actual -cne $env:VCG_UPDATE_SCRIPT_HASH) { exit 1 }
        } catch { exit 1 }
        $apply = [scriptblock]::Create([Text.Encoding]::UTF8.GetString($bytes))
        & $apply -TargetPid ([int]$env:VCG_UPDATE_PID) -TargetExe $env:VCG_UPDATE_TARGET -ReadyPackage $env:VCG_UPDATE_READY -DistributionKind $env:VCG_UPDATE_KIND -StagingDir $env:VCG_UPDATE_STAGING -DataDir $env:VCG_UPDATE_DATA -LogPath $env:VCG_UPDATE_LOG -ExpectedSha256 $env:VCG_UPDATE_SHA256 -RequireCommit
        """;

    public static string BuildApplyScriptContent() => $$"""
        param(
            [Parameter(Mandatory=$true)][int]$TargetPid,
            [Parameter(Mandatory=$true)][string]$TargetExe,
            [Parameter(Mandatory=$true)][string]$ReadyPackage,
            [Parameter(Mandatory=$true)][ValidateSet('Installed','Portable')][string]$DistributionKind,
            [Parameter(Mandatory=$true)][string]$StagingDir,
            [Parameter(Mandatory=$true)][string]$DataDir,
            [Parameter(Mandatory=$true)][string]$LogPath,
            [Parameter(Mandatory=$true)][string]$ExpectedSha256,
            [switch]$RequireCommit
        )
        $ErrorActionPreference = 'Stop'
        $targetDir = [IO.Path]::GetDirectoryName($TargetExe)
        function Write-UpdateLog([string]$message) {
            try {
                $line = [DateTimeOffset]::Now.ToString('o') + ' ' + $message + [Environment]::NewLine
                [IO.File]::AppendAllText($LogPath, $line)
            } catch {}
        }
        function Assert-UpdateHash([IO.Stream]$stream) {
            $sha = [Security.Cryptography.SHA256]::Create()
            try {
                $actual = [BitConverter]::ToString($sha.ComputeHash($stream)).Replace('-', '')
                if ($actual -ne $ExpectedSha256) {
                    throw 'The verified update file changed.'
                }
            } finally { $sha.Dispose() }
        }
        if ($ExpectedSha256 -notmatch '\A[0-9a-fA-F]{64}\z') {
            Write-UpdateLog 'Invalid expected SHA-256.'
            exit 1
        }
        function Start-Application {
            $start = [Diagnostics.ProcessStartInfo]::new()
            $start.FileName = $TargetExe
            $start.WorkingDirectory = $targetDir
            $start.UseShellExecute = $false
            $start.CreateNoWindow = $true
            $process = [Diagnostics.Process]::Start($start)
            if ($null -eq $process) { throw 'Could not create the application process.' }
            $process.Dispose()
        }
        $parent = $null
        try {
            try { $parent = [Diagnostics.Process]::GetProcessById($TargetPid) } catch [ArgumentException] {}
            if ($null -ne $parent) { $null = $parent.Handle }
            if ($RequireCommit) {
                [Console]::WriteLine('READY')
                if ([Console]::ReadLine() -cne 'APPLY') { exit 1 }
            }
            if ($null -ne $parent) {
                $deadline = [Diagnostics.Stopwatch]::StartNew()
                while (-not $parent.WaitForExit(250)) {
                    if ($deadline.Elapsed.TotalSeconds -ge 30) {
                        Write-UpdateLog 'Timed out waiting for the old process. The executable was not changed.'
                        exit 1
                    }
                }
            }
        } finally {
            if ($null -ne $parent) { $parent.Dispose() }
        }
        [Threading.Thread]::Sleep(300)

        function Get-SetupArguments([string]$directory) {
            $escapedTargetDir = $directory -replace '(\\*)"', '$1$1\"' -replace '(\\+)\z', '$1$1'
            return '/VERYSILENT /SUPPRESSMSGBOXES /NORESTART /CLOSEAPPLICATIONS "/DIR=' + $escapedTargetDir + '"'
        }
        function Test-ApplicationRunning {
            foreach ($running in [Diagnostics.Process]::GetProcessesByName([IO.Path]::GetFileNameWithoutExtension($TargetExe))) {
                try {
                    if ($running.MainModule.FileName -eq $TargetExe) { return $true }
                } catch {} finally { $running.Dispose() }
            }
            return $false
        }
        function Assert-NoDirectoryOverlap {
            $targetRoot = [IO.Path]::GetFullPath($targetDir).TrimEnd('\') + '\'
            $dataRoot = [IO.Path]::GetFullPath($DataDir).TrimEnd('\') + '\'
            if ($targetRoot -eq [IO.Path]::GetPathRoot($targetRoot) -or
                $targetRoot.StartsWith($dataRoot, [StringComparison]::OrdinalIgnoreCase) -or
                $dataRoot.StartsWith($targetRoot, [StringComparison]::OrdinalIgnoreCase)) {
                throw 'Program directory overlaps user data.'
            }
            for ($dir = [IO.DirectoryInfo]::new($targetDir); $null -ne $dir; $dir = $dir.Parent) {
                if (($dir.Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0) { throw 'Linked program directory.' }
            }
        }
        function Get-ArchiveDestination([string]$name, [string]$root) {
            $name = $name.Replace('\', '/')
            if ($name.StartsWith('/') -or $name -match '[:\p{Cc}]') { throw 'Unsafe ZIP path.' }
            $relative = $name
            if ($name.EndsWith('/')) { $relative = $name.Substring(0, $name.Length - 1) }
            if ($relative.Length -eq 0 -or $relative.Length -gt 1024) { throw 'Unsafe ZIP path length.' }
            $segments = $relative.Split('/')
            if ($segments[0] -in @('{{BackupDirectoryName}}', '{{AppVersionInfo.InstallMarkerFileName}}', '{{AppVersionInfo.UninstallerFileName}}')) {
                throw 'Reserved ZIP path.'
            }
            foreach ($segment in $segments) {
                if ($segment.Length -eq 0 -or $segment.EndsWith('.') -or $segment.EndsWith(' ') -or
                    $segment.IndexOfAny([IO.Path]::GetInvalidFileNameChars()) -ge 0 -or
                    $segment -match '\A(?:CON|PRN|AUX|NUL|CONIN\$|CONOUT\$|(?:COM|LPT)[0-9\u00B9\u00B2\u00B3]) *(?:\.|\z)') {
                    throw 'Unsafe ZIP path segment.'
                }
            }
            $full = [IO.Path]::GetFullPath([IO.Path]::Combine($root, $relative.Replace('/', '\')))
            if ($full.Length -le $root.Length -or -not $full.StartsWith($root, [StringComparison]::OrdinalIgnoreCase)) {
                throw 'ZIP path escapes staging.'
            }
            return $full
        }
        function Expand-PortablePackage {
            [void][Reflection.Assembly]::Load('System.IO.Compression, Version=4.0.0.0, Culture=neutral, PublicKeyToken=b77a5c561934e089')
            [void][Reflection.Assembly]::Load('System.IO.Compression.FileSystem, Version=4.0.0.0, Culture=neutral, PublicKeyToken=b77a5c561934e089')
            $root = [IO.Path]::GetFullPath($StagingDir).TrimEnd('\') + '\'
            $archive = [System.IO.Compression.ZipFile]::OpenRead($ReadyPackage)
            try {
                if ($archive.Entries.Count -gt {{UpdateService.PortableEntryLimit}}) { throw 'Too many ZIP entries.' }
                $limit = {{UpdateService.PortableExpandedSizeLimit}}L
                $expanded = 0L
                $seen = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
                $buffer = [byte[]]::new(65536)
                foreach ($entry in $archive.Entries) {
                    $full = Get-ArchiveDestination $entry.FullName $root
                    if (-not $seen.Add($full)) { throw 'Duplicate ZIP path.' }
                    $directory = $entry.FullName.EndsWith('/') -or $entry.FullName.EndsWith('\')
                    if ($entry.Length -lt 0 -or $entry.Length -gt ($limit - $expanded) -or ($directory -and $entry.Length -ne 0)) {
                        throw 'ZIP exceeds the extraction limit or contains an invalid folder.'
                    }
                    $expanded += $entry.Length
                    if ($directory) { [void][IO.Directory]::CreateDirectory($full); continue }
                    [void][IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($full))
                    $inputStream = $entry.Open()
                    try {
                        $outputStream = [IO.File]::Open($full, [IO.FileMode]::CreateNew, [IO.FileAccess]::Write, [IO.FileShare]::None)
                        try {
                            $remaining = $entry.Length
                            while (($read = $inputStream.Read($buffer, 0, $buffer.Length)) -gt 0) {
                                if ($read -gt $remaining) { throw 'ZIP entry exceeds its declared size.' }
                                $outputStream.Write($buffer, 0, $read)
                                $remaining -= $read
                            }
                            if ($remaining -ne 0) { throw 'Incomplete ZIP entry.' }
                        } finally { $outputStream.Dispose() }
                    } finally { $inputStream.Dispose() }
                }
            } finally { $archive.Dispose() }
            $exe = [IO.Path]::Combine($StagingDir, [IO.Path]::GetFileName($TargetExe))
            $verify = [IO.File]::OpenRead($exe)
            try {
                if ($verify.ReadByte() -ne 77 -or $verify.ReadByte() -ne 90) { throw 'Invalid application in ZIP.' }
            } finally { $verify.Dispose() }
        }
        function Move-WithRetry([IO.FileSystemInfo]$item, [string]$destination) {
            for ($attempt = 1; $attempt -le 15; $attempt++) {
                try {
                    if ($item -is [IO.DirectoryInfo]) { [IO.Directory]::Move($item.FullName, $destination) }
                    else { [IO.File]::Move($item.FullName, $destination) }
                    return
                } catch {
                    if ($attempt -eq 15) { throw }
                    [Threading.Thread]::Sleep(300)
                }
            }
        }
        function Copy-StagedItem([IO.FileSystemInfo]$item, [string]$destination) {
            if (($item.Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0) { throw 'Linked staging entry.' }
            if ($item -is [IO.DirectoryInfo]) {
                [void][IO.Directory]::CreateDirectory($destination)
                foreach ($child in $item.GetFileSystemInfos()) {
                    Copy-StagedItem $child ([IO.Path]::Combine($destination, $child.Name))
                }
            } else { [IO.File]::Copy($item.FullName, $destination, $false) }
        }
        function Remove-Tree([string]$path) {
            if ([IO.Directory]::Exists($path)) { [IO.Directory]::Delete($path, $true) }
            else { [IO.File]::Delete($path) }
        }
        $backupName = '{{BackupDirectoryName}}'
        $backupDir = [IO.Path]::Combine($targetDir, $backupName)
        $pending = [IO.Path]::Combine($backupDir, '{{PendingBackupMarker}}')
        $movedOld = [Collections.Generic.List[IO.FileSystemInfo]]::new()
        $placedNew = [Collections.Generic.List[string]]::new()
        $ownsStaging = $false
        $ownsBackup = $false
        try {
            $verified = [IO.File]::OpenRead($ReadyPackage)
            try {
                Assert-UpdateHash $verified
                if ($DistributionKind -eq 'Installed') {
                    $start = [Diagnostics.ProcessStartInfo]::new()
                    $start.FileName = $ReadyPackage
                    $start.Arguments = Get-SetupArguments $targetDir
                    $start.WorkingDirectory = $targetDir
                    $start.UseShellExecute = $false
                    $start.CreateNoWindow = $true
                    $setup = [Diagnostics.Process]::Start($start)
                    if ($null -eq $setup) { throw 'Could not start the installer.' }
                    try {
                        $setup.WaitForExit()
                        if ($setup.ExitCode -ne 0) { throw ('Installer exit code: ' + $setup.ExitCode) }
                    } finally { $setup.Dispose() }
                } else {
                    Assert-NoDirectoryOverlap
                    if ([IO.Directory]::Exists($StagingDir) -or [IO.File]::Exists($StagingDir)) { throw 'Staging already exists.' }
                    [void][IO.Directory]::CreateDirectory($StagingDir)
                    $ownsStaging = $true
                    Expand-PortablePackage
                }
            } finally { $verified.Dispose() }

            if ($DistributionKind -eq 'Installed') {
                Write-UpdateLog 'Installer completed successfully.'
                [Threading.Thread]::Sleep(1500)
                if (-not (Test-ApplicationRunning)) { Start-Application }
                exit 0
            }

            $existing = [IO.DirectoryInfo]::new($targetDir).GetFileSystemInfos()
            foreach ($item in $existing) {
                if ($item.Name -eq '{{PendingBackupMarker}}') { throw 'Program directory contains a reserved backup name.' }
            }
            if ([IO.Directory]::Exists($backupDir)) {
                if ([IO.File]::Exists($pending) -or ([IO.File]::GetAttributes($backupDir) -band [IO.FileAttributes]::ReparsePoint)) {
                    throw 'An unfinished backup or linked backup directory already exists.'
                }
                Remove-Tree $backupDir
            }
            [void][IO.Directory]::CreateDirectory($backupDir)
            $ownsBackup = $true
            [IO.File]::WriteAllText($pending, '')
            foreach ($item in $existing) {
                if ($item.Name -eq $backupName) { continue }
                Move-WithRetry $item ([IO.Path]::Combine($backupDir, $item.Name))
                $movedOld.Add($item)
            }
            Write-UpdateLog 'Backed up the old application files.'
            # Copy first so staging can be on a different drive. Delete it after placing all files.
            foreach ($item in [IO.DirectoryInfo]::new($StagingDir).GetFileSystemInfos()) {
                $destination = [IO.Path]::Combine($targetDir, $item.Name)
                if ([IO.File]::Exists($destination) -or [IO.Directory]::Exists($destination)) { throw 'Destination already exists.' }
                $placedNew.Add($destination)
                Copy-StagedItem $item $destination
            }
            Remove-Tree $StagingDir
            $ownsStaging = $false
            if (-not [IO.File]::Exists($TargetExe)) { throw 'The new application file is missing.' }
            Start-Application
            try { [IO.File]::Delete($pending) } catch { Write-UpdateLog ('Could not clear backup marker: ' + $_.Exception.Message) }
            Write-UpdateLog 'Started the updated application.'
            exit 0
        } catch {
            Write-UpdateLog ('Update failed: ' + $_.Exception.Message)
            if ($ownsBackup) {
                try {
                    # Only remove items we started placing; a partial backup leaves old files in place.
                    foreach ($path in $placedNew) { Remove-Tree $path }
                    foreach ($item in $movedOld) {
                        $source = [IO.Path]::Combine($backupDir, $item.Name)
                        if ($item -is [IO.DirectoryInfo]) { $saved = [IO.DirectoryInfo]::new($source) }
                        else { $saved = [IO.FileInfo]::new($source) }
                        Move-WithRetry $saved $item.FullName
                    }
                    Remove-Tree $backupDir
                    Write-UpdateLog 'Restored the old application files from backup.'
                } catch {
                    Write-UpdateLog ('Rollback failed: ' + $_.Exception.Message)
                    exit 2
                }
            }
            try {
                if ([IO.File]::Exists($TargetExe)) {
                    Start-Application
                    Write-UpdateLog 'Restarted the old application.'
                }
            } catch { Write-UpdateLog ('Could not restart the old application: ' + $_.Exception.Message) }
            exit 1
        } finally {
            if ($ownsStaging) {
                try { Remove-Tree $StagingDir } catch { Write-UpdateLog ('Could not clear staging: ' + $_.Exception.Message) }
            }
        }
        """;

    public static void CleanupStaleArtifacts(AppPaths paths, string? currentExePath)
    {
        try
        {
            if (string.Equals(Path.GetFileName(currentExePath), AppVersionInfo.AppExecutableFileName, StringComparison.OrdinalIgnoreCase)
                && File.Exists(currentExePath))
            {
                UpdateService.TryDelete(currentExePath + ".bak");
                var directory = Path.GetDirectoryName(currentExePath)!;
                if (CanReplacePortableDirectory(directory, paths.DataDirectory))
                {
                    var backup = Path.Combine(directory, BackupDirectoryName);
                    // 回滚未完成时保留备份，以便手动恢复。
                    if (!File.Exists(Path.Combine(backup, PendingBackupMarker)))
                        TryDeleteDirectory(backup);
                }
            }
            if (Directory.Exists(paths.UpdatesDirectory))
            {
                foreach (var path in Directory.EnumerateFiles(paths.UpdatesDirectory))
                {
                    var name = Path.GetFileName(path);
                    if (name.EndsWith(".part", StringComparison.OrdinalIgnoreCase) || name.EndsWith(".ready.exe", StringComparison.OrdinalIgnoreCase)
                        || name.EndsWith(".ready.zip", StringComparison.OrdinalIgnoreCase) || name.Equals(ScriptName, StringComparison.OrdinalIgnoreCase))
                        UpdateService.TryDelete(path);
                }
                foreach (var directory in Directory.EnumerateDirectories(paths.UpdatesDirectory, "staging-*"))
                    TryDeleteDirectory(directory);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { }
    }

    private static void TryDeleteDirectory(string directory)
    {
        try
        {
            if (Directory.Exists(directory))
                Directory.Delete(directory, (File.GetAttributes(directory) & FileAttributes.ReparsePoint) == 0);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private static bool CanReplacePortableDirectory(string directory, string dataDirectory)
    {
        var target = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
        var data = Path.TrimEndingDirectorySeparator(Path.GetFullPath(dataDirectory));
        if (Path.GetPathRoot(target) == target)
            return false;
        var targetRoot = Path.EndsInDirectorySeparator(target) ? target : target + Path.DirectorySeparatorChar;
        var dataRoot = Path.EndsInDirectorySeparator(data) ? data : data + Path.DirectorySeparatorChar;
        if (targetRoot.StartsWith(dataRoot, StringComparison.OrdinalIgnoreCase)
            || dataRoot.StartsWith(targetRoot, StringComparison.OrdinalIgnoreCase))
            return false;
        for (var parent = new DirectoryInfo(target); parent is not null; parent = parent.Parent)
            if ((parent.Attributes & FileAttributes.ReparsePoint) != 0)
                return false;
        return true;
    }

    private static bool IsPackageFile(string fileName, AppDistributionKind kind, string suffix)
    {
        var prefix = UpdateService.PackageStem(kind) + "-";
        return fileName.Length > prefix.Length + suffix.Length
            && fileName.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
            && fileName.EndsWith(suffix, StringComparison.OrdinalIgnoreCase)
            && SemanticVersion.TryParse(fileName[prefix.Length..^suffix.Length], out _);
    }
}
