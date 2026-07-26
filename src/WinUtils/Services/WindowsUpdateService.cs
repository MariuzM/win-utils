using System.Diagnostics;
using System.IO;
using Microsoft.Win32;

namespace WinUtils.Services;

public enum WindowsUpdateMode
{
    Enabled,
    SecurityOnly,
    Disabled,
    Custom,
}

public sealed class WindowsUpdateStatus
{
    public WindowsUpdateMode Mode { get; init; }
    public string Summary { get; init; } = "";
    public List<RemediationCheck> Checks { get; init; } = new();
    public int Deviations { get; init; }
    public int Failures { get; init; }
}

public sealed class WindowsUpdateApplyResult
{
    public List<string> Changes { get; } = new();
    public List<string> Warnings { get; } = new();
}

public static class WindowsUpdateService
{
    private const string PolicyKey = @"SOFTWARE\Policies\Microsoft\Windows\WindowsUpdate";
    private const string AuPolicyKey = PolicyKey + @"\AU";
    private const string LegacyMachinePolicyKey = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\WindowsUpdate";
    private const string UserPolicyKey = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\WindowsUpdate";
    private const string UxSettingsKey = @"SOFTWARE\Microsoft\WindowsUpdate\UX\Settings";
    private const string DriverSearchingKey = @"SOFTWARE\Policies\Microsoft\Windows\DriverSearching";
    private const string DeviceMetadataKey = @"SOFTWARE\Policies\Microsoft\Windows\Device Metadata";
    private const string DoPolicyKey = @"SOFTWARE\Policies\Microsoft\Windows\DeliveryOptimization";
    private const string DoConfigKey = @"SOFTWARE\Microsoft\Windows\CurrentVersion\DeliveryOptimization\Config";
    private const string DoUserKey =
        @"S-1-5-20\Software\Microsoft\Windows\CurrentVersion\DeliveryOptimization\Settings";
    private const string CurrentVersionKey = @"SOFTWARE\Microsoft\Windows NT\CurrentVersion";
    private const string ServicesRoot = @"SYSTEM\CurrentControlSet\Services\";
    private const string BackupKey = @"SOFTWARE\WinUtils\WindowsUpdateBackup";

    private sealed record UpdateService(
        string Name,
        string Display,
        int DefaultStart,
        bool DefaultDelayed,
        bool Shared,
        bool Guarded = false,
        bool Optional = false
    );

    /// <summary>
    /// Only the non-shared entries are ever reconfigured. BITS, CryptSvc and TrustedInstaller are
    /// listed for visibility but never touched: they back driver installs, TLS validation, Store and
    /// Defender downloads, and component servicing, so disabling them breaks far more than updates.
    /// InstallService is deliberately absent — disabling it breaks Microsoft Store installs.
    /// </summary>
    private static readonly UpdateService[] Services =
    {
        new("wuauserv", "Windows Update (wuauserv)", 3, false, false),
        new("UsoSvc", "Update Orchestrator (UsoSvc)", 2, true, false),
        new("WaaSMedicSvc", "Update Medic (WaaSMedicSvc)", 3, false, false, Guarded: true),
        new("DoSvc", "Delivery Optimization (DoSvc)", 2, true, false),
        new("sedsvc", "Update Remediation (sedsvc)", 3, false, false, Optional: true),
        new("uhssvc", "Update Health Tools (uhssvc)", 2, false, false, Optional: true),
        new("BITS", "Background transfer (BITS)", 3, false, true),
        new("CryptSvc", "Cryptographic services (CryptSvc)", 2, false, true),
        new("TrustedInstaller", "Windows Modules Installer", 3, false, true),
    };

    /// <summary>
    /// Both a "\Microsoft\Windows\WindowsUpdate" and a separate root "\Microsoft\WindowsUpdate"
    /// folder exist; each is enumerated recursively because task names drift between builds.
    /// </summary>
    private static readonly string[] TaskFolders =
    {
        @"\Microsoft\Windows\WindowsUpdate",
        @"\Microsoft\Windows\UpdateOrchestrator",
        @"\Microsoft\Windows\WaaSMedic",
        @"\Microsoft\Windows\InstallService",
        @"\Microsoft\Windows\UpdateAssistant",
        @"\Microsoft\WindowsUpdate",
    };

    /// <summary>
    /// Update worker processes. TiWorker.exe and TrustedInstaller.exe are deliberately excluded —
    /// killing them mid-servicing can corrupt the component store.
    /// </summary>
    private static readonly string[] UpdateProcesses =
    {
        "MoUsoCoreWorker",
        "usocoreworker",
        "UsoClient",
        "wuauclt",
        "WaaSMedicAgent",
        "MusNotification",
        "MusNotificationUx",
        "MusNotifyIcon",
        "MoNotificationUx",
        "SIHClient",
        "EOSNotify",
    };

    private static readonly string[] CoreFiles = { "wuaueng.dll", "wuauclt.exe", "usoclient.exe", "WaaSMedicSvc.dll" };

    private static readonly string[] PauseValues =
    {
        "PauseUpdatesExpiryTime",
        "PauseUpdatesStartTime",
        "PauseFeatureUpdatesStartTime",
        "PauseFeatureUpdatesEndTime",
        "PauseQualityUpdatesStartTime",
        "PauseQualityUpdatesEndTime",
    };

    private static readonly string[] HostsBlockMarkers =
    {
        "windowsupdate",
        "update.microsoft.com",
        "delivery.mp.microsoft.com",
        "wustat.windows.com",
        "sls.update.microsoft.com",
    };

    private static readonly Dictionary<string, object> DisabledPolicies = new(StringComparer.OrdinalIgnoreCase)
    {
        ["SetDisableUXWUAccess"] = 1,
        ["DisableWindowsUpdateAccess"] = 1,
    };

    private static readonly Dictionary<string, object> DisabledAuPolicies = new(StringComparer.OrdinalIgnoreCase)
    {
        ["NoAutoUpdate"] = 1,
        ["AUOptions"] = 1,
    };

