using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using Microsoft.Win32;

namespace WinUtils.Services;

/// <summary>
/// Ownership and privilege helpers for registry keys and files that Windows Resource Protection
/// hands to TrustedInstaller, where an elevated administrator alone is still denied write access.
/// </summary>
internal static class SystemAccess
{
    private const string TrustedInstallerSid =
        "S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464";

    private static readonly SecurityIdentifier Administrators = new(WellKnownSidType.BuiltinAdministratorsSid, null);
    private static readonly SecurityIdentifier LocalSystem = new(WellKnownSidType.LocalSystemSid, null);

    private const int TOKEN_ADJUST_PRIVILEGES = 0x0020;
    private const int TOKEN_QUERY = 0x0008;
    private const int SE_PRIVILEGE_ENABLED = 0x0002;

    [StructLayout(LayoutKind.Sequential)]
    private struct LUID
    {
        public uint LowPart;
        public int HighPart;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct TOKEN_PRIVILEGES
    {
        public int PrivilegeCount;
        public LUID Luid;
        public int Attributes;
    }

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool OpenProcessToken(IntPtr process, int access, out IntPtr token);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool LookupPrivilegeValue(string? system, string name, out LUID luid);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool AdjustTokenPrivileges(
        IntPtr token,
        bool disableAll,
        ref TOKEN_PRIVILEGES newState,
        int bufferLength,
        IntPtr previousState,
        IntPtr returnLength
    );

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr handle);

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentProcess();

    private static readonly HashSet<string> Enabled = new(StringComparer.OrdinalIgnoreCase);

    public static bool EnablePrivilege(string name)
    {
        lock (Enabled)
        {
            if (Enabled.Contains(name))
                return true;
        }

        if (!OpenProcessToken(GetCurrentProcess(), TOKEN_ADJUST_PRIVILEGES | TOKEN_QUERY, out var token))
            return false;

        try
        {
            if (!LookupPrivilegeValue(null, name, out var luid))
                return false;

            var privileges = new TOKEN_PRIVILEGES
            {
                PrivilegeCount = 1,
                Luid = luid,
                Attributes = SE_PRIVILEGE_ENABLED,
            };

            if (!AdjustTokenPrivileges(token, false, ref privileges, 0, IntPtr.Zero, IntPtr.Zero))
                return false;

            if (Marshal.GetLastWin32Error() != 0)
                return false;

            lock (Enabled)
                Enabled.Add(name);
            return true;
        }
        finally
        {
            CloseHandle(token);
        }
    }

    public static void EnableOwnershipPrivileges()
    {
        EnablePrivilege("SeTakeOwnershipPrivilege");
        EnablePrivilege("SeRestorePrivilege");
        EnablePrivilege("SeBackupPrivilege");
        EnablePrivilege("SeSecurityPrivilege");
    }

    /// <summary>
    /// Makes a WRP-protected machine registry key writable by Administrators. Returns false when the
    /// key does not exist; throws when ownership or the access rule cannot be applied.
    /// </summary>
    public static bool TakeRegistryOwnership(string subKeyPath)
    {
        EnableOwnershipPrivileges();

        using (var probe = Registry.LocalMachine.OpenSubKey(subKeyPath, false))
        {
            if (probe is null)
                return false;
        }

        using (
            var key = Registry.LocalMachine.OpenSubKey(
                subKeyPath,
                RegistryKeyPermissionCheck.ReadWriteSubTree,
                RegistryRights.TakeOwnership
            )
        )
        {
            if (key is null)
                return false;

            var security = key.GetAccessControl(AccessControlSections.Owner);
            security.SetOwner(Administrators);
            key.SetAccessControl(security);
        }

        using (
            var key = Registry.LocalMachine.OpenSubKey(
                subKeyPath,
                RegistryKeyPermissionCheck.ReadWriteSubTree,
                RegistryRights.ChangePermissions | RegistryRights.ReadPermissions
            )
        )
        {
            if (key is null)
                return false;

            var security = key.GetAccessControl(AccessControlSections.Access);
            security.SetAccessRule(
                new RegistryAccessRule(
                    Administrators,
                    RegistryRights.FullControl,
                    InheritanceFlags.ContainerInherit,
                    PropagationFlags.None,
                    AccessControlType.Allow
                )
            );
            key.SetAccessControl(security);
        }

        return true;
    }

