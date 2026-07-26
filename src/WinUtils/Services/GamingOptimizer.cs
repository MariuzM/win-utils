using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text;
using Microsoft.Win32;

namespace WinUtils.Services;

public sealed class ProcessSummary
{
    public string Name { get; init; } = "";
    public int Count { get; init; }
    public string Instances => Count > 1 ? $"×{Count}" : "";
    public string Memory { get; init; } = "";
}

public sealed class GamingOptimizer
{
    private const string ServicesRoot = @"SYSTEM\CurrentControlSet\Services";
    private const string DshPolicy = @"SOFTWARE\Policies\Microsoft\Dsh";
    private const string ExplorerAdvanced = @"Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced";
    private const string WidgetsPackage = "MicrosoftWindows.Client.WebExperience";
    private const string CrossDeviceResume = @"Software\Microsoft\Windows\CurrentVersion\CrossDeviceResume\Configuration";

    private sealed class Rule
    {
        public string Category = "";
        public string Title = "";
        public Func<(CheckState State, string Detail)> Evaluate = () => (CheckState.NotApplicable, "");
        public Action Remediate = () => { };
    }

    private static readonly (string Service, string Title, string Category)[] Services =
    {
        ("DiagTrack", "Connected User Experiences and Telemetry", "Telemetry"),
        ("dmwappushservice", "Device Management WAP Push", "Telemetry"),
        ("WerSvc", "Windows Error Reporting", "Telemetry"),
        ("whesvc", "Windows Health and Optimized Experiences", "Telemetry"),
        ("Spooler", "Print Spooler", "Printing"),
        ("Fax", "Fax", "Printing"),
        ("MapsBroker", "Downloaded Maps Manager", "Bloat"),
        ("RetailDemo", "Retail Demo Service", "Bloat"),
        ("WMPNetworkSvc", "Windows Media Player Network Sharing", "Bloat"),
        ("RemoteRegistry", "Remote Registry", "Security"),
        ("SysMain", "SysMain (Superfetch)", "Performance"),
    };

    /// <summary>
    /// Peripheral-suite services that keep running long after the hardware is gone — a very common
    /// leftover on a machine that has cycled through mice and headsets. Each is only a finding when
    /// no device from that vendor is actually plugged in, so a live peripheral is never touched.
    /// </summary>
    private static readonly (string Service, string Title, string Vendor, string VendorId)[] VendorServices =
    {
        ("Razer Game Manager Service 3", "Razer Game Manager", "Razer", "VID_1532"),
        ("Razer Synapse Service", "Razer Synapse", "Razer", "VID_1532"),
        ("Razer Central Service", "Razer Central", "Razer", "VID_1532"),
        ("CorsairService", "Corsair iCUE service", "Corsair", "VID_1B1C"),
        ("SteelSeriesEngineService", "SteelSeries Engine", "SteelSeries", "VID_1038"),
    };

    /// <summary>
    /// Vendor auto-updaters, demoted to on-demand rather than disabled: the companion app still
    /// works and can still start them, they just stop booting with Windows to sit idle.
    /// </summary>
    private static readonly (string Service, string Title)[] UpdaterServices =
    {
        ("LGHUBUpdaterService", "Logitech G HUB updater"),
    };

    private readonly List<Rule> _rules;

    /// <summary>Vendor IDs of devices currently attached, refreshed at the start of each scan.</summary>
    private HashSet<string>? _presentVendorIds;

    public GamingOptimizer()
    {
        _rules = BuildRules();
    }

