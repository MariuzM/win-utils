using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text;
using Microsoft.Win32;

namespace WinUtils.Services;

/// <summary>
/// Shuts down the NVIDIA App background stack — the CEF overlay that stays resident for Alt+Z, the
/// NvContainer plugin hosts behind the app, and the FrameView telemetry SDK. None of it participates
/// in rendering: the kernel driver (nvlddmkm), the HD audio driver and the virtual audio device are
/// never touched, so games and displays keep working exactly as before.
///
/// The display driver container is what backs the NVIDIA Control Panel and NvDLISR, so it is left
/// alone unless <see cref="IncludeDisplayContainer"/> is set. Every service's original start value is
/// recorded before it is changed, and every task this disabled is remembered by name, so
/// <see cref="Restore"/> can put the machine back without guessing at defaults.
/// </summary>
public sealed class NvidiaOptimizer
{
    private const string ServicesRoot = @"SYSTEM\CurrentControlSet\Services";
    private const string BackupRoot = @"SOFTWARE\WinUtils\NvidiaBackup";
    private const string TaskBackupValue = "DisabledTasks";
    private const int StartDisabled = 4;
    private const int StartAutomatic = 2;

    private sealed class Rule
    {
        public string Category = "";
        public string Title = "";
        public Func<(CheckState State, string Detail)> Evaluate = () => (CheckState.NotApplicable, "");
        public Action Remediate = () => { };
    }

    /// <summary>Services that exist only to serve the NVIDIA App, the overlay and FrameView.</summary>
    private static readonly (string Service, string Title, string Category)[] AppServices =
    {
        ("NvContainerLocalSystem", "NVIDIA App backend container", "NVIDIA App"),
        ("NvTelemetryContainer", "NVIDIA telemetry container", "Telemetry"),
        ("FvSvc", "FrameView SDK service", "FrameView"),
        ("FvKMDSvc", "FrameView kernel driver", "FrameView"),
    };

    private const string DisplayService = "NVDisplay.ContainerLocalSystem";
    private const string DisplayProcess = "NVDisplay.Container";

    private static readonly string[] AppProcesses =
    {
        "NVIDIA Overlay",
        "NVIDIA App",
        "NVIDIA Share",
        "NVIDIA Web Helper",
        "nvcontainer",
        "nvsphelper64",
        "NvTelemetryContainer",
        "FvContainer",
        "FvContainer.System",
        "nvfvsdksvc_x64",
        "nvrla",
    };

    /// <summary>
    /// Also disables the display driver container. The NVIDIA Control Panel and NvDLISR stop working
    /// until this is restored; the driver itself keeps rendering.
    /// </summary>
    public bool IncludeDisplayContainer { get; set; }

    public static bool IsInstalled()
    {
        foreach (var s in AppServices)
        {
            using var key = Registry.LocalMachine.OpenSubKey($@"{ServicesRoot}\{s.Service}", false);
            if (key is not null)
                return true;
        }

        using var display = Registry.LocalMachine.OpenSubKey($@"{ServicesRoot}\{DisplayService}", false);
        return display is not null;
    }

    public List<RemediationCheck> Scan()
    {
        var results = new List<RemediationCheck>();
        foreach (var rule in BuildRules())
        {
            CheckState state;
            string detail;
            try
            {
                (state, detail) = rule.Evaluate();
            }
            catch (Exception e)
            {
                state = CheckState.Error;
                detail = e.Message;
            }

            results.Add(
                new RemediationCheck
                {
                    Category = rule.Category,
                    Title = rule.Title,
                    State = state,
                    Detail = detail,
                }
            );
        }
        return results;
    }

    public void Apply()
    {
        foreach (var rule in BuildRules())
        {
            CheckState state;
            try
            {
                (state, _) = rule.Evaluate();
            }
            catch
            {
                continue;
            }

            if (state != CheckState.NeedsChange)
                continue;

            try
            {
                rule.Remediate();
            }
            catch
            {
            }
        }
    }

    /// <summary>Puts every service start value and scheduled task back the way it was found.</summary>
    public void Restore()
    {
        using (var backup = Registry.LocalMachine.OpenSubKey(BackupRoot, false))
        {
            if (backup is null)
                return;

            foreach (var name in backup.GetValueNames())
            {
                if (name == TaskBackupValue)
                    continue;
                if (backup.GetValue(name) is not int start)
                    continue;

                try
                {
                    using var key = Registry.LocalMachine.OpenSubKey($@"{ServicesRoot}\{name}", true);
                    key?.SetValue("Start", start, RegistryValueKind.DWord);
                }
                catch
                {
                    continue;
                }

                // Manual and on-demand services come back by themselves the next time something asks
                // for them; only the ones Windows used to start at boot need a push.
                if (start == StartAutomatic)
                    RunSc($"start {name}");
            }

            if (backup.GetValue(TaskBackupValue) is string[] tasks)
            {
                foreach (var task in tasks)
                {
                    try
                    {
                        RunSchTasks($"/Change /TN \"{task}\" /ENABLE");
                    }
                    catch
                    {
                    }
                }
            }
        }

        try
        {
            Registry.LocalMachine.DeleteSubKeyTree(BackupRoot, false);
        }
        catch
        {
        }
    }

