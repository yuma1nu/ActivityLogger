using System.ComponentModel;
using System.Runtime.InteropServices;

namespace ActivityLogger;

internal sealed class WindowsMonitor : NativeWindow, IDisposable
{
    private const uint ForegroundEvent = 0x0003;
    private const uint NameChangeEvent = 0x800C;
    private const int PowerBroadcast = 0x0218;
    private const int SessionChange = 0x02B1;
    private const int EndSession = 0x0016;
    private readonly Native.WinEventCallback _callback;
    private readonly nint _foregroundHook;
    private readonly nint _nameHook;
    private bool _sessionRegistered;

    internal event Action<nint>? ForegroundChanged;
    internal event Action<int>? SessionChanged;
    internal event Action<bool>? SleepChanged;
    internal event Action? SessionEnding;

    internal WindowsMonitor()
    {
        CreateHandle(new CreateParams());
        TryRegisterSessionNotifications();
        _callback = OnWinEvent;
        _foregroundHook = Native.SetWinEventHook(ForegroundEvent, ForegroundEvent, 0, _callback, 0, 0, 0);
        _nameHook = Native.SetWinEventHook(NameChangeEvent, NameChangeEvent, 0, _callback, 0, 0, 0);
    }

    internal void TryRegisterSessionNotifications()
    {
        if (!_sessionRegistered)
        {
            _sessionRegistered = Native.WTSRegisterSessionNotification(Handle, 0);
        }
    }

    protected override void WndProc(ref Message message)
    {
        switch (message.Msg)
        {
            case SessionChange:
                SessionChanged?.Invoke(message.WParam.ToInt32());
                break;
            case PowerBroadcast when message.WParam == 4: // PBT_APMSUSPEND
                SleepChanged?.Invoke(true);
                message.Result = 1;
                return;
            case PowerBroadcast when message.WParam == 18: // PBT_APMRESUMEAUTOMATIC
                SleepChanged?.Invoke(false);
                message.Result = 1;
                return;
            case EndSession when message.WParam != 0:
                SessionEnding?.Invoke();
                break;
        }

        base.WndProc(ref message);
    }

    private void OnWinEvent(nint hook, uint type, nint window, int objectId, int childId, uint thread, uint time)
    {
        if (window != 0 && objectId == 0 && childId == 0 &&
            (type == ForegroundEvent || window == Native.GetForegroundWindow()))
        {
            ForegroundChanged?.Invoke(window);
        }
    }

    public void Dispose()
    {
        if (_nameHook != 0)
        {
            Native.UnhookWinEvent(_nameHook);
        }

        if (_foregroundHook != 0)
        {
            Native.UnhookWinEvent(_foregroundHook);
        }

        if (_sessionRegistered)
        {
            Native.WTSUnRegisterSessionNotification(Handle);
        }

        DestroyHandle();
    }
}

internal sealed class WindowProbe
{
    private record ProcessIdentity(nint Window, uint Owner, uint ProcessId, string App, string Executable);

    private readonly Dictionary<string, string> _appNames = new(StringComparer.OrdinalIgnoreCase);
    private ProcessIdentity? _lastProcess;

    internal WindowActivity? Read(nint window, HashSet<string> hiddenTitles)
    {
        if (window == 0 || Native.GetWindowThreadProcessId(window, out uint owner) == 0)
        {
            return null;
        }

        if (_lastProcess is null || _lastProcess.Window != window || _lastProcess.Owner != owner ||
            _lastProcess.Executable.Equals("ApplicationFrameHost.exe", StringComparison.OrdinalIgnoreCase))
        {
            _lastProcess = IdentifyProcess(window, owner);
        }

        bool hideTitle = hiddenTitles.Contains(_lastProcess.Executable) ||
            (_lastProcess.Executable.Length == 0 && hiddenTitles.Count > 0);
        string title = hideTitle ? "" : ReadTitle(window);
        return new(window, _lastProcess.ProcessId, _lastProcess.App, _lastProcess.Executable, title);
    }

    private ProcessIdentity IdentifyProcess(nint window, uint owner)
    {
        uint processId = owner;
        string? path = Native.ProcessPath(processId);
        if (string.Equals(Path.GetFileName(path), "ApplicationFrameHost.exe", StringComparison.OrdinalIgnoreCase))
        {
            Native.EnumChildWindows(window, (child, _) =>
            {
                Native.GetWindowThreadProcessId(child, out uint childProcess);
                if (childProcess == 0 || childProcess == owner || !IsAppFrameChild(child))
                {
                    return true;
                }

                string? childPath = Native.ProcessPath(childProcess);
                if (childPath is null)
                {
                    return true;
                }

                processId = childProcess;
                path = childPath;
                return false;
            }, 0);
        }

        if (path is null)
        {
            return new(window, owner, processId, "", "");
        }

        string executable = Path.GetFileName(path);
        if (!_appNames.TryGetValue(path, out string? app))
        {
            app = Path.GetFileNameWithoutExtension(executable);
            try
            {
                string? description = System.Diagnostics.FileVersionInfo.GetVersionInfo(path).FileDescription;
                if (!string.IsNullOrWhiteSpace(description))
                {
                    app = description;
                }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or Win32Exception)
            {
                // Process binaries can disappear between opening the process and reading version info.
            }

            if (_appNames.Count >= 256)
            {
                _appNames.Clear();
            }

            _appNames[path] = app;
        }

        return new(window, owner, processId, app, executable);
    }