    public List<RemediationCheck> Scan()
    {
        _presentVendorIds = null;
        var results = new List<RemediationCheck>();
        foreach (var rule in _rules)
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
        _presentVendorIds = null;
        foreach (var rule in _rules)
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

    public List<ProcessSummary> ScanProcesses()
    {
        return Process
            .GetProcesses()
            .GroupBy(p => p.ProcessName)
            .Select(g =>
            {
                long bytes = 0;
                foreach (var p in g)
                {
                    try
                    {
                        bytes += p.WorkingSet64;
                    }
                    catch
                    {
                    }
                }

                return new ProcessSummary
                {
                    Name = g.Key,
                    Count = g.Count(),
                    Memory = FormatSize(bytes),
                };
            })
            .OrderByDescending(p => p.Count)
            .ThenBy(p => p.Name)
            .ToList();
    }

    private List<Rule> BuildRules()
    {
        var rules = new List<Rule>();

        foreach (var s in Services)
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

        foreach (var v in VendorServices)
        {
            var (service, vendor, vendorId) = (v.Service, v.Vendor, v.VendorId);
            rules.Add(
                new Rule
                {
                    Category = "Peripherals",
                    Title = v.Title,
                    Evaluate = () =>
                    {
                        using var key = Registry.LocalMachine.OpenSubKey($@"{ServicesRoot}\{service}", false);
                        if (key is null)
                            return (CheckState.NotApplicable, $"Not installed — {service}");

                        if (VendorHardwarePresent(vendorId))
                            return (CheckState.NotApplicable, $"{vendor} hardware connected — left alone");

                        var (state, detail) = EvaluateService(service);
                        return state == CheckState.Compliant
                            ? (CheckState.Compliant, detail)
                            : (CheckState.NeedsChange, $"No {vendor} device attached · {detail}");
                    },
                    Remediate = () =>
                    {
                        if (!VendorHardwarePresent(vendorId))
                            DisableService(service);
                    },
                }
            );
        }

        foreach (var u in UpdaterServices)
        {
            var service = u.Service;
            rules.Add(
                new Rule
                {
                    Category = "Updaters",
                    Title = u.Title,
                    Evaluate = () => EvaluateUpdater(service),
                    Remediate = () => DemoteService(service),
                }
            );
        }

        rules.Add(DwordRule("Search", "Bing web results off in Start menu", RegistryHive.CurrentUser, @"Software\Microsoft\Windows\CurrentVersion\Search", "BingSearchEnabled", 0));
        rules.Add(DwordRule("Search", "Web search disabled by policy", RegistryHive.LocalMachine, @"SOFTWARE\Policies\Microsoft\Windows\Windows Search", "DisableWebSearch", 1));
        rules.Add(DwordRule("Search", "Connected web search off", RegistryHive.LocalMachine, @"SOFTWARE\Policies\Microsoft\Windows\Windows Search", "ConnectedSearchUseWeb", 0));

        rules.Add(DwordRule("Cross-device", "Resume across devices off", RegistryHive.CurrentUser, CrossDeviceResume, "IsResumeAllowed", 0));
        rules.Add(DwordRule("Cross-device", "OneDrive resume off", RegistryHive.CurrentUser, CrossDeviceResume, "IsOneDriveResumeAllowed", 0));

        rules.Add(DwordRule("Game DVR", "Game DVR disabled by policy", RegistryHive.LocalMachine, @"SOFTWARE\Policies\Microsoft\Windows\GameDVR", "AllowGameDVR", 0));
        rules.Add(DwordRule("Game DVR", "Game DVR capture off", RegistryHive.CurrentUser, @"System\GameConfigStore", "GameDVR_Enabled", 0));
        rules.Add(DwordRule("Game DVR", "Background recording off", RegistryHive.CurrentUser, @"Software\Microsoft\Windows\CurrentVersion\GameDVR", "AppCaptureEnabled", 0));

        rules.Add(
            new Rule
            {
                Category = "Widgets",
                Title = "Windows Widgets turned off (policy)",
                Evaluate = () =>
                    GetDword(RegistryHive.LocalMachine, DshPolicy, "AllowNewsAndInterests") == 0
                        ? (CheckState.Compliant, "Disabled by policy")
                        : (CheckState.NeedsChange, "Widgets is enabled"),
                Remediate = () => SetDword(RegistryHive.LocalMachine, DshPolicy, "AllowNewsAndInterests", 0),
            }
        );

        rules.Add(
            new Rule
            {
                Category = "Widgets",
                Title = "Widgets button hidden from taskbar",
                Evaluate = () =>
                    GetDword(RegistryHive.CurrentUser, ExplorerAdvanced, "TaskbarDa") == 0
                        ? (CheckState.Compliant, "Hidden")
                        : (CheckState.NeedsChange, "Button shown on taskbar"),
                Remediate = () => SetDword(RegistryHive.CurrentUser, ExplorerAdvanced, "TaskbarDa", 0),
            }
        );

        rules.Add(
            new Rule
            {
                Category = "Widgets",
                Title = "Widgets app removed",
                Evaluate = () =>
                {
                    var count = RunPowerShell($"@(Get-AppxPackage -AllUsers -Name '{WidgetsPackage}').Count");
                    return int.TryParse(count, out var c) && c > 0
                        ? (CheckState.NeedsChange, "Installed — spawns msedgewebview2")
                        : (CheckState.Compliant, "Not installed");
                },
                Remediate = () =>
                    RunPowerShell(
                        $"Get-AppxPackage -AllUsers -Name '{WidgetsPackage}' | Remove-AppxPackage -AllUsers -ErrorAction SilentlyContinue; "
                            + $"Get-AppxProvisionedPackage -Online | Where-Object {{ $_.DisplayName -eq '{WidgetsPackage}' }} | Remove-AppxProvisionedPackage -Online -ErrorAction SilentlyContinue",
                        120000
                    ),
            }
        );

        return rules;
    }

    private static Rule DwordRule(string category, string title, RegistryHive hive, string path, string name, int desired)
    {
        return new Rule
        {
            Category = category,
            Title = title,
            Evaluate = () =>
                GetDword(hive, path, name) == desired
                    ? (CheckState.Compliant, $"Set ({name}={desired})")
                    : (CheckState.NeedsChange, "Not configured"),
            Remediate = () => SetDword(hive, path, name, desired),
        };
    }

    private static (CheckState State, string Detail) EvaluateService(string service)
    {
        using var key = Registry.LocalMachine.OpenSubKey($@"{ServicesRoot}\{service}", false);
        if (key == null)
            return (CheckState.NotApplicable, $"Not installed — {service}");

        var start = key.GetValue("Start") as int?;
        if (start == 4)
            return (CheckState.Compliant, $"Disabled — {service}");

        var mode = start switch
        {
            0 => "Boot",
            1 => "System",
            2 => "Automatic",
            3 => "Manual",
            _ => "Enabled",
        };
        return (CheckState.NeedsChange, $"{mode} — {service}");
    }

    /// <summary>
    /// An updater that boots with Windows is a finding; on-demand or disabled is fine either way.
    /// </summary>
    private static (CheckState State, string Detail) EvaluateUpdater(string service)
    {
        using var key = Registry.LocalMachine.OpenSubKey($@"{ServicesRoot}\{service}", false);
        if (key is null)
            return (CheckState.NotApplicable, $"Not installed — {service}");

        return (key.GetValue("Start") as int?) switch
        {
            3 => (CheckState.Compliant, $"On demand — {service}"),
            4 => (CheckState.Compliant, $"Disabled — {service}"),
            _ => (CheckState.NeedsChange, $"Starts with Windows — {service}"),
        };
    }

    /// <summary>Drops a service to on-demand instead of disabling it outright.</summary>
    private static void DemoteService(string service)
    {
        using (var key = Registry.LocalMachine.OpenSubKey($@"{ServicesRoot}\{service}", true))
        {
            key?.SetValue("Start", 3, RegistryValueKind.DWord);
        }

        RunSc($"stop {service}");
    }

    private bool VendorHardwarePresent(string vendorId)
    {
        _presentVendorIds ??= LoadPresentVendorIds();
        return _presentVendorIds.Contains(vendorId);
    }

    /// <summary>
    /// Vendor IDs of attached devices. Present-only matters: the Enum registry branch lists every
    /// device ever plugged into this PC, which would report long-gone hardware as still connected.
    /// </summary>
    private static HashSet<string> LoadPresentVendorIds()
    {
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var output = RunPowerShell(
            "Get-PnpDevice -PresentOnly -ErrorAction SilentlyContinue | ForEach-Object { $_.InstanceId }",
            30000
        );

        foreach (var line in output.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            // Instance IDs look like USB\VID_046D&PID_C548\6&1f2a3b4c&0&2 — take the vendor token.
            var index = line.IndexOf("VID_", StringComparison.OrdinalIgnoreCase);
            if (index < 0 || line.Length - index < 8)
                continue;

            ids.Add(line.Substring(index, 8));
        }

        return ids;
    }

    private static void DisableService(string service)
    {
        using (var key = Registry.LocalMachine.OpenSubKey($@"{ServicesRoot}\{service}", true))
        {
            key?.SetValue("Start", 4, RegistryValueKind.DWord);
        }

        RunSc($"stop {service}");
    }

    private static int? GetDword(RegistryHive hive, string sub, string name)
    {
        using var baseKey = RegistryKey.OpenBaseKey(hive, RegistryView.Registry64);
        using var key = baseKey.OpenSubKey(sub, false);
        return key?.GetValue(name) is int value ? value : null;
    }

    private static void SetDword(RegistryHive hive, string sub, string name, int value)
    {
        using var baseKey = RegistryKey.OpenBaseKey(hive, RegistryView.Registry64);
        using var key = baseKey.CreateSubKey(sub, true);
        key.SetValue(name, value, RegistryValueKind.DWord);
    }

    private static void RunSc(string arguments)
    {
        var info = new ProcessStartInfo
        {
            FileName = "sc.exe",
            Arguments = arguments,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };

        using var p = Process.Start(info);
        p?.WaitForExit(15000);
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
        if (p == null)
            return "";

        var output = p.StandardOutput.ReadToEnd();
        p.WaitForExit(waitMs);
        return output.Trim();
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
