using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;

namespace WinUtils.Services;

public enum RegistryCleanupItemKind
{
    Key,
    Value,
}

public sealed class RegistryCleanupFinding : INotifyPropertyChanged
{
    private bool _isSelected = true;

    public string Id { get; init; } = "";
    public string Category { get; init; } = "";
    public string Title { get; init; } = "";
    public string Detail { get; init; } = "";
    public string Location { get; init; } = "";
    public RegistryHive Hive { get; init; }
    public RegistryView View { get; init; }
    public string SubKeyPath { get; init; } = "";
    public string? ValueName { get; init; }
    public RegistryCleanupItemKind ItemKind { get; init; }

    public bool IsSelected
    {
        get => _isSelected;
        set
        {
            if (_isSelected == value)
                return;

            _isSelected = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsSelected)));
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;
}

public sealed class RegistryScanResult
{
    public List<RegistryCleanupFinding> Findings { get; init; } = new();
    public int CheckedEntries { get; init; }
    public int ProtectedEntries { get; init; }
    public List<string> Errors { get; init; } = new();
}

public sealed class RegistryCleanupResult
{
    public int RemovedCount { get; init; }
    public int SkippedCount { get; init; }
    public List<string> Errors { get; init; } = new();
    public string? BackupPath { get; init; }
}

public sealed class RegistryRestoreResult
{
    public int RestoredCount { get; init; }
    public int SkippedCount { get; init; }
    public List<string> Errors { get; init; } = new();
    public string BackupPath { get; init; } = "";
}

public sealed class RegistryBackupInfo
{
    public string Path { get; init; } = "";
    public DateTime CreatedAt { get; init; }
    public int ItemCount { get; init; }
}

