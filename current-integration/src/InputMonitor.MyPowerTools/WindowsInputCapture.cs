using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using InputMonitor.Core;

namespace InputMonitor.MyPowerTools;

[SupportedOSPlatform("windows")]
internal sealed class WindowsInputCapture : IInputCapture
{
    private const int WhKeyboardLl = 13;
    private const int WhMouseLl = 14;
    private const int WmQuit = 0x0012;
    private const int WmKeyDown = 0x0100;
    private const int WmKeyUp = 0x0101;
    private const int WmSysKeyDown = 0x0104;
    private const int WmSysKeyUp = 0x0105;
    private const int WmLButtonDown = 0x0201;
    private const int WmRButtonDown = 0x0204;
    private const int WmMouseWheel = 0x020A;
    private const int WmMouseHWheel = 0x020E;
    private const int WheelDelta = 120;
    private const int ActiveCursorPollMs = 33;
    private const int IdleCursorPollMs = 250;
    private const int IdleCursorThresholdTicks = 15;

    private readonly Func<int, nint, nint, nint> _install;
    private readonly Action<nint> _uninstall;
    private readonly EventSampler _sampler = new();

    internal WindowsInputCapture() : this(
        (kind, callback, module) => SetWindowsHookEx(kind, callback, module, 0),
        handle => UnhookWindowsHookEx(handle))
    {
    }

    internal WindowsInputCapture(Func<int, nint, nint, nint> install, Action<nint> uninstall)
    {
        _install = install;
        _uninstall = uninstall;
    }
    private readonly HashSet<int> _keysDown = [];
    private readonly object _gate = new();
    private const uint ReattachMessage = 0x8001;
    private readonly object _lifecycle = new();
    private readonly object _cursorGate = new();
    private readonly ManualResetEventSlim _loopReady = new(false);
    private Thread? _thread;
    private uint _threadId;
    private Timer? _cursorPoller;
    private int _lastCursorX = int.MinValue;
    private int _lastCursorY = int.MinValue;
    private int _idleCursorTicks;
    private bool _cursorPollingSlow;
    private nint _keyboardHook;
    private nint _mouseHook;
    private nint _keyboardProc;
    private nint _mouseProc;
    private LowLevelProc? _keyboardCallback;
    private LowLevelProc? _mouseCallback;
    private bool _running;

    public event Action<InputEventRecord>? EventReceived;
    public bool IsRunning => Volatile.Read(ref _running) && !HookInstallFailed;
    private volatile bool _hookInstallFailed;
    public bool HookInstallFailed => _hookInstallFailed;