    /// <summary>
    /// Feature deferral is capped at 365 days and quality deferral at 30 by Windows; 4 days of
    /// quality deferral just lets a bad patch be pulled before it installs.
    /// </summary>
    private static readonly Dictionary<string, object> SecurityOnlyPolicies = new(StringComparer.OrdinalIgnoreCase)
    {
        ["DeferFeatureUpdates"] = 1,
        ["DeferFeatureUpdatesPeriodInDays"] = 365,
        ["DeferQualityUpdates"] = 1,
        ["DeferQualityUpdatesPeriodInDays"] = 4,
        ["ExcludeWUDriversInQualityUpdate"] = 1,
        ["TargetReleaseVersion"] = 1,
    };

    private static readonly Dictionary<string, object> SecurityOnlyAu = new(StringComparer.OrdinalIgnoreCase)
    {
        ["AUOptions"] = 4,
        ["NoAutoRebootWithLoggedOnUsers"] = 1,
        ["AUPowerManagement"] = 0,
    };

    private static readonly Dictionary<string, object> DriverSearchingPolicies = new(StringComparer.OrdinalIgnoreCase)
    {
        ["DontPromptForWindowsUpdate"] = 1,
        ["DontSearchWindowsUpdate"] = 1,
        ["DriverUpdateWizardWuSearchEnabled"] = 0,
    };

    private static readonly Dictionary<string, object> DeviceMetadataPolicies = new(StringComparer.OrdinalIgnoreCase)
    {
        ["PreventDeviceMetadataFromNetwork"] = 1,
    };

    private static readonly Dictionary<string, object> NoContinuousInnovation = new(StringComparer.OrdinalIgnoreCase)
    {
        ["IsContinuousInnovationOptedIn"] = 0,
    };

    private static readonly Dictionary<string, object> NoPeering = new(StringComparer.OrdinalIgnoreCase)
    {
        ["DODownloadMode"] = 0,
    };

    private static readonly Dictionary<string, object> Empty = new(StringComparer.OrdinalIgnoreCase);

    public static WindowsUpdateStatus Scan()
    {
        var machinePolicy = ReadValues(Registry.LocalMachine, PolicyKey);
        var auPolicy = ReadValues(Registry.LocalMachine, AuPolicyKey);
        var legacyPolicy = ReadValues(Registry.LocalMachine, LegacyMachinePolicyKey);
        var userPolicy = ReadValues(Registry.CurrentUser, UserPolicyKey);
        var driverPolicy = ReadValues(Registry.LocalMachine, DriverSearchingKey);
        var metadataPolicy = ReadValues(Registry.LocalMachine, DeviceMetadataKey);

        var starts = new Dictionary<string, (int? Start, bool Delayed)>(StringComparer.OrdinalIgnoreCase);
        foreach (var svc in Services)
            starts[svc.Name] = (GetServiceStart(svc.Name, out var delayed), delayed);

        var mode = DetectMode(starts, machinePolicy, auPolicy, legacyPolicy, userPolicy);
        var off = mode == WindowsUpdateMode.Disabled;
        var checks = new List<RemediationCheck>();

        foreach (var svc in Services)
        {
            var (start, delayed) = starts[svc.Name];

            if (start is null)
            {
                if (svc.Optional)
                    continue;

                checks.Add(
                    new RemediationCheck
                    {
                        Category = "Service",
                        Title = svc.Display,
                        Detail = "Not installed — Windows Update cannot work without it.",
                        State = CheckState.Error,
                    }
                );
                continue;
            }

            if (svc.Shared)
            {
                checks.Add(
                    new RemediationCheck
                    {
                        Category = "Shared",
                        Title = svc.Display,
                        Detail = $"{StartText(start.Value, delayed)} · left running on purpose — {SharedReason(svc.Name)}",
                        State = CheckState.NotApplicable,
                    }
                );
                continue;
            }

            var isOff = start == 4;
            var locked = svc.Guarded && SystemAccess.HasSystemDeny(ServicesRoot + svc.Name);
            checks.Add(
                new RemediationCheck
                {
                    Category = "Service",
                    Title = svc.Display,
                    Detail = off
                        ? isOff
                            ? locked
                                ? "Disabled and locked against the update self-heal."
                                : "Disabled."
                            : $"Still {StartText(start.Value, delayed)} — this service can still run updates."
                        : $"{StartText(start.Value, delayed)} · default: {StartText(svc.DefaultStart, svc.DefaultDelayed)}",
                    State = off
                        ? isOff
                            ? CheckState.Compliant
                            : CheckState.NeedsChange
                        : isOff
                            ? CheckState.NeedsChange
                            : CheckState.Compliant,
                }
            );
        }

        checks.AddRange(ProcessChecks(off));

        var (release, product) = GetWindowsRelease();
        var expectedMachine = mode switch
        {
            WindowsUpdateMode.Disabled => DisabledPolicies,
            WindowsUpdateMode.SecurityOnly => WithPin(SecurityOnlyPolicies, release, product),
            _ => Empty,
        };
        var expectedAu = mode switch
        {
            WindowsUpdateMode.Disabled => DisabledAuPolicies,
            WindowsUpdateMode.SecurityOnly => SecurityOnlyAu,
            _ => Empty,
        };
        var expectedDriver = mode == WindowsUpdateMode.SecurityOnly ? DriverSearchingPolicies : Empty;
        var expectedMetadata = mode == WindowsUpdateMode.SecurityOnly ? DeviceMetadataPolicies : Empty;

        if (machinePolicy.Count == 0 && auPolicy.Count == 0)
        {
            checks.Add(
                new RemediationCheck
                {
                    Category = "Group Policy",
                    Title = "No update policies set",
                    Detail =
                        @"HKLM\SOFTWARE\Policies\Microsoft\Windows\WindowsUpdate defines no values — Windows defaults apply.",
                    State = mode == WindowsUpdateMode.Enabled ? CheckState.Compliant : CheckState.NeedsChange,
                }
            );
        }
        else
        {
            foreach (var (name, value) in machinePolicy)
                checks.Add(PolicyCheck("Group Policy", name, name, value, expectedMachine));
            foreach (var (name, value) in auPolicy)
                checks.Add(PolicyCheck("Group Policy", $@"AU\{name}", name, value, expectedAu));
        }

        foreach (var (name, value) in driverPolicy)
            checks.Add(PolicyCheck("Driver Policy", name, name, value, expectedDriver));
        foreach (var (name, value) in metadataPolicy)
            checks.Add(PolicyCheck("Driver Policy", name, name, value, expectedMetadata));
        foreach (var (name, value) in legacyPolicy)
            checks.Add(PolicyCheck("Legacy Policy", name, name, value, Empty));
        foreach (var (name, value) in userPolicy)
            checks.Add(PolicyCheck("User Policy", name, name, value, Empty));

        checks.Add(ContinuousInnovationCheck(mode));
        checks.Add(DeliveryOptimizationCheck(off));
        checks.Add(PauseCheck());
        checks.AddRange(TaskChecks(off));
        checks.AddRange(FileChecks());
        checks.Add(CacheCheck());
        checks.Add(HostsCheck());

        var deviations = checks.Count(c => c.State == CheckState.NeedsChange);
        var failures = checks.Count(c => c.State == CheckState.Error);

        return new WindowsUpdateStatus
        {
            Mode = mode,
            Deviations = deviations,
            Failures = failures,
            Summary = mode switch
            {
                WindowsUpdateMode.Enabled => deviations == 0
                    ? "Updates enabled — Windows defaults are in effect"
                    : $"Updates enabled — {deviations} setting(s) differ from Windows defaults",
                WindowsUpdateMode.SecurityOnly => deviations == 0
                    ? $"Security only — quality updates install after 4 days, feature upgrades deferred and pinned to {release}"
                    : $"Security only — {deviations} setting(s) do not match this mode",
                WindowsUpdateMode.Disabled => deviations == 0
                    ? "Updates disabled — every update service, task and worker process is stopped"
                    : $"Updates disabled — {deviations} update component(s) are still active",
                _ => $"Custom — {deviations} non-default update setting(s) are present",
            },
            Checks = checks,
        };
    }

