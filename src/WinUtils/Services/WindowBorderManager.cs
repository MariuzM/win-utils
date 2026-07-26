using System.Diagnostics;
using System.IO;
using System.Security.Principal;
using System.Text;
using Microsoft.Win32;
using WindowBorderProtocol;

namespace WinUtils.Services;

public sealed record WindowBorderState(bool Supported, bool Enabled, bool Running, bool HelperAvailable);

public static class WindowBorderManager
{
    private const string TaskName = "WinUtilsWindowBorders";
    private const string LegacyRunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string LegacyRunValue = "WinUtilsWindowBorders";

    public static WindowBorderState GetState()
    {
        bool supported = OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000);
        bool running = IsRunning();
        bool registered = TaskExists() || LegacyRunValueExists();

        return new WindowBorderState(supported, registered || running, running, File.Exists(HelperPath));
    }

    public static void SetEnabled(bool enabled)
    {
        if (enabled)
            Enable();
        else
            Disable();
    }

    private static string HelperPath => Path.Combine(AppContext.BaseDirectory, Protocol.HelperFileName);

    private static void Enable()
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000))
            throw new PlatformNotSupportedException("Window border removal requires Windows 11.");

        if (!File.Exists(HelperPath))
            throw new FileNotFoundException($"{Protocol.HelperFileName} was not found beside WinUtils.exe.");

        if (!IsReady())
            StartAndWaitForReady();

        try
        {
            RegisterLogonTask();
            DeleteLegacyRunValue();
        }
        catch
        {
            SignalStop();
            throw;
        }
    }

    private static void Disable()
    {
        RunScheduledTasks($"/Delete /TN \"{TaskName}\" /F");
        DeleteLegacyRunValue();

        if (SignalStop())
        {
            WaitForStopped();
            return;
        }

        if (!File.Exists(HelperPath))
            return;

        using Process? process = Process.Start(
            new ProcessStartInfo
            {
                FileName = HelperPath,
                UseShellExecute = false,
                CreateNoWindow = true,
                ArgumentList = { "--stop" },
            }
        );

        if (process is null || !process.WaitForExit(3000) || process.ExitCode != 0)
            throw new InvalidOperationException("The window border helper could not restore the Windows default.");
    }

    private static void RegisterLogonTask()
    {
        string user = WindowsIdentity.GetCurrent().Name;
        string xml = $"""
            <?xml version="1.0" encoding="UTF-16"?>
            <Task version="1.2" xmlns="http://schemas.microsoft.com/windows/2004/02/mit/task">
              <Triggers>
                <LogonTrigger>
                  <Enabled>true</Enabled>
                  <UserId>{Escape(user)}</UserId>
                </LogonTrigger>
              </Triggers>
              <Principals>
                <Principal id="Author">
                  <UserId>{Escape(user)}</UserId>
                  <LogonType>InteractiveToken</LogonType>
                  <RunLevel>HighestAvailable</RunLevel>
                </Principal>
              </Principals>
              <Settings>
                <MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>
                <DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>
                <StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>
                <StartWhenAvailable>true</StartWhenAvailable>
                <ExecutionTimeLimit>PT0S</ExecutionTimeLimit>
                <RestartOnFailure>
                  <Interval>PT1M</Interval>
                  <Count>3</Count>
                </RestartOnFailure>
              </Settings>
              <Actions Context="Author">
                <Exec>
                  <Command>{Escape(HelperPath)}</Command>
                </Exec>
              </Actions>
            </Task>
            """;

        string xmlPath = Path.Combine(Path.GetTempPath(), "WinUtilsWindowBorders.xml");
        File.WriteAllText(xmlPath, xml, Encoding.Unicode);

        try
        {
            (int code, string output) = RunScheduledTasks($"/Create /TN \"{TaskName}\" /XML \"{xmlPath}\" /F");
            if (code != 0)
                throw new InvalidOperationException(
                    $"Sign-in registration failed — schtasks exited with code {code}: {output.Trim()}"
                );
        }
        finally
        {
            File.Delete(xmlPath);
        }
    }

    private static string Escape(string value)
    {
        return value.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;");
    }

    private static bool TaskExists()
    {
        return RunScheduledTasks($"/Query /TN \"{TaskName}\"").Code == 0;
    }

    private static bool LegacyRunValueExists()
    {
        using RegistryKey? key = Registry.CurrentUser.OpenSubKey(LegacyRunKey, false);
        return key?.GetValue(LegacyRunValue) is string;
    }

    private static void DeleteLegacyRunValue()
    {
        using RegistryKey? key = Registry.CurrentUser.OpenSubKey(LegacyRunKey, true);
        key?.DeleteValue(LegacyRunValue, false);
    }

    private static (int Code, string Output) RunScheduledTasks(string arguments)
    {
        using var process = Process.Start(
            new ProcessStartInfo
            {
                FileName = "schtasks.exe",
                Arguments = arguments,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            }
        );

        if (process is null)
            return (-1, "schtasks.exe could not be started");

        string output = process.StandardOutput.ReadToEnd() + process.StandardError.ReadToEnd();
        if (!process.WaitForExit(10000))
        {
            process.Kill();
            return (-1, "schtasks.exe did not finish");
        }

        return (process.ExitCode, output);
    }

    private static void StartAndWaitForReady()
    {
        using Process? process = Process.Start(
            new ProcessStartInfo
            {
                FileName = HelperPath,
                UseShellExecute = false,
                CreateNoWindow = true,
            }
        );

        if (process is null)
            throw new InvalidOperationException("The window border helper could not be started.");

        var timeout = Stopwatch.StartNew();

        while (timeout.ElapsedMilliseconds < 15000)
        {
            if (IsReady())
                return;

            if (process.HasExited)
                break;

            Thread.Sleep(20);
        }

        if (process.HasExited && process.ExitCode != 0)
            throw new InvalidOperationException(
                $"The window border helper exited with code {process.ExitCode}."
            );

        if (process.HasExited)
            throw new InvalidOperationException(
                "The window border helper exited without becoming ready — another instance may be stopping."
            );

        try
        {
            process.Kill();
        }
        catch (InvalidOperationException) { }
        catch (System.ComponentModel.Win32Exception) { }

        throw new InvalidOperationException("The window border helper did not start within 15 seconds.");
    }

    private static bool SignalStop()
    {
        try
        {
            if (!EventWaitHandle.TryOpenExisting(Protocol.StopEventName, out EventWaitHandle? stopEvent))
                return false;

            using (stopEvent)
                stopEvent.Set();

            return true;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
        catch (WaitHandleCannotBeOpenedException)
        {
            return false;
        }
    }

    private static bool IsRunning()
    {
        return EventExists(Protocol.StopEventName, true);
    }

    private static bool IsReady()
    {
        return EventExists(Protocol.ReadyEventName, false);
    }

    private static bool EventExists(string name, bool accessDeniedMeansExists)
    {
        try
        {
            if (!EventWaitHandle.TryOpenExisting(name, out EventWaitHandle? handle))
                return false;

            handle.Dispose();
            return true;
        }
        catch (UnauthorizedAccessException)
        {
            return accessDeniedMeansExists;
        }
        catch (WaitHandleCannotBeOpenedException)
        {
            return false;
        }
    }

    private static void WaitForStopped()
    {
        var timeout = Stopwatch.StartNew();

        while (timeout.ElapsedMilliseconds < 3000)
        {
            if (!IsRunning())
                return;

            Thread.Sleep(20);
        }

        throw new InvalidOperationException("The window border helper did not stop within three seconds.");
    }
}