    public void Start()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        lock (_lifecycle)
        {
            if (_thread is { IsAlive: true })
            {
                if (HookInstallFailed) RequestReattach();
                return;
            }

            _loopReady.Reset();
            _running = true;
            _thread = new Thread(MessageLoop) { IsBackground = true, Name = "InputMonitor.Hooks" };
            _thread.Start();
            _loopReady.Wait();
        }
    }

    public void Stop()
    {
        lock (_lifecycle)
        {
            Volatile.Write(ref _running, false);
            lock (_gate)
            {
                if (_threadId != 0) PostThreadMessage(_threadId, WmQuit, 0, 0);
            }
            _thread?.Join();
            _thread = null;
        }
    }

    public void UpdateTrackSampleDistance(double pixels)
    {
        lock (_cursorGate) _sampler.MinDistance = pixels;
    }

    public void Dispose()
    {
        Stop();
        _loopReady.Dispose();
    }

    internal void RequestReattach()
    {
        lock (_gate)
        {
            if (_threadId != 0 && Volatile.Read(ref _running))
                PostThreadMessage(_threadId, ReattachMessage, 0, 0);
        }
    }

    private void MessageLoop()
    {
        nint desktopHook = 0, powerRegistration = 0;
        WinEventProc desktopChanged = (_, _, _, _, _, _, _) => RequestReattach();
        PowerCallback powerChanged = (_, type, _) =>
        {
            if (type == 18) RequestReattach(); // PBT_APMRESUMEAUTOMATIC
            return 0;
        };
        try
        {
            PeekMessage(out _, 0, 0, 0, 0);
            lock (_gate) _threadId = GetCurrentThreadId();
            _keyboardCallback = KeyboardHook;
            _mouseCallback = MouseHook;
            _keyboardProc = Marshal.GetFunctionPointerForDelegate(_keyboardCallback);
            _mouseProc = Marshal.GetFunctionPointerForDelegate(_mouseCallback);
            desktopHook = SetWinEventHook(0x20, 0x20, 0, desktopChanged, 0, 0, 0);
            var parameters = new PowerSubscription { Callback = Marshal.GetFunctionPointerForDelegate(powerChanged) };
            var powerStatus = PowerRegisterSuspendResumeNotification(2, ref parameters, out powerRegistration);
            if (desktopHook == 0 || powerStatus != 0)
                Trace.TraceWarning($"InputMonitor lifecycle notifications: desktop={desktopHook}, power status={powerStatus}");
            InstallHooks();
            _cursorPoller = new Timer(_ =>
            {
                lock (_cursorGate) PollCursor();
            }, null, ActiveCursorPollMs, ActiveCursorPollMs);
            _loopReady.Set();
            while (Volatile.Read(ref _running))
            {
                var result = GetMessage(out var message, 0, 0, 0);
                if (result == -1) throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
                if (result == 0) break;
                if (message.Message == ReattachMessage)
                {
                    InstallHooks();
                    continue;
                }
                TranslateMessage(ref message);
                DispatchMessage(ref message);
            }
        }
        catch (Exception ex)
        {
            Trace.TraceError($"InputMonitor hook loop stopped: {ex}");
        }
        finally
        {
            Volatile.Write(ref _running, false);
            lock (_gate) _threadId = 0;
            _cursorPoller?.DisposeAsync().AsTask().GetAwaiter().GetResult();
            _cursorPoller = null;
            RemoveHooks();
            if (desktopHook != 0) UnhookWinEvent(desktopHook);
            if (powerRegistration != 0) PowerUnregisterSuspendResumeNotification(powerRegistration);
            GC.KeepAlive(desktopChanged);
            GC.KeepAlive(powerChanged);
            _keyboardCallback = null;
            _mouseCallback = null;
            _loopReady.Set();
        }
    }

    private void InstallHooks()
    {
        RemoveHooks();
        _keysDown.Clear();
        lock (_cursorGate)
        {
            _sampler.Reset();
            _lastCursorX = _lastCursorY = int.MinValue;
            _idleCursorTicks = 0;
            _cursorPollingSlow = false;
            _cursorPoller?.Change(ActiveCursorPollMs, ActiveCursorPollMs);
        }
        var module = HookModuleHandle(_keyboardProc);
        _keyboardHook = _install(WhKeyboardLl, _keyboardProc, module);
        _mouseHook = _install(WhMouseLl, _mouseProc, module);
        _hookInstallFailed = _keyboardHook == 0 || _mouseHook == 0;
        if (_hookInstallFailed) Trace.TraceError($"InputMonitor hook installation incomplete: keyboard={_keyboardHook}, mouse={_mouseHook}");
    }

    private void RemoveHooks()
    {
        if (_keyboardHook != 0) _uninstall(_keyboardHook);
        if (_mouseHook != 0) _uninstall(_mouseHook);
        _keyboardHook = _mouseHook = 0;
    }

    private delegate void WinEventProc(nint hook, uint type, nint hwnd, int objectId, int childId, uint thread, uint time);
    private delegate uint PowerCallback(nint context, uint type, nint setting);
    [StructLayout(LayoutKind.Sequential)]
    private struct PowerSubscription { public nint Callback; public nint Context; }

    [DllImport("user32.dll")]
    private static extern nint SetWinEventHook(uint first, uint last, nint module, WinEventProc callback, uint process, uint thread, uint flags);
    [DllImport("user32.dll")]
    private static extern bool UnhookWinEvent(nint hook);
    [DllImport("powrprof.dll")]
    private static extern uint PowerRegisterSuspendResumeNotification(uint flags, ref PowerSubscription recipient, out nint registration);
    [DllImport("powrprof.dll")]
    private static extern uint PowerUnregisterSuspendResumeNotification(nint registration);

    private nint KeyboardHook(int code, nint wParam, nint lParam)
    {
        if (code >= 0)
        {
            var info = Marshal.PtrToStructure<KbdLlHookStruct>(lParam);
            var message = (int)wParam;
            var down = message is WmKeyDown or WmSysKeyDown;
            var up = message is WmKeyUp or WmSysKeyUp;
            if (down || up)
            {
                var vk = info.VkCode;
                var autoRepeat = false;
                lock (_keysDown)
                {
                    if (down)
                    {
                        autoRepeat = !_keysDown.Add(vk);
                    }
                    else
                    {
                        _keysDown.Remove(vk);
                    }
                }

                var characters = down && !autoRepeat ? TranslateKey(vk, info.ScanCode) : null;
                Publish(new InputEventRecord(
                    down ? InputEventKind.KeyDown : InputEventKind.KeyUp,
                    NowNs(),
                    DateTimeOffset.Now,
                    null,
                    null,
                    vk,
                    characters,
                    info.Flags,
                    0,
                    autoRepeat,
                    0));
            }
        }

        return CallNextHookEx(_keyboardHook, code, wParam, lParam);
    }

    private nint MouseHook(int code, nint wParam, nint lParam)
    {
        if (code >= 0)
        {
            var info = Marshal.PtrToStructure<MsLlHookStruct>(lParam);
            var message = (int)wParam;
            switch (message)
            {
                case WmLButtonDown:
                    Publish(Click(InputEventKind.LeftClick, info));
                    break;
                case WmRButtonDown:
                    Publish(Click(InputEventKind.RightClick, info));
                    break;
                case WmMouseWheel:
                case WmMouseHWheel:
                    var notches = (short)((info.MouseData >> 16) & 0xFFFF);
                    var lines = notches / WheelDelta;
                    if (lines == 0)
                    {
                        lines = notches >= 0 ? 1 : -1;
                    }

                    Publish(new InputEventRecord(
                        InputEventKind.Scroll,
                        NowNs(),
                        DateTimeOffset.Now,
                        info.Point.X,
                        info.Point.Y,
                        null,
                        null,
                        0,
                        lines,
                        false,
                        0));
                    break;
            }
        }

        return CallNextHookEx(_mouseHook, code, wParam, lParam);
    }

    private void PollCursor()
    {
        if (!Volatile.Read(ref _running) || !GetCursorPos(out var point))
        {
            return;
        }

        if (point.X == _lastCursorX && point.Y == _lastCursorY)
        {
            if (!_cursorPollingSlow && ++_idleCursorTicks >= IdleCursorThresholdTicks)
            {
                _cursorPollingSlow = true;
                try
                {
                    _cursorPoller?.Change(
                        TimeSpan.FromMilliseconds(IdleCursorPollMs),
                        TimeSpan.FromMilliseconds(IdleCursorPollMs));
                }
                catch (ObjectDisposedException)
                {
                }
            }

            return;
        }

        _lastCursorX = point.X;
        _lastCursorY = point.Y;
        _idleCursorTicks = 0;
        if (_cursorPollingSlow)
        {
            _cursorPollingSlow = false;
            try
            {
                _cursorPoller?.Change(
                    TimeSpan.FromMilliseconds(ActiveCursorPollMs),
                    TimeSpan.FromMilliseconds(ActiveCursorPollMs));
            }
            catch (ObjectDisposedException)
            {
            }
        }

        var nowNs = NowNs();
        var (sampled, delta) = _sampler.Feed(point.X, point.Y, nowNs);
        if (!sampled)
        {
            return;
        }

        Publish(new InputEventRecord(
            InputEventKind.MouseMoveSample,
            nowNs,
            DateTimeOffset.Now,
            point.X,
            point.Y,
            null,
            null,
            0,
            0,
            false,
            delta));
    }

    private static InputEventRecord Click(InputEventKind kind, MsLlHookStruct info) =>
        new(kind, NowNs(), DateTimeOffset.Now, info.Point.X, info.Point.Y, null, null, 0, 0, false, 0);

    private void Publish(InputEventRecord record)
    {
        try { EventReceived?.Invoke(record); }
        catch (Exception ex) { Trace.TraceError($"InputMonitor capture subscriber failed: {ex}"); }
    }

    private static string? TranslateKey(int vk, int scan)
    {
        var state = new byte[256];
        if (!GetKeyboardState(state))
        {
            return null;
        }

        var buffer = new StringBuilder(8);
        var result = ToUnicode((uint)vk, (uint)scan, state, buffer, buffer.Capacity, 0);
        if (result <= 0)
        {
            return null;
        }

        var text = buffer.ToString();
        return text.All(character => char.IsControl(character)) ? null : text;
    }

    private static ulong NowNs() => (ulong)(Stopwatch.GetTimestamp() * (1_000_000_000d / Stopwatch.Frequency));

    private delegate nint LowLevelProc(int code, nint wParam, nint lParam);

    [StructLayout(LayoutKind.Sequential)]
    private struct Point
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct KbdLlHookStruct
    {
        public int VkCode;
        public int ScanCode;
        public uint Flags;
        public uint Time;
        public nint ExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MsLlHookStruct
    {
        public Point Point;
        public uint MouseData;
        public uint Flags;
        public uint Time;
        public nint ExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Msg
    {
        public nint Hwnd;
        public uint Message;
        public nint WParam;
        public nint LParam;
        public uint Time;
        public Point Point;
        public uint Private;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern nint SetWindowsHookEx(int idHook, nint lpfn, nint hMod, uint dwThreadId);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool UnhookWindowsHookEx(nint hhk);

    [DllImport("user32.dll")]
    private static extern nint CallNextHookEx(nint hhk, int nCode, nint wParam, nint lParam);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern int GetMessage(out Msg lpMsg, nint hWnd, uint wMsgFilterMin, uint wMsgFilterMax);

    [DllImport("user32.dll")]
    private static extern bool PeekMessage(out Msg lpMsg, nint hWnd, uint wMsgFilterMin, uint wMsgFilterMax, uint wRemoveMsg);

    [DllImport("user32.dll")]
    private static extern bool TranslateMessage(ref Msg lpMsg);

    [DllImport("user32.dll")]
    private static extern nint DispatchMessage(ref Msg lpMsg);

    [DllImport("user32.dll")]
    private static extern bool PostThreadMessage(uint idThread, uint msg, nint wParam, nint lParam);

    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out Point lpPoint);

    [DllImport("user32.dll")]
    private static extern bool GetKeyboardState(byte[] lpKeyState);

    [DllImport("user32.dll")]
    private static extern int ToUnicode(uint wVirtKey, uint wScanCode, byte[] lpKeyState, StringBuilder pwszBuff, int cchBuff, uint wFlags);

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();

    private static nint HookModuleHandle(nint proc)
    {
        const int fromAddress = 0x00000004;
        const int unchangedRefCount = 0x00000002;
        if (GetModuleHandleEx(fromAddress | unchangedRefCount, proc, out var handle) && handle != 0)
        {
            return handle;
        }

        return GetModuleHandle(null);
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetModuleHandleEx(int dwFlags, nint lpModuleNameOrAddress, out nint phModule);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern nint GetModuleHandle(string? lpModuleName);
}