    public static WindowsUpdateApplyResult EnableUpdates()
    {
        var r = new WindowsUpdateApplyResult();
        ClearPolicySurface(r);
        RestoreRuntime(r);
        if (r.Changes.Count == 0)
            r.Changes.Add("Everything was already at Windows defaults.");
        RunSc("start", "UsoSvc");
        return r;
    }

    public static WindowsUpdateApplyResult EnableSecurityOnly()
    {
        var r = new WindowsUpdateApplyResult();
        ClearPolicySurface(r);
        RestoreRuntime(r);

        var (release, product) = GetWindowsRelease();
        ApplyValues(Registry.LocalMachine, PolicyKey, WithPin(SecurityOnlyPolicies, release, product));
        ApplyValues(Registry.LocalMachine, AuPolicyKey, SecurityOnlyAu);
        ApplyValues(Registry.LocalMachine, DriverSearchingKey, DriverSearchingPolicies);
        ApplyValues(Registry.LocalMachine, DeviceMetadataKey, DeviceMetadataPolicies);
        ApplyValues(Registry.LocalMachine, UxSettingsKey, NoContinuousInnovation);

        r.Changes.Add(
            "Quality/security updates install after a 4-day hold; feature upgrades deferred 365 days, driver updates and device metadata excluded, "
                + $"and Windows pinned to {product} {release} so it cannot be upgraded to a newer release."
        );
        r.Changes.Add("Automatic reboots while you are signed in are turned off and wake-to-install is disabled.");
        RunSc("start", "UsoSvc");
        return r;
    }

    public static WindowsUpdateApplyResult DisableUpdates()
    {
        var r = new WindowsUpdateApplyResult();

        ClearPolicySurface(r);
        ApplyValues(Registry.LocalMachine, PolicyKey, DisabledPolicies);
        ApplyValues(Registry.LocalMachine, AuPolicyKey, DisabledAuPolicies);
        ApplyValues(Registry.LocalMachine, UxSettingsKey, NoContinuousInnovation);
        r.Changes.Add("Automatic updates disabled by policy and the update controls removed from Settings.");

        ApplyValues(Registry.LocalMachine, DoPolicyKey, NoPeering);
        ApplyValues(Registry.LocalMachine, DoConfigKey, NoPeering);
        try
        {
            // The NETWORK SERVICE hive backs the Settings toggle; it is not always loaded.
            ApplyValues(Registry.Users, DoUserKey, new Dictionary<string, object> { ["DownloadMode"] = 0 });
        }
        catch
        {
        }
        r.Changes.Add("Delivery Optimization peer-to-peer sharing turned off.");

        SetTasksEnabled(false, r);

        var disabled = 0;
        foreach (var svc in Services.Where(s => !s.Shared))
        {
            if (GetServiceStart(svc.Name, out _) is null)
                continue;

            try
            {
                if (svc.Guarded)
                    SystemAccess.TakeRegistryOwnership(ServicesRoot + svc.Name);

                BackupServiceState(svc.Name);
                ClearFailureActions(svc.Name);
                SetServiceStart(svc.Name, 4, false);
                RunSc("stop", svc.Name);

                if (svc.Guarded)
                {
                    SystemAccess.DenySystemWrite(ServicesRoot + svc.Name);
                    r.Changes.Add(
                        $"{svc.Name} disabled, its recovery actions cleared, and SYSTEM denied write access so the update self-heal cannot re-enable it."
                    );
                }
                else
                {
                    r.Changes.Add($"{svc.Name} stopped and disabled.");
                }

                disabled++;
            }
            catch (Exception e)
            {
                r.Warnings.Add($"{svc.Name} could not be disabled — {e.Message}");
            }
        }

        var killed = KillUpdateProcesses(r);
        if (killed > 0)
            r.Changes.Add($"{killed} running update worker process(es) terminated.");

        PurgeDownloadCache(r);

        r.Warnings.Add(
            "No updates at all will be installed, including security fixes. BITS, CryptSvc and Windows Modules Installer stay enabled on purpose — they are shared with driver installs, TLS validation and Store/Defender downloads."
        );

        if (disabled == 0)
            r.Warnings.Add("No update service could be reconfigured — run WinUtils elevated.");

        return r;
    }

