using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;

namespace WinUtils.Services;

public sealed record IconCacheState(int Files, string Size);

public sealed record IconCacheResult(int Deleted, string Size, int Skipped);

// Explorer keeps every icon and thumbnail it has drawn in a set of .db files under
// %LOCALAPPDATA%. When an entry goes stale the shell keeps serving the cached bitmap
// instead of re-reading the file, which is how a picture ends up with a blank or wrong
// icon on the desktop. Explorer holds these files open, so the only reliable repair is
// to stop the shell, delete the caches, and let it rebuild them on the next start.
public static class IconCacheService
{
    private const int DeleteAttempts = 25;
    private const int DeleteRetryDelay = 100;
    private const int ExplorerExitTimeout = 5000;
    private const uint ShellChangeAssociations = 0x08000000;
    private const uint ShellChangeIdList = 0x0000;

    private static string LocalAppData =>
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);

    private static string CacheDirectory => Path.Combine(LocalAppData, "Microsoft", "Windows", "Explorer");

    public static IconCacheState Scan()
    {
        int files = 0;
        long bytes = 0;

        foreach (string path in CacheFiles())
        {
            try
            {
                var info = new FileInfo(path);
                if (!info.Exists)
                    continue;

                files++;
                bytes += info.Length;
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        return new IconCacheState(files, FormatSize(bytes));
    }

    public static IconCacheResult Rebuild()
    {
        // Snapshot the sizes first — once Explorer is down we still want to report how
        // much the caches were holding, even for files that get recreated immediately.
        var targets = new List<(string Path, long Length)>();

        foreach (string path in CacheFiles())
        {
            try
            {
                var info = new FileInfo(path);
                if (info.Exists)
                    targets.Add((path, info.Length));
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        StopExplorer();

        int deleted = 0;
        int skipped = 0;
        long freed = 0;

        try
        {
            foreach ((string path, long length) in targets)
            {
                if (TryDelete(path))
                {
                    deleted++;
                    freed += length;
                }
                else
                {
                    skipped++;
                }
            }
        }
        finally
        {
            StartExplorer();
        }

        SHChangeNotify(ShellChangeAssociations, ShellChangeIdList, 0, 0);

        return new IconCacheResult(deleted, FormatSize(freed), skipped);
    }

    private static IEnumerable<string> CacheFiles()
    {
        // iconcache_*.db holds shell icons; thumbcache_*.db holds the picture and video
        // thumbnails, which is the one that matters for a .jpeg showing up blank.
        if (Directory.Exists(CacheDirectory))
        {
            foreach (string pattern in new[] { "iconcache*.db", "thumbcache*.db" })
            {
                string[] matches;

                try
                {
                    matches = Directory.GetFiles(CacheDirectory, pattern);
                }
                catch (IOException)
                {
                    continue;
                }
                catch (UnauthorizedAccessException)
                {
                    continue;
                }

                foreach (string path in matches)
                    yield return path;
            }
        }

        // Pre-Windows 8 location, still present on upgraded installs.
        string legacy = Path.Combine(LocalAppData, "IconCache.db");
        if (File.Exists(legacy))
            yield return legacy;
    }

    // Windows relaunches the shell on its own (AutoRestartShell), so a cache file can be
    // re-locked while we are still deleting. Retry briefly rather than giving up.
    private static bool TryDelete(string path)
    {
        for (int attempt = 0; attempt < DeleteAttempts; attempt++)
        {
            try
            {
                File.SetAttributes(path, FileAttributes.Normal);
                File.Delete(path);
                return true;
            }
            catch (FileNotFoundException)
            {
                return true;
            }
            catch (DirectoryNotFoundException)
            {
                return true;
            }
            catch (IOException)
            {
                Thread.Sleep(DeleteRetryDelay);
            }
            catch (UnauthorizedAccessException)
            {
                Thread.Sleep(DeleteRetryDelay);
            }
        }

        return false;
    }

    private static void StopExplorer()
    {
        foreach (Process process in Process.GetProcessesByName("explorer"))
        {
            try
            {
                process.Kill();
                process.WaitForExit(ExplorerExitTimeout);
            }
            catch (InvalidOperationException) { }
            catch (System.ComponentModel.Win32Exception) { }
            finally
            {
                process.Dispose();
            }
        }
    }

    private static void StartExplorer()
    {
        // Only start it ourselves if AutoRestartShell hasn't already brought it back,
        // to avoid opening a stray folder window.
        Thread.Sleep(1500);

        if (Process.GetProcessesByName("explorer").Length > 0)
            return;

        try
        {
            Process.Start(new ProcessStartInfo { FileName = "explorer.exe", UseShellExecute = true });
        }
        catch (System.ComponentModel.Win32Exception)
        {
            // Nothing more we can do; a sign-out will restore the shell.
        }
    }

    private static string FormatSize(long bytes)
    {
        string[] units = { "B", "KB", "MB", "GB" };
        double value = bytes;
        int unit = 0;

        while (value >= 1024 && unit < units.Length - 1)
        {
            value /= 1024;
            unit++;
        }

        return $"{value:0.#} {units[unit]}";
    }

    [DllImport("shell32.dll")]
    private static extern void SHChangeNotify(uint eventId, uint flags, nint item1, nint item2);
}
