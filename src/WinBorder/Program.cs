using System.Runtime.InteropServices;
using WindowBorderProtocol;

namespace WinBorder;

internal static unsafe class Program
{
    private const int ErrorAlreadyExists = 183;
    private const uint EventModifyState = 0x0002;
    private const uint EventSystemForeground = 0x0003;
    private const uint EventObjectShow = 0x8002;
    private const uint EventObjectUncloaked = 0x8018;
    private const int ObjectIdWindow = 0;
    private const uint WinEventOutOfContext = 0x0000;
    private const uint WinEventSkipOwnProcess = 0x0002;
    private const uint DwmWindowAttributeBorderColor = 34;
    private const uint DwmColorNone = 0xFFFFFFFE;
    private const uint DwmColorDefault = 0xFFFFFFFF;
    private const uint Infinite = 0xFFFFFFFF;
    private const uint QueueStatusAllInput = 0x04FF;
    private const uint WaitObject0 = 0;
    private const uint WaitFailed = 0xFFFFFFFF;
    private const uint MessageWaitInputAvailable = 0x0004;
    private const uint PeekMessageRemove = 0x0001;
    private const uint WindowMessageQuit = 0x0012;

    private const uint CreateWaitableTimerHighResolution = 0x0002;
    private const uint TimerAllAccess = 0x1F0003;
    private const uint TimerResolutionMilliseconds = 1;
    private const int ClassNameCapacity = 32;
    private const string MenuClassName = "#32768";
    private const string TooltipClassName = "tooltips_class32";

    // Gaps between re-clearing passes after an activation, in 100ns units (negative =
    // relative). DWM re-applies a window's active border a frame or two after the
    // foreground change, so a single immediate pass loses the race and the border
    // sticks until the next activation. Back off across ~400ms to cover slow apps
    // without sweeping every window continuously.
    private static readonly long[] BurstSchedule =
    {
        -50_000, // 5ms
        -100_000, // 10ms
        -250_000, // 25ms
        -500_000, // 50ms
        -1_000_000, // 100ms
        -2_000_000, // 200ms
        -4_000_000, // 400ms
    };

    private static nint _burstEvent;
    private static nint _workerStopEvent;
    private static Thread? _worker;