    /// <summary>
    /// Blocks LocalSystem from rewriting a key. This is what stops the update self-heal components,
    /// which run as SYSTEM, from reverting a disabled service back to its default startup type.
    /// </summary>
    public static void DenySystemWrite(string subKeyPath)
    {
        EnableOwnershipPrivileges();

        using var key = Registry.LocalMachine.OpenSubKey(
            subKeyPath,
            RegistryKeyPermissionCheck.ReadWriteSubTree,
            RegistryRights.ChangePermissions | RegistryRights.ReadPermissions
        );
        if (key is null)
            return;

        var security = key.GetAccessControl(AccessControlSections.Access);
        security.SetAccessRule(
            new RegistryAccessRule(
                LocalSystem,
                RegistryRights.SetValue | RegistryRights.CreateSubKey | RegistryRights.Delete,
                InheritanceFlags.None,
                PropagationFlags.None,
                AccessControlType.Deny
            )
        );
        key.SetAccessControl(security);
    }

    public static bool HasSystemDeny(string subKeyPath)
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(
                subKeyPath,
                RegistryKeyPermissionCheck.ReadSubTree,
                RegistryRights.ReadPermissions
            );
            if (key is null)
                return false;

            var rules = key.GetAccessControl(AccessControlSections.Access)
                .GetAccessRules(true, false, typeof(SecurityIdentifier));

            foreach (RegistryAccessRule rule in rules)
            {
                if (rule.AccessControlType == AccessControlType.Deny && rule.IdentityReference.Equals(LocalSystem))
                    return true;
            }
        }
        catch
        {
        }

        return false;
    }

    /// <summary>Reverses <see cref="DenySystemWrite"/> and hands the key back to TrustedInstaller.</summary>
    public static void RestoreSystemAccess(string subKeyPath)
    {
        EnableOwnershipPrivileges();

        using (
            var key = Registry.LocalMachine.OpenSubKey(
                subKeyPath,
                RegistryKeyPermissionCheck.ReadWriteSubTree,
                RegistryRights.ChangePermissions | RegistryRights.ReadPermissions
            )
        )
        {
            if (key is null)
                return;

            var security = key.GetAccessControl(AccessControlSections.Access);
            var rules = security.GetAccessRules(true, false, typeof(SecurityIdentifier));

            foreach (RegistryAccessRule rule in rules)
            {
                if (rule.AccessControlType == AccessControlType.Deny && rule.IdentityReference.Equals(LocalSystem))
                    security.RemoveAccessRuleSpecific(rule);
            }

            security.SetAccessRule(
                new RegistryAccessRule(
                    LocalSystem,
                    RegistryRights.FullControl,
                    InheritanceFlags.ContainerInherit,
                    PropagationFlags.None,
                    AccessControlType.Allow
                )
            );
            key.SetAccessControl(security);
        }

        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(
                subKeyPath,
                RegistryKeyPermissionCheck.ReadWriteSubTree,
                RegistryRights.TakeOwnership
            );
            if (key is null)
                return;

            var security = key.GetAccessControl(AccessControlSections.Owner);
            security.SetOwner(new SecurityIdentifier(TrustedInstallerSid));
            key.SetAccessControl(security);
        }
        catch
        {
            // Ownership stays with Administrators; the key is writable either way.
        }
    }

    /// <summary>Grants Administrators full control of a WRP-protected file, e.g. a scheduled task definition.</summary>
    public static bool TakeFileOwnership(string path)
    {
        EnableOwnershipPrivileges();

        if (!File.Exists(path))
            return false;

        var file = new FileInfo(path);

        try
        {
            var owner = file.GetAccessControl(AccessControlSections.Owner);
            owner.SetOwner(Administrators);
            file.SetAccessControl(owner);
        }
        catch (Exception e) when (e is UnauthorizedAccessException or InvalidOperationException or Win32Exception)
        {
            return false;
        }

        var security = file.GetAccessControl(AccessControlSections.Access);
        security.SetAccessRule(
            new FileSystemAccessRule(Administrators, FileSystemRights.FullControl, AccessControlType.Allow)
        );
        file.SetAccessControl(security);
        return true;
    }
}