    /// <summary>Removes every policy value the three modes can write, so modes never leak into each other.</summary>
    private static void ClearPolicySurface(WindowsUpdateApplyResult r)
    {
        foreach (var (root, path, label) in new[]
        {
            (Registry.LocalMachine, PolicyKey, "machine update policies"),
            (Registry.LocalMachine, LegacyMachinePolicyKey, "legacy machine update policies"),
            (Registry.CurrentUser, UserPolicyKey, "per-user update policies"),
        })
        {
            if (ReadValues(root, path).Count == 0 && ReadValues(root, path + @"\AU").Count == 0)
                continue;

            try
            {
                root.DeleteSubKeyTree(path, false);
                r.Changes.Add($"Removed {label}.");
            }
            catch (Exception e)
            {
                r.Warnings.Add($"Could not remove {label} — {e.Message}");
            }
        }

        DeleteValues(Registry.LocalMachine, DriverSearchingKey, DriverSearchingPolicies.Keys, r, "driver search policies");
        DeleteValues(Registry.LocalMachine, DeviceMetadataKey, DeviceMetadataPolicies.Keys, r, "device metadata policy");
        DeleteValues(Registry.LocalMachine, DoPolicyKey, NoPeering.Keys, r, "Delivery Optimization policy");
        DeleteValues(Registry.LocalMachine, DoConfigKey, NoPeering.Keys, r, "Delivery Optimization setting");
        DeleteValues(Registry.Users, DoUserKey, new[] { "DownloadMode" }, r, "Delivery Optimization user setting");
        DeleteValues(
            Registry.LocalMachine,
            UxSettingsKey,
            NoContinuousInnovation.Keys,
            r,
            "continuous-innovation opt-in"
        );
    }

    /// <summary>Restores services, tasks, pause state and hosts entries to a working update stack.</summary>
    private static void RestoreRuntime(WindowsUpdateApplyResult r)
    {
        foreach (var svc in Services.Where(s => !s.Shared))
        {
            var start = GetServiceStart(svc.Name, out var delayed);
            if (start is null)
                continue;

            var locked = svc.Guarded && SystemAccess.HasSystemDeny(ServicesRoot + svc.Name);
            var (wantStart, wantDelayed) = GetBackedUpState(svc.Name) ?? (svc.DefaultStart, svc.DefaultDelayed);
            if (start == wantStart && delayed == wantDelayed && !locked)
                continue;

            try
            {
                if (svc.Guarded)
                    SystemAccess.TakeRegistryOwnership(ServicesRoot + svc.Name);

                SetServiceStart(svc.Name, wantStart, wantDelayed);
                RestoreFailureActions(svc.Name);
                ClearBackedUpState(svc.Name);

                if (svc.Guarded)
                    SystemAccess.RestoreSystemAccess(ServicesRoot + svc.Name);

                r.Changes.Add($"{svc.Name} restored to {StartText(wantStart, wantDelayed)}.");
            }
            catch (Exception e)
            {
                r.Warnings.Add($"{svc.Name} could not be restored — {e.Message}");
            }
        }

        ClearPause(r);
        SetTasksEnabled(true, r);
        UnblockHosts(r);
    }

    private static Dictionary<string, object> WithPin(
        Dictionary<string, object> source,
        string release,
        string product)
    {
        var merged = new Dictionary<string, object>(source, StringComparer.OrdinalIgnoreCase);
        if (release.Length > 0)
        {
            merged["TargetReleaseVersionInfo"] = release;
            merged["ProductVersion"] = product;
        }
        else
        {
            merged.Remove("TargetReleaseVersion");
        }

        return merged;
    }

    private static (string Release, string Product) GetWindowsRelease()
    {
        using var key = Registry.LocalMachine.OpenSubKey(CurrentVersionKey, false);
        var release = key?.GetValue("DisplayVersion") as string ?? key?.GetValue("ReleaseId") as string ?? "";
        _ = int.TryParse(key?.GetValue("CurrentBuildNumber") as string, out var build);
        return (release, build >= 22000 ? "Windows 11" : "Windows 10");
    }

    private static void ApplyValues(RegistryKey root, string path, Dictionary<string, object> values)
    {
        using var key = root.CreateSubKey(path);
        if (key is null)
            return;

        foreach (var (name, value) in values)
        {
            key.SetValue(
                name,
                value,
                value is int ? RegistryValueKind.DWord : RegistryValueKind.String
            );
        }
    }

    private static void DeleteValues(
        RegistryKey root,
        string path,
        IEnumerable<string> names,
        WindowsUpdateApplyResult r,
        string label)
    {
        try
        {
            using var key = root.OpenSubKey(path, true);
            if (key is null)
                return;

            var removed = 0;
            foreach (var name in names)
            {
                if (key.GetValue(name) is null)
                    continue;
                key.DeleteValue(name, false);
                removed++;
            }

            if (removed > 0)
                r.Changes.Add($"Removed {label}.");
        }
        catch (Exception e)
        {
            r.Warnings.Add($"Could not remove {label} — {e.Message}");
        }
    }

    private static int KillUpdateProcesses(WindowsUpdateApplyResult r)
    {
        SystemAccess.EnablePrivilege("SeDebugPrivilege");
        var killed = 0;

        foreach (var name in UpdateProcesses)
        {
            Process[] running;
            try
            {
                running = Process.GetProcessesByName(name);
            }
            catch
            {
                continue;
            }

            foreach (var p in running)
            {
                try
                {
                    p.Kill();
                    p.WaitForExit(5000);
                    killed++;
                }
                catch (Exception e)
                {
                    r.Warnings.Add($"{name}.exe could not be terminated — {e.Message}");
                }
                finally
                {
                    p.Dispose();
                }
            }
        }

        return killed;
    }