    private static int Main(string[] args)
    {
        if (HasArgument(args, "--stop"))
        {
            StopRunningInstance();
            SetAllBorders(DwmColorDefault);
            return 0;
        }

        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000))
            return 2;

        nint mutex = Native.CreateMutex(0, true, Protocol.MutexName);
        if (mutex == 0)
            return 1;

        if (Marshal.GetLastPInvokeError() == ErrorAlreadyExists)
        {
            Native.CloseHandle(mutex);
            return 0;
        }

        nint stopEvent = 0;
        nint readyEvent = 0;
        nint foregroundHook = 0;
        nint showHook = 0;
        nint uncloakHook = 0;

        try
        {
            stopEvent = Native.CreateEvent(0, true, false, Protocol.StopEventName);
            _workerStopEvent = Native.CreateEvent(0, true, false, null);
            _burstEvent = Native.CreateEvent(0, false, false, null);
            if (stopEvent == 0 || _workerStopEvent == 0 || _burstEvent == 0)
                return 1;

            foregroundHook = HookEvent(EventSystemForeground);
            showHook = HookEvent(EventObjectShow);
            uncloakHook = HookEvent(EventObjectUncloaked);

            if (foregroundHook == 0 || showHook == 0 || uncloakHook == 0)
                return 1;

            _worker = new Thread(BurstWorker) { IsBackground = true };
            _worker.Start();

            SetAllBorders(DwmColorNone);
            readyEvent = Native.CreateEvent(0, true, true, Protocol.ReadyEventName);
            if (readyEvent == 0)
                return 1;

            WaitForStop(stopEvent);
            return 0;
        }
        finally
        {
            Native.SetEvent(_workerStopEvent);
            _worker?.Join();

            SetAllBorders(DwmColorDefault);

            if (uncloakHook != 0)
                Native.UnhookWinEvent(uncloakHook);

            if (showHook != 0)
                Native.UnhookWinEvent(showHook);

            if (foregroundHook != 0)
                Native.UnhookWinEvent(foregroundHook);

            if (stopEvent != 0)
                Native.CloseHandle(stopEvent);

            if (readyEvent != 0)
                Native.CloseHandle(readyEvent);

            if (_burstEvent != 0)
                Native.CloseHandle(_burstEvent);

            if (_workerStopEvent != 0)
                Native.CloseHandle(_workerStopEvent);

            Native.ReleaseMutex(mutex);
            Native.CloseHandle(mutex);
        }
    }

    private static bool HasArgument(string[] args, string expected)
    {
        foreach (string value in args)
        {
            if (string.Equals(value, expected, StringComparison.OrdinalIgnoreCase))
                return true;
        }

        return false;
    }

    private static void StopRunningInstance()
    {
        nint stopEvent = Native.OpenEvent(EventModifyState, false, Protocol.StopEventName);
        if (stopEvent == 0)
            return;

        Native.SetEvent(stopEvent);
        Native.CloseHandle(stopEvent);
    }

    private static nint HookEvent(uint eventId)
    {
        return Native.SetWinEventHook(
            eventId,
            eventId,
            0,
            &OnWinEvent,
            0,
            0,
            WinEventOutOfContext | WinEventSkipOwnProcess
        );
    }

    private static void WaitForStop(nint stopEvent)
    {
        nint* handles = stackalloc nint[1];
        handles[0] = stopEvent;

        while (true)
        {
            uint result = Native.MsgWaitForMultipleObjectsEx(
                1,
                handles,
                Infinite,
                QueueStatusAllInput,
                MessageWaitInputAvailable
            );

            if (result == WaitObject0 || result == WaitFailed)
                return;

            if (result != WaitObject0 + 1)
                continue;

            while (Native.PeekMessage(out Message message, 0, 0, 0, PeekMessageRemove))
            {
                if (message.Id == WindowMessageQuit)
                    return;

                Native.TranslateMessage(ref message);
                Native.DispatchMessage(ref message);
            }
        }
    }

    private static void BurstWorker()
    {
        nint timer = Native.CreateWaitableTimerEx(0, 0, CreateWaitableTimerHighResolution, TimerAllAccess);
        if (timer == 0)
            timer = Native.CreateWaitableTimerEx(0, 0, 0, TimerAllAccess);

        nint* handles = stackalloc nint[2];
        handles[0] = _workerStopEvent;
        handles[1] = _burstEvent;

        while (true)
        {
            uint wait = Native.WaitForMultipleObjects(2, handles, false, Infinite);
            if (wait != WaitObject0 + 1)
                break;

            RunBurst(timer);
        }

        if (timer != 0)
            Native.CloseHandle(timer);
    }

    private static void RunBurst(nint timer)
    {
        nint* handles = stackalloc nint[3];
        handles[0] = _workerStopEvent;
        handles[1] = timer;
        handles[2] = _burstEvent;

        Native.TimeBeginPeriod(TimerResolutionMilliseconds);

        try
        {
            bool restart = true;

            while (restart)
            {
                restart = false;

                foreach (long delay in BurstSchedule)
                {
                    SetAllBorders(DwmColorNone);

                    if (timer == 0)
                        continue;

                    long due = delay;
                    Native.SetWaitableTimer(timer, &due, 0, 0, 0, false);

                    uint wait = Native.WaitForMultipleObjects(3, handles, false, Infinite);

                    if (wait == WaitObject0)
                        return;

                    // A new activation landed mid-burst — restart the schedule so the
                    // window that just came forward gets the full set of passes instead
                    // of only whatever is left of the previous one.
                    if (wait == WaitObject0 + 2)
                    {
                        restart = true;
                        break;
                    }
                }
            }
        }
        finally
        {
            Native.TimeEndPeriod(TimerResolutionMilliseconds);
        }
    }

    private static void SetAllBorders(uint color)
    {
        Native.EnumWindows(color == DwmColorNone ? &RemoveBorder : &RestoreBorder, 0);
    }

    [UnmanagedCallersOnly]
    private static int RemoveBorder(nint window, nint lParam)
    {
        if (!IsSystemPopup(window))
            SetBorder(window, DwmColorNone);

        return 1;
    }

    [UnmanagedCallersOnly]
    private static int RestoreBorder(nint window, nint lParam)
    {
        if (!IsSystemPopup(window))
            SetBorder(window, DwmColorDefault);

        return 1;
    }

    // Menus and tooltips must be left alone. DWM already gives them a subtle two
    // pixel border, and writing DWMWA_BORDER_COLOR to one of these windows -- even
    // DWMWA_COLOR_NONE -- replaces that with a single bright edge instead of
    // removing it, which reads as a white outline around the context menu. It looks
    // intermittent because it only lands when a sweep coincides with the menu being
    // on screen.
    private static bool IsSystemPopup(nint window)
    {
        char* buffer = stackalloc char[ClassNameCapacity];
        int length = Native.GetClassName(window, buffer, ClassNameCapacity);
        if (length <= 0)
            return false;

        var name = new ReadOnlySpan<char>(buffer, length);
        return name.Equals(MenuClassName, StringComparison.Ordinal)
            || name.Equals(TooltipClassName, StringComparison.OrdinalIgnoreCase);
    }

    [UnmanagedCallersOnly]
    private static void OnWinEvent(
        nint hook,
        uint eventType,
        nint window,
        int objectId,
        int childId,
        uint threadId,
        uint time
    )
    {
        if (window == 0 || objectId != ObjectIdWindow || childId != 0)
            return;

        if (eventType == EventSystemForeground)
        {
            SetAllBorders(DwmColorNone);
            Native.SetEvent(_burstEvent);
            return;
        }

        if (!IsSystemPopup(window))
            SetBorder(window, DwmColorNone);
    }

    private static void SetBorder(nint window, uint color)
    {
        Native.DwmSetWindowAttribute(window, DwmWindowAttributeBorderColor, &color, sizeof(uint));
    }
}