    public static bool HasBackup()
    {
        using var key = Registry.LocalMachine.OpenSubKey(BackupRoot, false);
        return key is not null && key.GetValueNames().Length > 0;
    }

    /// <summary>Every NVIDIA background process currently running, including the display container.</summary>
    public static List<ProcessSummary> ScanProcesses()
    {
        var wanted = AppProcesses.Append(DisplayProcess).ToHashSet(StringComparer.OrdinalIgnoreCase);

        return Process
            .GetProcesses()
            .Where(p => wanted.Contains(p.ProcessName))
            .GroupBy(p => p.ProcessName, StringComparer.OrdinalIgnoreCase)
            .Select(g => new ProcessSummary
            {
                Name = g.Key,
                Count = g.Count(),
                Memory = FormatSize(SumWorkingSet(g)),
            })
            .OrderByDescending(p => p.Count)
            .ThenBy(p => p.Name)
            .ToList();
    }

    private List<Rule> BuildRules()
    {
        var rules = new List<Rule>();

        foreach (var s in AppServices)
        {
            var service = s.Service;
            rules.Add(
                new Rule
                {
                    Category = s.Category,
                    Title = s.Title,
                    Evaluate = () => EvaluateService(service),
                    Remediate = () => DisableService(service),
                }
            );
        }

        if (IncludeDisplayContainer)
        {
            rules.Add(
                new Rule
                {
                    Category = "Driver",
                    Title = "Display driver container",
                    Evaluate = () => EvaluateService(DisplayService),
                    Remediate = () => DisableService(DisplayService),
                }
            );
        }

        rules.Add(
            new Rule
            {
                Category = "Updates",
                Title = "NVIDIA scheduled tasks",
                Evaluate = () =>
                {
                    var enabled = NvidiaTasks().Where(t => t.Enabled).Select(t => t.Name).ToList();
                    return enabled.Count == 0
                        ? (CheckState.Compliant, "No enabled NVIDIA tasks")
                        : (CheckState.NeedsChange, string.Join(", ", enabled.Select(LeafName)));
                },
                Remediate = DisableNvidiaTasks,
            }
        );

        // Last: the services above are what respawn these, so stop them first and this becomes a
        // mop-up of whatever is still resident from before the change.
        rules.Add(
            new Rule
            {
                Category = "Processes",
                Title = "NVIDIA background processes",
                Evaluate = () =>
                {
                    var (count, bytes) = SurveyProcesses();
                    return count == 0
                        ? (CheckState.Compliant, "Nothing running")
                        : (CheckState.NeedsChange, $"{count} running, using {FormatSize(bytes)}");
                },
                Remediate = KillProcesses,
            }
        );

        return rules;
    }

    private static (CheckState State, string Detail) EvaluateService(string service)
    {
        using var key = Registry.LocalMachine.OpenSubKey($@"{ServicesRoot}\{service}", false);
        if (key is null)
            return (CheckState.NotApplicable, $"Not installed — {service}");

        var start = key.GetValue("Start") as int?;
        if (start == StartDisabled)
            return (CheckState.Compliant, $"Disabled — {service}");

        var mode = start switch
        {
            0 => "Boot",
            1 => "System",
            StartAutomatic => "Automatic",
            3 => "Manual",
            _ => "Enabled",
        };
        return (CheckState.NeedsChange, $"{mode} — {service}");
    }

    private static void DisableService(string service)
    {
        using (var key = Registry.LocalMachine.OpenSubKey($@"{ServicesRoot}\{service}", true))
        {
            if (key is null)
                return;

            if (key.GetValue("Start") is int start && start != StartDisabled)
                RememberStart(service, start);

            key.SetValue("Start", StartDisabled, RegistryValueKind.DWord);
        }

        RunSc($"stop {service}");
    }

    /// <summary>
    /// Records the start value only the first time, so applying twice can't overwrite the real
    /// original with the disabled value we just wrote.
    /// </summary>
    private static void RememberStart(string service, int start)
    {
        using var key = Registry.LocalMachine.CreateSubKey(BackupRoot, true);
        if (key.GetValue(service) is null)
            key.SetValue(service, start, RegistryValueKind.DWord);
    }