    private static unsafe bool IsAppFrameChild(nint child)
    {
        char* name = stackalloc char[64];
        int length = Native.GetClassNameW(child, name, 64);
        return new ReadOnlySpan<char>(name, length).SequenceEqual("Windows.UI.Core.CoreWindow");
    }

    private static unsafe string ReadTitle(nint window)
    {
        int capacity = Math.Clamp(Native.GetWindowTextLengthW(window) + 1, 256, 32768);
        Span<char> buffer = capacity <= 512 ? stackalloc char[capacity] : new char[capacity];
        fixed (char* text = buffer)
        {
            return new string(buffer[..Native.GetWindowTextW(window, text, capacity)]);
        }
    }
}

internal static partial class Native
{
    internal delegate void WinEventCallback(nint hook, uint type, nint window, int objectId, int childId, uint thread, uint time);
    internal delegate bool EnumWindowCallback(nint window, nint state);

    [StructLayout(LayoutKind.Sequential)]
    private struct LastInputInfo
    {
        internal uint Size;
        internal uint Time;
    }

    internal static TimeSpan? IdleFor(ulong tick)
    {
        var info = new LastInputInfo { Size = (uint)Marshal.SizeOf<LastInputInfo>() };
        if (!GetLastInputInfo(ref info))
        {
            return null;
        }

        uint elapsed = unchecked((uint)tick - info.Time);
        return elapsed > int.MaxValue ? null : TimeSpan.FromMilliseconds(elapsed);
    }

    internal static unsafe string? ProcessPath(uint processId)
    {
        const uint QueryLimitedInformation = 0x1000;
        nint process = OpenProcess(QueryLimitedInformation, false, processId);
        if (process == 0)
        {
            return null;
        }

        try
        {
            char* buffer = stackalloc char[1024];
            uint size = 1024;
            if (QueryFullProcessImageNameW(process, 0, buffer, ref size))
            {
                return new string(buffer, 0, (int)size);
            }

            const int InsufficientBuffer = 122;
            if (Marshal.GetLastPInvokeError() != InsufficientBuffer)
            {
                return null;
            }

            var longPath = new char[32768];
            size = (uint)longPath.Length;
            fixed (char* longBuffer = longPath)
            {
                return QueryFullProcessImageNameW(process, 0, longBuffer, ref size)
                    ? new string(longBuffer, 0, (int)size) : null;
            }
        }
        finally
        {
            CloseHandle(process);
        }
    }

    [DllImport("user32.dll")]
    internal static extern nint SetWinEventHook(uint min, uint max, nint module, WinEventCallback callback, uint process, uint thread, uint flags);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool UnhookWinEvent(nint hook);

    [LibraryImport("user32.dll")]
    internal static partial nint GetForegroundWindow();

    [LibraryImport("user32.dll")]
    internal static partial uint GetWindowThreadProcessId(nint window, out uint process);

    [LibraryImport("user32.dll")]
    internal static unsafe partial int GetWindowTextW(nint window, char* buffer, int capacity);

    [LibraryImport("user32.dll")]
    internal static partial int GetWindowTextLengthW(nint window);

    [LibraryImport("user32.dll")]
    internal static unsafe partial int GetClassNameW(nint window, char* buffer, int capacity);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool EnumChildWindows(nint parent, EnumWindowCallback callback, nint state);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetLastInputInfo(ref LastInputInfo info);

    [LibraryImport("kernel32.dll")]
    internal static partial ulong GetTickCount64();

    [LibraryImport("kernel32.dll")]
    private static partial nint OpenProcess(uint access, [MarshalAs(UnmanagedType.Bool)] bool inherit, uint process);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static unsafe partial bool QueryFullProcessImageNameW(nint process, uint flags, char* fileName, ref uint size);

    [LibraryImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CloseHandle(nint handle);

    [LibraryImport("wtsapi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool WTSRegisterSessionNotification(nint window, uint flags);

    [LibraryImport("wtsapi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool WTSUnRegisterSessionNotification(nint window);
}