    /// <summary>
    /// Empties the downloaded-update payload cache. Done only after the services are stopped, since
    /// deleting it while wuauserv holds handles is what makes this step flaky elsewhere.
    /// </summary>
    private static void PurgeDownloadCache(WindowsUpdateApplyResult r)
    {
        var download = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.Windows),
            "SoftwareDistribution",
            "Download"
        );

        try
        {
            if (!Directory.Exists(download))
                return;

            var freed = 0L;
            var failed = 0;

            foreach (var entry in Directory.EnumerateFileSystemEntries(download))
            {
                try
                {
                    if (Directory.Exists(entry))
                    {
                        freed += DirectorySize(entry);
                        Directory.Delete(entry, true);
                    }
                    else
                    {
                        freed += new FileInfo(entry).Length;
                        File.Delete(entry);
                    }
                }
                catch
                {
                    failed++;
                }
            }

            if (freed > 0)
                r.Changes.Add($"Cleared {FormatSize(freed)} of downloaded update payloads.");

            if (failed > 0)
                r.Warnings.Add($"{failed} item(s) in the update download cache were still locked and were left in place.");
        }
        catch (Exception e)
        {
            r.Warnings.Add($"The update download cache could not be cleared — {e.Message}");
        }
    }

    private static long DirectorySize(string path)
    {
        try
        {
            return Directory
                .EnumerateFiles(path, "*", SearchOption.AllDirectories)
                .Sum(f =>
                {
                    try
                    {
                        return new FileInfo(f).Length;
                    }
                    catch
                    {
                        return 0L;
                    }
                });
        }
        catch
        {
            return 0;
        }
    }

    private static string FormatSize(long bytes) => bytes switch
    {
        >= 1L << 30 => $"{bytes / (double)(1L << 30):0.#} GB",
        >= 1L << 20 => $"{bytes / (double)(1L << 20):0.#} MB",
        _ => $"{bytes / 1024.0:0.#} KB",
    };

    private static List<RemediationCheck> ProcessChecks(bool off)
    {
        SystemAccess.EnablePrivilege("SeDebugPrivilege");
        var running = new List<string>();

        foreach (var name in UpdateProcesses)
        {
            try
            {
                var count = Process.GetProcessesByName(name).Length;
                if (count > 0)
                    running.Add(count > 1 ? $"{name}.exe ×{count}" : $"{name}.exe");
            }
            catch
            {
            }
        }

        return new List<RemediationCheck>
        {
            new()
            {
                Category = "Processes",
                Title = "Update worker processes",
                Detail = running.Count == 0 ? "None running." : $"Running: {string.Join(", ", running)}.",
                State = running.Count == 0
                    ? CheckState.Compliant
                    : off
                        ? CheckState.NeedsChange
                        : CheckState.NotApplicable,
            },
        };
    }

    private static RemediationCheck ContinuousInnovationCheck(WindowsUpdateMode mode)
    {
        using var key = Registry.LocalMachine.OpenSubKey(UxSettingsKey, false);
        var optedIn = key?.GetValue("IsContinuousInnovationOptedIn") is not int v || v != 0;

        return new RemediationCheck
        {
            Category = "Settings",
            Title = "Get the latest updates as soon as they're available",
            Detail = optedIn
                ? "On — Windows ships new features to this machine ahead of the normal rollout."
                : "Off — features arrive only on the normal rollout schedule.",
            State = mode == WindowsUpdateMode.Enabled
                ? CheckState.NotApplicable
                : optedIn
                    ? CheckState.NeedsChange
                    : CheckState.Compliant,
        };
    }

    private static RemediationCheck DeliveryOptimizationCheck(bool off)
    {
        var policy = ReadValues(Registry.LocalMachine, DoPolicyKey).TryGetValue("DODownloadMode", out var p)
            ? p as int?
            : null;
        var config = ReadValues(Registry.LocalMachine, DoConfigKey).TryGetValue("DODownloadMode", out var c)
            ? c as int?
            : null;
        var effective = policy ?? config;
        var peering = effective is not 0;

        return new RemediationCheck
        {
            Category = "Settings",
            Title = "Delivery Optimization peer sharing",
            Detail = effective is null
                ? "Not configured — Windows uses its default peer-to-peer download sharing."
                : peering
                    ? $"Download mode {effective} — this PC still shares update payloads over the network."
                    : "Download mode 0 — HTTP only, no peer-to-peer sharing.",
            State = off
                ? peering
                    ? CheckState.NeedsChange
                    : CheckState.Compliant
                : CheckState.NotApplicable,
        };
    }

    private static WindowsUpdateMode DetectMode(
        Dictionary<string, (int? Start, bool Delayed)> starts,
        Dictionary<string, object> machinePolicy,
        Dictionary<string, object> auPolicy,
        Dictionary<string, object> legacyPolicy,
        Dictionary<string, object> userPolicy)
    {
        var coreDisabled =
            (starts.TryGetValue("wuauserv", out var wu) && wu.Start == 4)
            || (starts.TryGetValue("UsoSvc", out var uso) && uso.Start == 4);
        var noAuto = IsValue(auPolicy, "NoAutoUpdate", 1);
        var accessBlocked =
            IsValue(machinePolicy, "DisableWindowsUpdateAccess", 1)
            || IsValue(machinePolicy, "SetDisableUXWUAccess", 1)
            || IsValue(legacyPolicy, "DisableWindowsUpdateAccess", 1)
            || IsValue(userPolicy, "DisableWindowsUpdateAccess", 1);

        if (coreDisabled || noAuto || accessBlocked)
            return WindowsUpdateMode.Disabled;

        var pinKeys = new[] { "TargetReleaseVersionInfo", "ProductVersion" };
        if (
            IsValue(machinePolicy, "DeferFeatureUpdates", 1)
            && machinePolicy.Keys.All(k => SecurityOnlyPolicies.ContainsKey(k) || pinKeys.Contains(k, StringComparer.OrdinalIgnoreCase))
            && auPolicy.Keys.All(k => SecurityOnlyAu.ContainsKey(k))
        )
            return WindowsUpdateMode.SecurityOnly;

        if (machinePolicy.Count == 0 && auPolicy.Count == 0 && legacyPolicy.Count == 0 && userPolicy.Count == 0)
            return WindowsUpdateMode.Enabled;

        return WindowsUpdateMode.Custom;
    }

    private static RemediationCheck PauseCheck()
    {
        using var key = Registry.LocalMachine.OpenSubKey(UxSettingsKey, false);
        var expiry = key?.GetValue("PauseUpdatesExpiryTime") as string;

        if (expiry is not null && DateTime.TryParse(expiry, out var until))
        {
            var active = until > DateTime.Now;
            return new RemediationCheck
            {
                Category = "Pause",
                Title = "Update pause",
                Detail = active ? $"Updates are paused until {until:g}." : $"A previous pause expired {until:g}.",
                State = active ? CheckState.NeedsChange : CheckState.Compliant,
            };
        }

        var paused = PauseValues.Any(v => key?.GetValue(v) is not null);
        return new RemediationCheck
        {
            Category = "Pause",
            Title = "Update pause",
            Detail = paused ? "Pause values are set in Windows Update settings." : "Updates are not paused.",
            State = paused ? CheckState.NeedsChange : CheckState.Compliant,
        };
    }

    private static List<RemediationCheck> TaskChecks(bool off)
    {
        var checks = new List<RemediationCheck>();

        dynamic scheduler;
        try
        {
            scheduler = Activator.CreateInstance(Type.GetTypeFromProgID("Schedule.Service")!)!;
            scheduler.Connect();
        }
        catch (Exception e)
        {
            checks.Add(
                new RemediationCheck
                {
                    Category = "Tasks",
                    Title = "Update scheduled tasks",
                    Detail = $"Task Scheduler is unreachable — {e.Message}",
                    State = CheckState.Error,
                }
            );
            return checks;
        }

        foreach (var folderPath in TaskFolders)
        {
            dynamic folder;
            try
            {
                folder = scheduler.GetFolder(folderPath);
            }
            catch
            {
                continue;
            }

            var enabled = new List<string>();
            var total = 0;

            foreach (var task in EnumerateTasks(folder))
            {
                total++;
                try
                {
                    if ((bool)task.Enabled)
                        enabled.Add((string)task.Name);
                }
                catch
                {
                }
            }

            if (total == 0)
                continue;

            checks.Add(
                new RemediationCheck
                {
                    Category = "Tasks",
                    Title = folderPath,
                    Detail = enabled.Count == 0
                        ? $"All {total} task(s) disabled."
                        : $"{enabled.Count} of {total} task(s) enabled: {string.Join(", ", enabled.Take(5))}"
                            + (enabled.Count > 5 ? ", …" : ""),
                    State = off
                        ? enabled.Count == 0
                            ? CheckState.Compliant
                            : CheckState.NeedsChange
                        : enabled.Count == 0
                            ? CheckState.NeedsChange
                            : CheckState.Compliant,
                }
            );
        }

        return checks;
    }

    private static void SetTasksEnabled(bool enabled, WindowsUpdateApplyResult r)
    {
        dynamic scheduler;
        try
        {
            scheduler = Activator.CreateInstance(Type.GetTypeFromProgID("Schedule.Service")!)!;
            scheduler.Connect();
        }
        catch (Exception e)
        {
            r.Warnings.Add($"Task Scheduler is unreachable — {e.Message}");
            return;
        }

        var changed = 0;
        var blocked = new List<string>();

        foreach (var folderPath in TaskFolders)
        {
            dynamic folder;
            try
            {
                folder = scheduler.GetFolder(folderPath);
            }
            catch
            {
                continue;
            }

            foreach (var task in EnumerateTasks(folder))
            {
                string path;
                try
                {
                    path = task.Path;
                }
                catch
                {
                    continue;
                }

                try
                {
                    if ((bool)task.Enabled == enabled)
                        continue;

                    task.Enabled = enabled;
                    changed++;
                }
                catch
                {
                    if (TryForceTask(scheduler, path, enabled))
                        changed++;
                    else
                        blocked.Add(path[(path.LastIndexOf('\\') + 1)..]);
                }
            }
        }

        if (changed > 0)
            r.Changes.Add($"{changed} update scheduled task(s) {(enabled ? "enabled" : "disabled")}.");

        if (blocked.Count > 0)
        {
            r.Warnings.Add(
                $"{blocked.Count} scheduled task(s) are locked by Windows and stayed {(enabled ? "disabled" : "enabled")} "
                    + $"({string.Join(", ", blocked.Take(4))}{(blocked.Count > 4 ? ", …" : "")}). "
                    + "With the update services disabled they have nothing to start."
            );
        }
    }

    /// <summary>
    /// The UpdateOrchestrator tasks carry a security descriptor that denies even elevated admins.
    /// Taking ownership of the task definition and its TaskCache entry lets the normal Task Scheduler
    /// call through; the enabled flag itself is never hand-edited, since it lives inside the binary
    /// trigger blob and rewriting that by hand is build-specific and fragile.
    /// </summary>
    private static bool TryForceTask(dynamic scheduler, string taskPath, bool enabled)
    {
        try
        {
            var split = taskPath.LastIndexOf('\\');
            if (split <= 0)
                return false;

            var folderPath = taskPath[..split];
            var name = taskPath[(split + 1)..];

            SystemAccess.TakeRegistryOwnership(
                $@"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Schedule\TaskCache\Tree{taskPath}"
            );
            SystemAccess.TakeFileOwnership(
                Path.Combine(Environment.SystemDirectory, "Tasks", taskPath.TrimStart('\\'))
            );

            var task = scheduler.GetFolder(folderPath).GetTask(name);
            task.Enabled = enabled;
            return (bool)task.Enabled == enabled;
        }
        catch
        {
            return false;
        }
    }

    private static IEnumerable<dynamic> EnumerateTasks(dynamic folder)
    {
        var tasks = new List<dynamic>();

        try
        {
            foreach (var task in folder.GetTasks(1))
                tasks.Add(task);
        }
        catch
        {
        }

        try
        {
            foreach (var sub in folder.GetFolders(0))
                tasks.AddRange(EnumerateTasks(sub));
        }
        catch
        {
        }

        return tasks;
    }

    private static void ClearPause(WindowsUpdateApplyResult r)
    {
        using var key = Registry.LocalMachine.OpenSubKey(UxSettingsKey, true);
        if (key is null)
            return;

        var cleared = 0;
        foreach (var name in PauseValues)
        {
            if (key.GetValue(name) is null)
                continue;
            key.DeleteValue(name, false);
            cleared++;
        }

        if (cleared > 0)
            r.Changes.Add("Update pause cleared.");
    }

    private static void UnblockHosts(WindowsUpdateApplyResult r)
    {
        var path = Path.Combine(Environment.SystemDirectory, "drivers", "etc", "hosts");
        try
        {
            if (!File.Exists(path))
                return;

            var lines = File.ReadAllLines(path);
            var kept = lines.Where(l => !IsHostsBlockLine(l)).ToArray();
            if (kept.Length == lines.Length)
                return;

            File.WriteAllLines(path, kept);
            var removed = lines.Length - kept.Length;
            r.Changes.Add($"Removed {removed} hosts-file entr{(removed == 1 ? "y" : "ies")} blocking update domains.");
        }
        catch (Exception e)
        {
            r.Warnings.Add($"Hosts file could not be cleaned — {e.Message}");
        }
    }

    private static List<RemediationCheck> FileChecks()
    {
        var missing = CoreFiles.Where(f => !File.Exists(Path.Combine(Environment.SystemDirectory, f))).ToList();

        return new List<RemediationCheck>
        {
            new()
            {
                Category = "Files",
                Title = "Update stack files",
                Detail = missing.Count == 0
                    ? $"All {CoreFiles.Length} core files present in {Environment.SystemDirectory}."
                    : $"Missing: {string.Join(", ", missing)} — repair with \"sfc /scannow\" or \"DISM /Online /Cleanup-Image /RestoreHealth\".",
                State = missing.Count == 0 ? CheckState.Compliant : CheckState.Error,
            },
        };
    }

    private static RemediationCheck CacheCheck()
    {
        var download = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.Windows),
            "SoftwareDistribution",
            "Download"
        );

        try
        {
            var size = Directory.Exists(download) ? DirectorySize(download) : 0;
            return new RemediationCheck
            {
                Category = "Storage",
                Title = "Downloaded update payloads",
                Detail = size == 0
                    ? "The update download cache is empty."
                    : $"{FormatSize(size)} of downloaded update files in SoftwareDistribution\\Download.",
                State = CheckState.NotApplicable,
            };
        }
        catch (Exception e)
        {
            return new RemediationCheck
            {
                Category = "Storage",
                Title = "Downloaded update payloads",
                Detail = $"Could not be measured — {e.Message}",
                State = CheckState.NotApplicable,
            };
        }
    }

    private static RemediationCheck HostsCheck()
    {
        var path = Path.Combine(Environment.SystemDirectory, "drivers", "etc", "hosts");
        try
        {
            var blocks = File.Exists(path) ? File.ReadAllLines(path).Count(IsHostsBlockLine) : 0;
            return new RemediationCheck
            {
                Category = "Hosts",
                Title = "Hosts file",
                Detail = blocks == 0
                    ? "No Windows Update domains are blocked."
                    : $"{blocks} entr{(blocks == 1 ? "y" : "ies")} redirect Windows Update domains.",
                State = blocks == 0 ? CheckState.Compliant : CheckState.NotApplicable,
            };
        }
        catch (Exception e)
        {
            return new RemediationCheck
            {
                Category = "Hosts",
                Title = "Hosts file",
                Detail = $"Could not be read — {e.Message}",
                State = CheckState.Error,
            };
        }
    }

    private static bool IsHostsBlockLine(string line)
    {
        var trimmed = line.Trim();
        if (trimmed.Length == 0 || trimmed.StartsWith('#'))
            return false;
        return HostsBlockMarkers.Any(m => trimmed.Contains(m, StringComparison.OrdinalIgnoreCase));
    }

    private static RemediationCheck PolicyCheck(
        string category,
        string title,
        string name,
        object value,
        Dictionary<string, object> expected)
    {
        var wanted = expected.TryGetValue(name, out var w) && Equals(Normalize(value), Normalize(w));
        return new RemediationCheck
        {
            Category = category,
            Title = title,
            Detail = $"= {FormatValue(value)} · {DescribePolicy(name, value)}",
            State = wanted ? CheckState.Compliant : CheckState.NeedsChange,
        };
    }

    private static object Normalize(object value) => value is string s ? s.Trim() : value;

    private static string SharedReason(string name) => name switch
    {
        "BITS" => "the Store, Defender definitions and many installers download through it.",
        "CryptSvc" => "driver signature checks, TLS and catalog validation depend on it.",
        "TrustedInstaller" => "feature installs and sfc/DISM repair depend on it.",
        _ => "it is shared with non-update Windows features.",
    };

    private static string DescribePolicy(string name, object value)
    {
        var v = value as int?;
        return name.ToLowerInvariant() switch
        {
            "noautoupdate" => v == 1
                ? "automatic updates are turned off."
                : "automatic updates are on (policy-managed).",
            "auoptions" => v switch
            {
                1 => "automatic updates are turned off.",
                2 => "notify before downloading updates.",
                3 => "auto download, notify before install.",
                4 => "auto download and schedule the install.",
                5 => "local admin chooses the setting.",
                7 => "auto download, notify for install and restart.",
                _ => "automatic update behavior override.",
            },
            "noautorebootwithloggedonusers" => "Windows will not reboot on its own while someone is signed in.",
            "aupowermanagement" => v == 0 ? "the PC will not wake from sleep to install updates." : "wake-to-install is allowed.",
            "usewuserver" => v == 1
                ? "updates are routed through a WSUS server instead of Microsoft."
                : "WSUS routing is configured but off.",
            "wuserver" or "wustatusserver" => "WSUS server override.",
            "disablewindowsupdateaccess" => "blocks all access to Windows Update for users.",
            "setdisableuxwuaccess" => "removes the update controls from the Settings app.",
            "deferfeatureupdates" => "feature upgrades (new Windows versions) are deferred.",
            "deferfeatureupdatesperiodindays" => "days feature upgrades are deferred (0–365).",
            "deferqualityupdates" => "monthly quality/security updates are deferred.",
            "deferqualityupdatesperiodindays" => "days quality updates are held back (0–30).",
            "excludewudriversinqualityupdate" => "driver updates are excluded from Windows Update.",
            "dontpromptforwindowsupdate" or "dontsearchwindowsupdate" or "driverupdatewizardwusearchenabled" =>
                "Windows will not search Windows Update for drivers.",
            "preventdevicemetadatafromnetwork" => "device metadata is not fetched from Microsoft.",
            "pausefeatureupdatesstarttime" or "pausequalityupdatesstarttime" => "updates are paused by policy.",
            "targetreleaseversion" => "Windows is pinned to the release named below.",
            "targetreleaseversioninfo" => "the release Windows is pinned to.",
            "productversion" => "the Windows product the pin applies to.",
            "branchreadinesslevel" => "controls which update channel is used.",
            "managepreviewbuilds" or "managepreviewbuildspolicyvalue" => "controls Insider preview builds.",
            "elevatenonadmins" => "controls whether non-admins can approve updates.",
            _ => "not a Windows default.",
        };
    }

    private static string FormatValue(object value) => value switch
    {
        int i => i.ToString(),
        string s => $"\"{s}\"",
        string[] a => string.Join(", ", a),
        byte[] => "(binary)",
        _ => value.ToString() ?? "",
    };

    private static Dictionary<string, object> ReadValues(RegistryKey root, string path)
    {
        var result = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
        using var key = root.OpenSubKey(path, false);
        if (key is null)
            return result;

        foreach (var name in key.GetValueNames())
        {
            if (name.Length > 0 && key.GetValue(name) is { } value)
                result[name] = value;
        }

        return result;
    }

    private static bool IsValue(Dictionary<string, object> values, string name, int expected) =>
        values.TryGetValue(name, out var v) && v is int i && i == expected;

    private static int? GetServiceStart(string name, out bool delayed)
    {
        using var key = Registry.LocalMachine.OpenSubKey(ServicesRoot + name, false);
        delayed = key?.GetValue("DelayedAutostart") is int d && d == 1;
        return key?.GetValue("Start") as int?;
    }

    private static void SetServiceStart(string name, int start, bool delayed)
    {
        using var key = Registry.LocalMachine.OpenSubKey(ServicesRoot + name, true);
        if (key is null)
            throw new InvalidOperationException($"Service {name} is not installed or its key is not writable.");

        key.SetValue("Start", start, RegistryValueKind.DWord);
        key.SetValue("DelayedAutostart", delayed ? 1 : 0, RegistryValueKind.DWord);
    }

    /// <summary>
    /// Records the exact startup type and recovery actions before they are changed, so Enable puts
    /// back what this machine actually had rather than a hardcoded guess at the Windows default.
    /// </summary>
    private static void BackupServiceState(string service)
    {
        using var source = Registry.LocalMachine.OpenSubKey(ServicesRoot + service, false);
        if (source is null)
            return;

        using var backup = Registry.LocalMachine.CreateSubKey(BackupKey);
        if (backup is null)
            return;

        if (backup.GetValue($"{service}.Start") is null && source.GetValue("Start") is int start)
        {
            backup.SetValue($"{service}.Start", start, RegistryValueKind.DWord);
            backup.SetValue(
                $"{service}.Delayed",
                source.GetValue("DelayedAutostart") is int d && d == 1 ? 1 : 0,
                RegistryValueKind.DWord
            );
        }

        if (backup.GetValue(service) is null && source.GetValue("FailureActions") is byte[] blob)
            backup.SetValue(service, blob, RegistryValueKind.Binary);
    }

    private static (int Start, bool Delayed)? GetBackedUpState(string service)
    {
        using var backup = Registry.LocalMachine.OpenSubKey(BackupKey, false);
        if (backup?.GetValue($"{service}.Start") is not int start)
            return null;

        return (start, backup.GetValue($"{service}.Delayed") is int d && d == 1);
    }

    private static void ClearBackedUpState(string service)
    {
        using var backup = Registry.LocalMachine.OpenSubKey(BackupKey, true);
        if (backup is null)
            return;

        backup.DeleteValue($"{service}.Start", false);
        backup.DeleteValue($"{service}.Delayed", false);
    }

    private static void RestoreFailureActions(string service)
    {
        using var backup = Registry.LocalMachine.OpenSubKey(BackupKey, true);
        if (backup?.GetValue(service) is not byte[] blob)
            return;

        using (var key = Registry.LocalMachine.OpenSubKey(ServicesRoot + service, true))
            key?.SetValue("FailureActions", blob, RegistryValueKind.Binary);

        backup.DeleteValue(service, false);
    }

    private static void ClearFailureActions(string service) =>
        RunSc("failure", service, "reset=", "0", "actions=", "");

    private static string StartText(int start, bool delayed) => start switch
    {
        0 => "Boot",
        1 => "System",
        2 => delayed ? "Automatic (delayed)" : "Automatic",
        3 => "Manual",
        4 => "Disabled",
        _ => $"Unknown ({start})",
    };

    private static void RunSc(params string[] arguments)
    {
        var info = new ProcessStartInfo
        {
            FileName = "sc.exe",
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };

        foreach (var argument in arguments)
            info.ArgumentList.Add(argument);

        using var p = Process.Start(info);
        p?.WaitForExit(15000);
    }
}