    private static void RememberTasks(IEnumerable<string> tasks)
    {
        using var key = Registry.LocalMachine.CreateSubKey(BackupRoot, true);
        var existing = key.GetValue(TaskBackupValue) as string[] ?? Array.Empty<string>();
        var merged = existing.Union(tasks, StringComparer.OrdinalIgnoreCase).ToArray();
        key.SetValue(TaskBackupValue, merged, RegistryValueKind.MultiString);
    }

    private static void DisableNvidiaTasks()
    {
        var disabled = new List<string>();
        foreach (var task in NvidiaTasks().Where(t => t.Enabled))
        {
            try
            {
                RunSchTasks($"/Change /TN \"{task.Name}\" /DISABLE");
                disabled.Add(task.Name);
            }
            catch
            {
            }
        }

        if (disabled.Count > 0)
            RememberTasks(disabled);
    }

    /// <summary>
    /// Reads task state through PowerShell rather than schtasks CSV: the State enum names are stable
    /// across display languages, where the schtasks Status column is localized.
    /// </summary>
    private static List<(string Name, bool Enabled)> NvidiaTasks()
    {
        var output = RunPowerShell(
            "Get-ScheduledTask | ForEach-Object { \"$($_.State)`t$($_.TaskPath)$($_.TaskName)\" }"
        );

        var tasks = new List<(string, bool)>();
        foreach (var line in output.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var parts = line.Trim().Split('\t');
            if (parts.Length != 2)
                continue;

            var name = parts[1].Trim();
            if (name.Length == 0 || !IsNvidiaTask(name))
                continue;

            tasks.Add((name, !parts[0].Trim().Equals("Disabled", StringComparison.OrdinalIgnoreCase)));
        }

        return tasks;
    }

    private static bool IsNvidiaTask(string fullName)
    {
        var leaf = LeafName(fullName);
        string[] prefixes = { "NVIDIA", "NvTm", "NvProfile", "NvBackend", "NvNode", "NvDisplay" };
        return prefixes.Any(p => leaf.StartsWith(p, StringComparison.OrdinalIgnoreCase));
    }

    private static string LeafName(string fullName) => fullName[(fullName.LastIndexOf('\\') + 1)..];

    private IEnumerable<string> TargetProcesses() =>
        IncludeDisplayContainer ? AppProcesses.Append(DisplayProcess) : AppProcesses;

    private (int Count, long Bytes) SurveyProcesses()
    {
        var count = 0;
        long bytes = 0;

        foreach (var name in TargetProcesses())
        {
            foreach (var p in Process.GetProcessesByName(name))
            {
                using (p)
                {
                    count++;
                    try
                    {
                        bytes += p.WorkingSet64;
                    }
                    catch
                    {
                    }
                }
            }
        }

        return (count, bytes);
    }

    private void KillProcesses()
    {
        foreach (var name in TargetProcesses())
        {
            foreach (var p in Process.GetProcessesByName(name))
            {
                using (p)
                {
                    try
                    {
                        p.Kill();
                        p.WaitForExit(5000);
                    }
                    catch
                    {
                    }
                }
            }
        }
    }

    private static long SumWorkingSet(IEnumerable<Process> processes)
    {
        long bytes = 0;
        foreach (var p in processes)
        {
            try
            {
                bytes += p.WorkingSet64;
            }
            catch
            {
            }
        }
        return bytes;
    }

    private static void RunSc(string arguments) => Run("sc.exe", arguments, 15000);

    private static void RunSchTasks(string arguments) => Run("schtasks.exe", arguments, 15000);

    private static void Run(string fileName, string arguments, int waitMs)
    {
        var info = new ProcessStartInfo
        {
            FileName = fileName,
            Arguments = arguments,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };

        using var p = Process.Start(info);
        p?.WaitForExit(waitMs);
    }

    private static string RunPowerShell(string script, int waitMs = 60000)
    {
        var encoded = Convert.ToBase64String(Encoding.Unicode.GetBytes(script));
        var info = new ProcessStartInfo
        {
            FileName = "powershell.exe",
            Arguments = "-NoProfile -NonInteractive -ExecutionPolicy Bypass -EncodedCommand " + encoded,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };

        using var p = Process.Start(info);
        if (p is null)
            return "";

        var output = p.StandardOutput.ReadToEnd();
        p.WaitForExit(waitMs);
        return output;
    }

    private static string FormatSize(long bytes)
    {
        string[] units = { "B", "KB", "MB", "GB" };
        double size = bytes;
        var i = 0;
        while (size >= 1024 && i < units.Length - 1)
        {
            size /= 1024;
            i++;
        }
        return $"{size:0.#} {units[i]}";
    }
}