public sealed class RegistryCleaner
{
    private const string AppPaths = @"SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths";
    private const string Run = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Run";
    private const string RunOnce = @"SOFTWARE\Microsoft\Windows\CurrentVersion\RunOnce";
    private const int MinimumAgeDays = 30;

    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    private static readonly string BackupDirectory = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "WinUtils",
        "RegistryBackups"
    );

    private static readonly string[] ScriptHosts = { "wscript.exe", "wscript", "cscript.exe", "cscript" };

    private static readonly string[] PowerShellHosts = { "powershell.exe", "powershell", "pwsh.exe", "pwsh" };

    public RegistryScanResult Scan()
    {
        var findings = new List<RegistryCleanupFinding>();
        var checkedEntries = 0;
        var protectedEntries = 0;
        var errors = new List<string>();
        var installLocations = ReadActiveInstallLocations(errors);

        if (errors.Count > 0)
            return new RegistryScanResult { Errors = errors };

        foreach (var hive in new[] { RegistryHive.CurrentUser, RegistryHive.LocalMachine })
            ScanAppPaths(hive, findings, installLocations, ref checkedEntries, ref protectedEntries, errors);

        foreach (var hive in new[] { RegistryHive.CurrentUser, RegistryHive.LocalMachine })
        foreach (var view in RegistryViews(hive))
        {
            ScanStartupKey(
                hive,
                view,
                Run,
                "Startup entry",
                findings,
                installLocations,
                ref checkedEntries,
                ref protectedEntries,
                errors
            );
            ScanStartupKey(
                hive,
                view,
                RunOnce,
                "One-time startup entry",
                findings,
                installLocations,
                ref checkedEntries,
                ref protectedEntries,
                errors
            );
        }

        return new RegistryScanResult
        {
            Findings = findings,
            CheckedEntries = checkedEntries,
            ProtectedEntries = protectedEntries,
            Errors = errors,
        };
    }

    public RegistryCleanupResult Clean(IReadOnlyCollection<RegistryCleanupFinding> selected)
    {
        if (selected.Count == 0)
            return new RegistryCleanupResult();

        var selectedIds = selected.Select(f => f.Id).ToHashSet(StringComparer.Ordinal);
        var scan = Scan();
        if (scan.Errors.Count > 0)
        {
            return new RegistryCleanupResult { SkippedCount = selected.Count, Errors = scan.Errors };
        }

        var current = scan.Findings.Where(f => selectedIds.Contains(f.Id)).ToList();
        var skipped = selected.Count - current.Count;

        if (current.Count == 0)
            return new RegistryCleanupResult { SkippedCount = skipped };

        var entries = new List<RegistryBackupEntry>();
        var captureErrors = new List<string>();

        foreach (var finding in current)
        {
            try
            {
                entries.Add(Capture(finding));
            }
            catch (Exception e)
            {
                captureErrors.Add($"{finding.Title}: {e.Message}");
            }
        }

        if (captureErrors.Count > 0)
        {
            return new RegistryCleanupResult { SkippedCount = selected.Count, Errors = captureErrors };
        }

        string backupPath;
        try
        {
            backupPath = SaveBackup(entries);
        }
        catch (Exception e)
        {
            return new RegistryCleanupResult
            {
                SkippedCount = selected.Count,
                Errors = new List<string> { $"Backup failed: {e.Message}" },
            };
        }

        var finalScan = Scan();
        if (finalScan.Errors.Count > 0)
        {
            return new RegistryCleanupResult
            {
                SkippedCount = selected.Count,
                Errors = finalScan.Errors,
                BackupPath = backupPath,
            };
        }

        var finalIds = finalScan.Findings.Select(f => f.Id).ToHashSet(StringComparer.Ordinal);
        var removed = 0;
        var errors = new List<string>();
        for (var i = 0; i < current.Count; i++)
        {
            var finding = current[i];
            if (!finalIds.Contains(finding.Id))
            {
                skipped++;
                continue;
            }

            try
            {
                var latest = Capture(finding);
                if (!BackupEntriesEqual(entries[i], latest))
                {
                    skipped++;
                    continue;
                }

                Delete(finding);
                if (TargetExists(entries[i]))
                    throw new InvalidOperationException("Registry record still exists after deletion.");
                removed++;
            }
            catch (Exception e)
            {
                errors.Add($"{finding.Title}: {e.Message}");
            }
        }

        return new RegistryCleanupResult
        {
            RemovedCount = removed,
            SkippedCount = skipped,
            Errors = errors,
            BackupPath = backupPath,
        };
    }

    public RegistryBackupInfo? GetLatestBackup()
    {
        if (!Directory.Exists(BackupDirectory))
            return null;

        string[] paths;
        try
        {
            paths = Directory.GetFiles(BackupDirectory, "registry-backup-*.json");
        }
        catch
        {
            return null;
        }

        foreach (var path in paths.OrderByDescending(File.GetLastWriteTimeUtc))
        {
            try
            {
                var backup = LoadBackup(path);
                if (!IsBackupForCurrentUser(backup))
                    continue;

                return new RegistryBackupInfo
                {
                    Path = path,
                    CreatedAt = backup.CreatedAtUtc.ToLocalTime(),
                    ItemCount = backup.Entries.Count,
                };
            }
            catch { }
        }

        return null;
    }

    public RegistryRestoreResult RestoreLatest()
    {
        var info =
            GetLatestBackup() ?? throw new InvalidOperationException("No valid backup is available for this PC.");
        var backup = LoadBackup(info.Path);
        if (!IsBackupForCurrentUser(backup))
            throw new InvalidDataException("The backup belongs to a different Windows user or PC.");

        var restored = 0;
        var skipped = 0;
        var errors = new List<string>();

        foreach (var entry in backup.Entries)
        {
            try
            {
                if (TargetExists(entry))
                {
                    skipped++;
                    continue;
                }

                Restore(entry);
                if (!TargetExists(entry))
                    throw new InvalidOperationException("Registry record is still missing after restore.");
                restored++;
            }
            catch (Exception e)
            {
                errors.Add($"{Describe(entry)}: {e.Message}");
            }
        }

        return new RegistryRestoreResult
        {
            RestoredCount = restored,
            SkippedCount = skipped,
            Errors = errors,
            BackupPath = info.Path,
        };
    }

    private static void ScanAppPaths(
        RegistryHive hive,
        List<RegistryCleanupFinding> findings,
        IReadOnlyCollection<string> installLocations,
        ref int checkedEntries,
        ref int protectedEntries,
        List<string> errors
    )
    {
        var view = Environment.Is64BitOperatingSystem ? RegistryView.Registry64 : RegistryView.Registry32;

        try
        {
            using var baseKey = RegistryKey.OpenBaseKey(hive, view);
            using var root = baseKey.OpenSubKey(AppPaths, false);
            if (root is null)
                return;

            foreach (var subName in root.GetSubKeyNames())
            {
                checkedEntries++;
                try
                {
                    using var key = root.OpenSubKey(subName, false);
                    if (key is null)
                        continue;

                    var command = key.GetValue("", null, RegistryValueOptions.DoNotExpandEnvironmentNames) as string;
                    if (!TryGetDirectTarget(command, out var target) || File.Exists(target))
                        continue;

                    if (!subName.Equals(Path.GetFileName(target), StringComparison.OrdinalIgnoreCase))
                    {
                        protectedEntries++;
                        continue;
                    }

                    if (!IsSafeMissingTarget(target, key, installLocations, out var ageDays))
                    {
                        protectedEntries++;
                        continue;
                    }

                    var subKeyPath = $@"{AppPaths}\{subName}";
                    findings.Add(
                        CreateFinding(
                            "App path",
                            subName,
                            target,
                            ageDays,
                            hive,
                            view,
                            subKeyPath,
                            null,
                            RegistryCleanupItemKind.Key
                        )
                    );
                }
                catch (Exception e)
                {
                    protectedEntries++;
                    errors.Add($"{HiveLabel(hive)}\\{AppPaths}\\{subName}: {e.Message}");
                }
            }
        }
        catch (Exception e)
        {
            errors.Add($"{HiveLabel(hive)}\\{AppPaths}: {e.Message}");
        }
    }

    private static void ScanStartupKey(
        RegistryHive hive,
        RegistryView view,
        string subKeyPath,
        string category,
        List<RegistryCleanupFinding> findings,
        IReadOnlyCollection<string> installLocations,
        ref int checkedEntries,
        ref int protectedEntries,
        List<string> errors
    )
    {
        try
        {
            using var baseKey = RegistryKey.OpenBaseKey(hive, view);
            using var key = baseKey.OpenSubKey(subKeyPath, false);
            if (key is null)
                return;

            foreach (var valueName in key.GetValueNames())
            {
                checkedEntries++;
                try
                {
                    var command =
                        key.GetValue(valueName, null, RegistryValueOptions.DoNotExpandEnvironmentNames) as string;
                    if (!TryGetLaunchTarget(command, out var target) || File.Exists(target))
                        continue;

                    if (!IsSafeMissingTarget(target, key, installLocations, out var ageDays))
                    {
                        protectedEntries++;
                        continue;
                    }

                    findings.Add(
                        CreateFinding(
                            category,
                            string.IsNullOrWhiteSpace(valueName) ? "Default value" : valueName,
                            target,
                            ageDays,
                            hive,
                            view,
                            subKeyPath,
                            valueName,
                            RegistryCleanupItemKind.Value
                        )
                    );
                }
                catch (Exception e)
                {
                    protectedEntries++;
                    errors.Add($"{HiveLabel(hive)}\\{subKeyPath} · {valueName}: {e.Message}");
                }
            }
        }
        catch (Exception e)
        {
            errors.Add($"{HiveLabel(hive)}\\{subKeyPath}: {e.Message}");
        }
    }

    private static RegistryCleanupFinding CreateFinding(
        string category,
        string title,
        string target,
        int ageDays,
        RegistryHive hive,
        RegistryView view,
        string subKeyPath,
        string? valueName,
        RegistryCleanupItemKind itemKind
    )
    {
        var viewLabel = Environment.Is64BitOperatingSystem
            ? view == RegistryView.Registry32
                ? "32-bit"
                : "64-bit"
            : "32-bit";
        var valueSuffix = valueName is null ? "" : $" · {valueName}";
        return new RegistryCleanupFinding
        {
            Id = CreateId(hive, view, subKeyPath, valueName, itemKind),
            Category = category,
            Title = title,
            Detail =
                $"Target is gone and its owning folder is absent; registry record unchanged for {ageDays} days: {target}",
            Location = $"{HiveLabel(hive)}\\{subKeyPath} [{viewLabel}]{valueSuffix}",
            Hive = hive,
            View = view,
            SubKeyPath = subKeyPath,
            ValueName = valueName,
            ItemKind = itemKind,
        };
    }

    private static bool IsSafeMissingTarget(
        string target,
        RegistryKey key,
        IReadOnlyCollection<string> installLocations,
        out int ageDays
    )
    {
        ageDays = 0;
        if (!Path.IsPathFullyQualified(target) || target.StartsWith(@"\\", StringComparison.Ordinal))
            return false;

        string fullPath;
        try
        {
            fullPath = Path.GetFullPath(target);
        }
        catch
        {
            return false;
        }

        if (HasUnexpandedVariable(fullPath) || IsProtectedPath(fullPath) || !IsOnReadyFixedDrive(fullPath))
            return false;

        var parent = Path.GetDirectoryName(fullPath);
        if (string.IsNullOrWhiteSpace(parent) || Directory.Exists(parent) || IsSharedInstallRoot(parent))
            return false;

        if (installLocations.Any(location => IsWithin(fullPath, location)))
            return false;

        var lastWrite = GetLastWriteTimeUtc(key);
        ageDays = Math.Max(0, (int)(DateTime.UtcNow - lastWrite).TotalDays);
        return ageDays >= MinimumAgeDays;
    }

    private static bool TryGetDirectTarget(string? command, out string target)
    {
        target = "";
        if (string.IsNullOrWhiteSpace(command))
            return false;

        var expanded = Environment.ExpandEnvironmentVariables(command.Trim());
        var candidate = ExtractFirstArgument(expanded);
        if (string.IsNullOrWhiteSpace(candidate))
            return false;

        target = TrimCommandPunctuation(candidate);
        return Path.IsPathFullyQualified(target);
    }

    private static bool TryGetLaunchTarget(string? command, out string target)
    {
        target = "";
        if (string.IsNullOrWhiteSpace(command))
            return false;

        var expanded = Environment.ExpandEnvironmentVariables(command.Trim());
        var arguments = SplitCommandLine(expanded);
        if (arguments.Count == 0)
            return false;

        var executable = Path.GetFileName(arguments[0]);
        if (
            executable.Equals("rundll32.exe", StringComparison.OrdinalIgnoreCase)
            || executable.Equals("rundll32", StringComparison.OrdinalIgnoreCase)
        )
        {
            if (arguments.Count < 2)
                return false;

            target = TrimCommandPunctuation(arguments[1].Split(',')[0]);
            return Path.IsPathFullyQualified(target);
        }

        if (ScriptHosts.Contains(executable, StringComparer.OrdinalIgnoreCase))
        {
            if (arguments.Count < 2)
                return false;

            target = TrimCommandPunctuation(arguments[1]);
            return Path.IsPathFullyQualified(target);
        }

        if (PowerShellHosts.Contains(executable, StringComparer.OrdinalIgnoreCase))
        {
            for (var i = 1; i < arguments.Count - 1; i++)
            {
                if (
                    !arguments[i].Equals("-File", StringComparison.OrdinalIgnoreCase)
                    && !arguments[i].Equals("-f", StringComparison.OrdinalIgnoreCase)
                )
                    continue;

                target = TrimCommandPunctuation(arguments[i + 1]);
                return Path.IsPathFullyQualified(target);
            }

            return false;
        }

        if (IsIndirectHost(executable))
            return false;

        target = TrimCommandPunctuation(arguments[0]);
        return Path.IsPathFullyQualified(target);
    }

    private static List<string> SplitCommandLine(string command)
    {
        var result = new List<string>();
        var current = new StringBuilder();
        var quoted = false;

        for (var i = 0; i < command.Length; i++)
        {
            var c = command[i];
            if (c == '"')
            {
                quoted = !quoted;
                continue;
            }

            if (char.IsWhiteSpace(c) && !quoted)
            {
                if (current.Length > 0)
                {
                    result.Add(current.ToString());
                    current.Clear();
                }
                continue;
            }

            current.Append(c);
        }

        if (current.Length > 0)
            result.Add(current.ToString());

        if (result.Count > 1 && !command.TrimStart().StartsWith('"'))
        {
            var joined = result[0];
            for (var i = 1; i < result.Count; i++)
            {
                if (HasLaunchExtension(joined))
                    break;

                joined = $"{joined} {result[i]}";
                result.RemoveAt(i);
                i--;
            }
            result[0] = joined;
        }

        return result;
    }

    private static string ExtractFirstArgument(string command)
    {
        var trimmed = command.Trim();
        if (trimmed.StartsWith('"'))
        {
            var end = trimmed.IndexOf('"', 1);
            return end > 1 ? trimmed[1..end] : "";
        }

        var lower = trimmed.ToLowerInvariant();
        foreach (var extension in new[] { ".exe", ".com", ".bat", ".cmd", ".ps1", ".vbs", ".js", ".dll" })
        {
            var end = lower.IndexOf(extension, StringComparison.Ordinal);
            if (end >= 0)
                return trimmed[..(end + extension.Length)];
        }

        var space = trimmed.IndexOf(' ');
        return space < 0 ? trimmed : trimmed[..space];
    }

    private static bool HasLaunchExtension(string path)
    {
        var extension = Path.GetExtension(TrimCommandPunctuation(path));
        return extension.Equals(".exe", StringComparison.OrdinalIgnoreCase)
            || extension.Equals(".com", StringComparison.OrdinalIgnoreCase)
            || extension.Equals(".bat", StringComparison.OrdinalIgnoreCase)
            || extension.Equals(".cmd", StringComparison.OrdinalIgnoreCase)
            || extension.Equals(".ps1", StringComparison.OrdinalIgnoreCase)
            || extension.Equals(".vbs", StringComparison.OrdinalIgnoreCase)
            || extension.Equals(".js", StringComparison.OrdinalIgnoreCase)
            || extension.Equals(".dll", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsIndirectHost(string executable) =>
        executable.Equals("cmd.exe", StringComparison.OrdinalIgnoreCase)
        || executable.Equals("cmd", StringComparison.OrdinalIgnoreCase)
        || executable.Equals("msiexec.exe", StringComparison.OrdinalIgnoreCase)
        || executable.Equals("msiexec", StringComparison.OrdinalIgnoreCase)
        || executable.Equals("explorer.exe", StringComparison.OrdinalIgnoreCase)
        || executable.Equals("explorer", StringComparison.OrdinalIgnoreCase)
        || executable.Equals("regsvr32.exe", StringComparison.OrdinalIgnoreCase)
        || executable.Equals("regsvr32", StringComparison.OrdinalIgnoreCase);

    private static string TrimCommandPunctuation(string value) => value.Trim().Trim('"').TrimEnd(',', ';');

    private static bool HasUnexpandedVariable(string path) => path.Contains('%', StringComparison.Ordinal);

    private static bool IsOnReadyFixedDrive(string path)
    {
        try
        {
            var root = Path.GetPathRoot(path);
            if (string.IsNullOrWhiteSpace(root))
                return false;

            var drive = new DriveInfo(root);
            return drive.IsReady && drive.DriveType == DriveType.Fixed;
        }
        catch
        {
            return false;
        }
    }

    private static bool IsProtectedPath(string path)
    {
        var protectedRoots = new[]
        {
            Environment.GetFolderPath(Environment.SpecialFolder.Windows),
            Environment.GetFolderPath(Environment.SpecialFolder.System),
            Environment.GetFolderPath(Environment.SpecialFolder.SystemX86),
            Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "Microsoft",
                "WindowsApps"
            ),
        };

        return protectedRoots.Where(p => !string.IsNullOrWhiteSpace(p)).Any(p => IsWithin(path, p));
    }

    private static bool IsSharedInstallRoot(string path)
    {
        var roots = new[]
        {
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
            Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        };

        return roots.Where(p => !string.IsNullOrWhiteSpace(p)).Any(p => PathsEqual(path, p));
    }

    private static bool IsWithin(string path, string directory)
    {
        try
        {
            var fullPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
            var fullDirectory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
            return fullPath.Equals(fullDirectory, StringComparison.OrdinalIgnoreCase)
                || fullPath.StartsWith(fullDirectory + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    private static bool PathsEqual(string first, string second)
    {
        try
        {
            return Path.TrimEndingDirectorySeparator(Path.GetFullPath(first))
                .Equals(
                    Path.TrimEndingDirectorySeparator(Path.GetFullPath(second)),
                    StringComparison.OrdinalIgnoreCase
                );
        }
        catch
        {
            return false;
        }
    }

    private static IReadOnlyCollection<string> ReadActiveInstallLocations(List<string> errors)
    {
        var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        const string uninstall = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall";

        foreach (var hive in new[] { RegistryHive.CurrentUser, RegistryHive.LocalMachine })
        foreach (var view in RegistryViews(hive))
        {
            try
            {
                using var baseKey = RegistryKey.OpenBaseKey(hive, view);
                using var root = baseKey.OpenSubKey(uninstall, false);
                if (root is null)
                    continue;

                foreach (var subName in root.GetSubKeyNames())
                {
                    try
                    {
                        using var key = root.OpenSubKey(subName, false);
                        if (key is null)
                        {
                            errors.Add($"{HiveLabel(hive)}\\{uninstall}\\{subName}: key could not be read.");
                            continue;
                        }

                        var location =
                            key.GetValue("InstallLocation", null, RegistryValueOptions.DoNotExpandEnvironmentNames)
                            as string;
                        AddInstallDirectory(result, location);
                        AddInstallFileDirectory(result, key.GetValue("DisplayIcon") as string);
                        AddInstallFileDirectory(result, key.GetValue("UninstallString") as string);
                        AddInstallFileDirectory(result, key.GetValue("QuietUninstallString") as string);
                        AddInstallFileDirectory(result, key.GetValue("ModifyPath") as string);
                    }
                    catch (Exception e)
                    {
                        errors.Add($"{HiveLabel(hive)}\\{uninstall}\\{subName}: {e.Message}");
                    }
                }
            }
            catch (Exception e)
            {
                errors.Add($"{HiveLabel(hive)}\\{uninstall}: {e.Message}");
            }
        }

        return result;
    }

    private static void AddInstallDirectory(HashSet<string> locations, string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return;

        var expanded = Environment.ExpandEnvironmentVariables(value.Trim().Trim('"'));
        if (Directory.Exists(expanded))
            locations.Add(Path.GetFullPath(expanded));
    }

    private static void AddInstallFileDirectory(HashSet<string> locations, string? value)
    {
        if (!TryGetDirectTarget(value, out var target) || !File.Exists(target))
            return;

        var directory = Path.GetDirectoryName(target);
        if (!string.IsNullOrWhiteSpace(directory))
            locations.Add(Path.GetFullPath(directory));
    }

    private static RegistryBackupEntry Capture(RegistryCleanupFinding finding)
    {
        using var baseKey = RegistryKey.OpenBaseKey(finding.Hive, finding.View);
        if (finding.ItemKind == RegistryCleanupItemKind.Key)
        {
            using var key =
                baseKey.OpenSubKey(finding.SubKeyPath, false)
                ?? throw new InvalidOperationException("Registry key disappeared before backup.");
            return new RegistryBackupEntry
            {
                Hive = finding.Hive,
                View = finding.View,
                SubKeyPath = finding.SubKeyPath,
                ItemKind = finding.ItemKind,
                Key = CaptureKey(key),
            };
        }

        using var parent =
            baseKey.OpenSubKey(finding.SubKeyPath, false)
            ?? throw new InvalidOperationException("Registry key disappeared before backup.");
        if (finding.ValueName is null || !SafeValueNames(parent).Contains(finding.ValueName, StringComparer.Ordinal))
            throw new InvalidOperationException("Registry value disappeared before backup.");

        return new RegistryBackupEntry
        {
            Hive = finding.Hive,
            View = finding.View,
            SubKeyPath = finding.SubKeyPath,
            ValueName = finding.ValueName,
            ItemKind = finding.ItemKind,
            Value = CaptureValue(parent, finding.ValueName),
        };
    }

    private static RegistryBackupKey CaptureKey(RegistryKey key)
    {
        var result = new RegistryBackupKey();
        foreach (var valueName in SafeValueNames(key))
            result.Values.Add(new RegistryBackupNamedValue { Name = valueName, Value = CaptureValue(key, valueName) });

        foreach (var subName in SafeSubKeyNames(key))
        {
            using var subKey =
                key.OpenSubKey(subName, false) ?? throw new InvalidOperationException($"Couldn't read {subName}.");
            result.SubKeys.Add(new RegistryBackupSubKey { Name = subName, Key = CaptureKey(subKey) });
        }

        return result;
    }

    private static RegistryBackupValue CaptureValue(RegistryKey key, string valueName)
    {
        var kind = key.GetValueKind(valueName);
        var value = key.GetValue(valueName, null, RegistryValueOptions.DoNotExpandEnvironmentNames);
        if (value is null)
            throw new InvalidOperationException($"Couldn't read registry value {valueName}.");

        return kind switch
        {
            RegistryValueKind.String or RegistryValueKind.ExpandString => new RegistryBackupValue
            {
                Kind = kind,
                StringValue = (string)value,
            },
            RegistryValueKind.DWord => new RegistryBackupValue { Kind = kind, IntegerValue = (int)value },
            RegistryValueKind.QWord => new RegistryBackupValue { Kind = kind, IntegerValue = (long)value },
            RegistryValueKind.MultiString => new RegistryBackupValue { Kind = kind, StringValues = (string[])value },
            RegistryValueKind.Binary or RegistryValueKind.None => new RegistryBackupValue
            {
                Kind = kind,
                BinaryBase64 = Convert.ToBase64String((byte[])value),
            },
            _ => throw new InvalidOperationException($"Unsupported registry value kind: {kind}."),
        };
    }

    private static string SaveBackup(List<RegistryBackupEntry> entries)
    {
        Directory.CreateDirectory(BackupDirectory);
        var backup = new RegistryBackupDocument
        {
            Version = 1,
            CreatedAtUtc = DateTime.UtcNow,
            MachineName = Environment.MachineName,
            UserName = Environment.UserName,
            Entries = entries,
        };
        var fileName = $"registry-backup-{DateTime.UtcNow:yyyyMMdd-HHmmss-fff}-{Guid.NewGuid():N}.json";
        var path = Path.Combine(BackupDirectory, fileName);
        var temporaryPath = path + ".tmp";

        try
        {
            File.WriteAllText(temporaryPath, JsonSerializer.Serialize(backup, JsonOptions), new UTF8Encoding(false));
            var validated = LoadBackup(temporaryPath);
            if (validated.Version != backup.Version || validated.Entries.Count != backup.Entries.Count)
                throw new InvalidDataException("Backup verification failed.");
            File.Move(temporaryPath, path);
        }
        finally
        {
            if (File.Exists(temporaryPath))
                File.Delete(temporaryPath);
        }

        return path;
    }

    private static RegistryBackupDocument LoadBackup(string path)
    {
        var json = File.ReadAllText(path, Encoding.UTF8);
        var backup =
            JsonSerializer.Deserialize<RegistryBackupDocument>(json, JsonOptions)
            ?? throw new InvalidDataException("Backup file is empty or invalid.");
        ValidateBackup(backup);
        return backup;
    }

    private static void ValidateBackup(RegistryBackupDocument backup)
    {
        if (
            backup.Version != 1
            || string.IsNullOrWhiteSpace(backup.MachineName)
            || string.IsNullOrWhiteSpace(backup.UserName)
            || backup.Entries.Count is < 1 or > 10000
        )
            throw new InvalidDataException("Backup metadata is invalid.");

        foreach (var entry in backup.Entries)
        {
            if (entry.Hive is not RegistryHive.CurrentUser and not RegistryHive.LocalMachine)
                throw new InvalidDataException("Backup contains an unsupported registry hive.");

            if (entry.View is not RegistryView.Registry32 and not RegistryView.Registry64)
                throw new InvalidDataException("Backup contains an unsupported registry view.");

            if (entry.ItemKind == RegistryCleanupItemKind.Key)
            {
                var prefix = AppPaths + "\\";
                var name = entry.SubKeyPath.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
                    ? entry.SubKeyPath[prefix.Length..]
                    : "";
                if (
                    string.IsNullOrWhiteSpace(name)
                    || name.Contains('\\')
                    || entry.ValueName is not null
                    || entry.Key is null
                    || entry.Value is not null
                )
                    throw new InvalidDataException("Backup contains an invalid application path key.");

                ValidateBackupKey(entry.Key);
                continue;
            }

            if (
                entry.ItemKind != RegistryCleanupItemKind.Value
                || entry.SubKeyPath is not Run and not RunOnce
                || entry.ValueName is null
                || entry.Value is null
                || entry.Key is not null
            )
                throw new InvalidDataException("Backup contains an invalid startup value.");

            ValidateBackupValue(entry.Value);
        }
    }

    private static void ValidateBackupKey(RegistryBackupKey key)
    {
        foreach (var value in key.Values)
        {
            if (value.Name.Contains('\\'))
                throw new InvalidDataException("Backup contains an invalid value name.");
            ValidateBackupValue(value.Value);
        }

        foreach (var sub in key.SubKeys)
        {
            if (string.IsNullOrWhiteSpace(sub.Name) || sub.Name.Contains('\\'))
                throw new InvalidDataException("Backup contains an invalid subkey name.");
            ValidateBackupKey(sub.Key);
        }
    }

    private static void ValidateBackupValue(RegistryBackupValue value)
    {
        switch (value.Kind)
        {
            case RegistryValueKind.String:
            case RegistryValueKind.ExpandString:
                if (value.StringValue is null)
                    throw new InvalidDataException("Backup string value is invalid.");
                break;
            case RegistryValueKind.DWord:
                if (value.IntegerValue is null or < int.MinValue or > int.MaxValue)
                    throw new InvalidDataException("Backup DWORD value is invalid.");
                break;
            case RegistryValueKind.QWord:
                if (value.IntegerValue is null)
                    throw new InvalidDataException("Backup QWORD value is invalid.");
                break;
            case RegistryValueKind.MultiString:
                if (value.StringValues is null)
                    throw new InvalidDataException("Backup multi-string value is invalid.");
                break;
            case RegistryValueKind.Binary:
            case RegistryValueKind.None:
                try
                {
                    Convert.FromBase64String(value.BinaryBase64 ?? "");
                }
                catch (FormatException e)
                {
                    throw new InvalidDataException("Backup binary value is invalid.", e);
                }
                break;
            default:
                throw new InvalidDataException("Backup contains an unsupported value kind.");
        }
    }

    private static bool BackupEntriesEqual(RegistryBackupEntry first, RegistryBackupEntry second) =>
        JsonSerializer.Serialize(first, JsonOptions) == JsonSerializer.Serialize(second, JsonOptions);

    private static void Delete(RegistryCleanupFinding finding)
    {
        using var baseKey = RegistryKey.OpenBaseKey(finding.Hive, finding.View);
        if (finding.ItemKind == RegistryCleanupItemKind.Key)
        {
            baseKey.DeleteSubKeyTree(finding.SubKeyPath, true);
            return;
        }

        using var key =
            baseKey.OpenSubKey(finding.SubKeyPath, true)
            ?? throw new InvalidOperationException("Registry key no longer exists.");
        key.DeleteValue(finding.ValueName ?? "", true);
    }

    private static bool TargetExists(RegistryBackupEntry entry)
    {
        using var baseKey = RegistryKey.OpenBaseKey(entry.Hive, entry.View);
        using var key = baseKey.OpenSubKey(entry.SubKeyPath, false);
        if (entry.ItemKind == RegistryCleanupItemKind.Key)
            return key is not null;

        return key is not null && SafeValueNames(key).Contains(entry.ValueName ?? "", StringComparer.OrdinalIgnoreCase);
    }

    private static void Restore(RegistryBackupEntry entry)
    {
        using var baseKey = RegistryKey.OpenBaseKey(entry.Hive, entry.View);
        using var key = baseKey.CreateSubKey(entry.SubKeyPath, true);
        if (entry.ItemKind == RegistryCleanupItemKind.Key)
        {
            RestoreKey(key, entry.Key ?? throw new InvalidDataException("Backup key data is missing."));
            return;
        }

        RestoreValue(
            key,
            entry.ValueName ?? "",
            entry.Value ?? throw new InvalidDataException("Backup value data is missing.")
        );
    }

    private static void RestoreKey(RegistryKey key, RegistryBackupKey backup)
    {
        foreach (var value in backup.Values)
            RestoreValue(key, value.Name, value.Value);

        foreach (var sub in backup.SubKeys)
        {
            using var subKey = key.CreateSubKey(sub.Name, true);
            RestoreKey(subKey, sub.Key);
        }
    }

    private static void RestoreValue(RegistryKey key, string name, RegistryBackupValue backup)
    {
        object value = backup.Kind switch
        {
            RegistryValueKind.String or RegistryValueKind.ExpandString => backup.StringValue ?? "",
            RegistryValueKind.DWord => (int)(backup.IntegerValue ?? 0),
            RegistryValueKind.QWord => backup.IntegerValue ?? 0,
            RegistryValueKind.MultiString => backup.StringValues ?? Array.Empty<string>(),
            RegistryValueKind.Binary or RegistryValueKind.None => Convert.FromBase64String(backup.BinaryBase64 ?? ""),
            _ => throw new InvalidDataException($"Unsupported registry value kind: {backup.Kind}."),
        };
        key.SetValue(name, value, backup.Kind);
    }

    private static string Describe(RegistryBackupEntry entry)
    {
        var suffix = entry.ItemKind == RegistryCleanupItemKind.Value ? $" · {entry.ValueName}" : "";
        return $"{HiveLabel(entry.Hive)}\\{entry.SubKeyPath}{suffix}";
    }

    private static string CreateId(
        RegistryHive hive,
        RegistryView view,
        string subKeyPath,
        string? valueName,
        RegistryCleanupItemKind itemKind
    ) => $"{hive}|{view}|{itemKind}|{subKeyPath}|{valueName}";

    private static RegistryView[] RegistryViews(RegistryHive hive)
    {
        if (!Environment.Is64BitOperatingSystem)
            return new[] { RegistryView.Registry32 };

        return hive == RegistryHive.CurrentUser
            ? new[] { RegistryView.Registry64 }
            : new[] { RegistryView.Registry64, RegistryView.Registry32 };
    }

    private static bool IsBackupForCurrentUser(RegistryBackupDocument backup) =>
        backup.Version == 1
        && string.Equals(backup.MachineName, Environment.MachineName, StringComparison.OrdinalIgnoreCase)
        && string.Equals(backup.UserName, Environment.UserName, StringComparison.OrdinalIgnoreCase);

    private static string[] SafeSubKeyNames(RegistryKey key)
    {
        try
        {
            return key.GetSubKeyNames();
        }
        catch
        {
            return Array.Empty<string>();
        }
    }

    private static string[] SafeValueNames(RegistryKey key)
    {
        try
        {
            return key.GetValueNames();
        }
        catch
        {
            return Array.Empty<string>();
        }
    }

    private static string HiveLabel(RegistryHive hive) => hive == RegistryHive.CurrentUser ? "HKCU" : "HKLM";

    private static DateTime GetLastWriteTimeUtc(RegistryKey key)
    {
        uint classLength = 0;
        var result = RegQueryInfoKey(
            key.Handle,
            null,
            ref classLength,
            IntPtr.Zero,
            out _,
            out _,
            out _,
            out _,
            out _,
            out _,
            out _,
            out var fileTime
        );

        if (result != 0)
            return DateTime.UtcNow;

        try
        {
            return DateTime.FromFileTimeUtc(fileTime);
        }
        catch
        {
            return DateTime.UtcNow;
        }
    }

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, EntryPoint = "RegQueryInfoKeyW")]
    private static extern int RegQueryInfoKey(
        SafeRegistryHandle key,
        StringBuilder? keyClass,
        ref uint classLength,
        IntPtr reserved,
        out uint subKeyCount,
        out uint maxSubKeyLength,
        out uint maxClassLength,
        out uint valueCount,
        out uint maxValueNameLength,
        out uint maxValueLength,
        out uint securityDescriptorLength,
        out long lastWriteTime
    );

    private sealed class RegistryBackupDocument
    {
        public int Version { get; set; }
        public DateTime CreatedAtUtc { get; set; }
        public string MachineName { get; set; } = "";
        public string UserName { get; set; } = "";
        public List<RegistryBackupEntry> Entries { get; set; } = new();
    }

    private sealed class RegistryBackupEntry
    {
        public RegistryHive Hive { get; set; }
        public RegistryView View { get; set; }
        public string SubKeyPath { get; set; } = "";
        public string? ValueName { get; set; }
        public RegistryCleanupItemKind ItemKind { get; set; }
        public RegistryBackupKey? Key { get; set; }
        public RegistryBackupValue? Value { get; set; }
    }

    private sealed class RegistryBackupKey
    {
        public List<RegistryBackupNamedValue> Values { get; set; } = new();
        public List<RegistryBackupSubKey> SubKeys { get; set; } = new();
    }

    private sealed class RegistryBackupNamedValue
    {
        public string Name { get; set; } = "";
        public RegistryBackupValue Value { get; set; } = new();
    }

    private sealed class RegistryBackupSubKey
    {
        public string Name { get; set; } = "";
        public RegistryBackupKey Key { get; set; } = new();
    }

    private sealed class RegistryBackupValue
    {
        public RegistryValueKind Kind { get; set; }
        public string? StringValue { get; set; }
        public long? IntegerValue { get; set; }
        public string[]? StringValues { get; set; }
        public string? BinaryBase64 { get; set; }
    }
}
