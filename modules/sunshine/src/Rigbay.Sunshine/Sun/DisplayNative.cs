using System.Runtime.InteropServices;

namespace Rigbay.Sunshine.Sun;

/// <summary>
/// The display configuration (user32 QueryDisplayConfig / SetDisplayConfig), without virtual-mode awareness so a path's mode indices are plain indices into the
/// mode array. A path belongs to a device by its ADAPTER: <c>DisplayConfigGetDeviceInfo(GET_ADAPTER_NAME)</c> gives the adapter's interface path, which holds
/// the device's instance ID. Nothing here matches a monitor by its name. The only change is <see cref="Apply"/>: the active paths of a plan with the modes
/// they already use (resolutions and refresh rates as they are), saved to the display database as Settings "Disconnect this display" does.
/// </summary>
internal sealed class DisplayLayout : IDisplayLayout
{
    private const uint QdcAllPaths = 0x1, QdcOnlyActivePaths = 0x2;
    private const uint SdcUseSuppliedDisplayConfig = 0x20, SdcValidate = 0x40, SdcApply = 0x80, SdcSaveToDatabase = 0x200, SdcAllowChanges = 0x400;
    private const uint ModeSource = 1;
    private const uint InvalidIndex = 0xFFFFFFFF;
    private const int ErrorInsufficientBuffer = 122;
    private const uint GetAdapterName = 4;

    [StructLayout(LayoutKind.Sequential)]
    private struct Luid { public uint Low; public int High; }

    [StructLayout(LayoutKind.Sequential)]
    private struct PathSource { public Luid AdapterId; public uint Id; public uint ModeInfoIdx; public uint StatusFlags; }

    [StructLayout(LayoutKind.Sequential)]
    private struct Rational { public uint Numerator, Denominator; }

    [StructLayout(LayoutKind.Sequential)]
    private struct PathTarget
    {
        public Luid AdapterId;
        public uint Id;
        public uint ModeInfoIdx;
        public uint OutputTechnology, Rotation, Scaling;
        public Rational RefreshRate;
        public uint ScanLineOrdering;
        public int TargetAvailable;
        public uint StatusFlags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PathInfo { public PathSource Source; public PathTarget Target; public uint Flags; }

    /// <summary>DISPLAYCONFIG_MODE_INFO (64 bytes): the union is kept whole in U0..U5; a source mode's width, height and position overlap it.</summary>
    [StructLayout(LayoutKind.Explicit, Size = 64)]
    private struct ModeInfo
    {
        [FieldOffset(0)] public uint InfoType;
        [FieldOffset(4)] public uint Id;
        [FieldOffset(8)] public Luid AdapterId;
        [FieldOffset(16)] public uint Width;
        [FieldOffset(20)] public uint Height;
        [FieldOffset(28)] public int X;
        [FieldOffset(32)] public int Y;
        [FieldOffset(16)] public ulong U0;
        [FieldOffset(24)] public ulong U1;
        [FieldOffset(32)] public ulong U2;
        [FieldOffset(40)] public ulong U3;
        [FieldOffset(48)] public ulong U4;
        [FieldOffset(56)] public ulong U5;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct InfoHeader { public uint Type; public uint Size; public Luid AdapterId; public uint Id; }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct AdapterName
    {
        public InfoHeader Header;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string AdapterDevicePath;
    }

    [DllImport("user32.dll")]
    private static extern int GetDisplayConfigBufferSizes(uint flags, out uint pathCount, out uint modeCount);

    [DllImport("user32.dll")]
    private static extern int QueryDisplayConfig(uint flags, ref uint pathCount, [Out] PathInfo[] paths, ref uint modeCount, [Out] ModeInfo[] modes, IntPtr topology);

    [DllImport("user32.dll")]
    private static extern int SetDisplayConfig(uint pathCount, [In] PathInfo[] paths, uint modeCount, [In] ModeInfo[] modes, uint flags);

    [DllImport("user32.dll")]
    private static extern int DisplayConfigGetDeviceInfo(ref AdapterName request);

    /// <summary>The arrays of one read, handed back to <see cref="Apply"/>.</summary>
    private sealed record Arrays(PathInfo[] Paths, ModeInfo[] Modes);

    public LayoutRead Read()
    {
        var active = Query(QdcOnlyActivePaths);
        var all = Query(QdcAllPaths);
        if (active is null || all is null) return LayoutRead.Failed;

        var names = new Dictionary<(uint, int), string>();
        string AdapterOf(Luid luid)
        {
            if (names.TryGetValue((luid.Low, luid.High), out var known)) return known;
            var request = new AdapterName { Header = new InfoHeader { Type = GetAdapterName, Size = (uint)Marshal.SizeOf<AdapterName>(), AdapterId = luid } };
            var id = DisplayConfigGetDeviceInfo(ref request) == 0 ? VddPolicy.AdapterInstanceId(request.AdapterDevicePath) ?? "" : "";
            names[(luid.Low, luid.High)] = id;
            return id;
        }

        var paths = new List<ActivePath>();
        for (int i = 0; i < active.Paths.Length; i++)
        {
            var p = active.Paths[i];
            int source = -1;
            int x = 0, y = 0, w = 0, h = 0;
            if (p.Source.ModeInfoIdx < active.Modes.Length && active.Modes[p.Source.ModeInfoIdx].InfoType == ModeSource)
            {
                source = (int)p.Source.ModeInfoIdx;
                var m = active.Modes[source];
                (x, y, w, h) = (m.X, m.Y, (int)m.Width, (int)m.Height);
            }
            paths.Add(new ActivePath(i, AdapterOf(p.Target.AdapterId), p.Target.Id, source, x, y, w, h));
        }

        var connected = new List<ConnectedTarget>();
        var seen = new HashSet<(uint, int, uint)>();
        foreach (var p in all.Paths)
        {
            if (p.Target.TargetAvailable == 0 || !seen.Add((p.Target.AdapterId.Low, p.Target.AdapterId.High, p.Target.Id))) continue;
            connected.Add(new ConnectedTarget(AdapterOf(p.Target.AdapterId), p.Target.Id));
        }
        return new LayoutRead(true, paths, connected, active);
    }

    public int Validate(LayoutRead read, LayoutPlan plan) => Set(read, plan, SdcUseSuppliedDisplayConfig | SdcAllowChanges | SdcValidate);

    public int Apply(LayoutRead read, LayoutPlan plan) => Set(read, plan, SdcUseSuppliedDisplayConfig | SdcAllowChanges | SdcApply | SdcSaveToDatabase);

    private static int Set(LayoutRead read, LayoutPlan plan, uint flags)
    {
        if (read.Raw is not Arrays raw || plan.KeepPaths.Count == 0) return 87;   // ERROR_INVALID_PARAMETER: never an empty layout
        var modes = new List<ModeInfo>();
        var map = new Dictionary<uint, uint>();
        uint Remap(uint index)
        {
            if (index == InvalidIndex || index >= raw.Modes.Length) return InvalidIndex;
            if (!map.TryGetValue(index, out var mapped))
            {
                mapped = (uint)modes.Count;
                modes.Add(raw.Modes[index]);
                map[index] = mapped;
            }
            return mapped;
        }

        var paths = new PathInfo[plan.KeepPaths.Count];
        for (int i = 0; i < paths.Length; i++)
        {
            int index = plan.KeepPaths[i];
            if (index < 0 || index >= raw.Paths.Length) return 87;
            var p = raw.Paths[index];
            p.Source.ModeInfoIdx = Remap(p.Source.ModeInfoIdx);
            p.Target.ModeInfoIdx = Remap(p.Target.ModeInfoIdx);
            paths[i] = p;
        }
        foreach (var place in plan.Positions)
        {
            if (!map.TryGetValue((uint)place.SourceMode, out var mapped)) continue;
            var m = modes[(int)mapped];
            if (m.InfoType != ModeSource) continue;
            m.X = place.X;
            m.Y = place.Y;
            modes[(int)mapped] = m;
        }
        return SetDisplayConfig((uint)paths.Length, paths, (uint)modes.Count, modes.ToArray(), flags);
    }

    private static Arrays? Query(uint flags)
    {
        for (int attempt = 0; attempt < 3; attempt++)
        {
            if (GetDisplayConfigBufferSizes(flags, out uint np, out uint nm) != 0) return null;
            var paths = new PathInfo[np];
            var modes = new ModeInfo[nm];
            int rc = QueryDisplayConfig(flags, ref np, paths, ref nm, modes, IntPtr.Zero);
            if (rc == ErrorInsufficientBuffer) continue;   // a display arrived in between
            if (rc != 0) return null;
            return new Arrays(paths[..(int)np], modes[..(int)nm]);
        }
        return null;
    }
}

/// <summary>
/// A hidden top-level window on its own thread that hears WM_DISPLAYCHANGE (a message-only window does not get that broadcast). It is never shown and
/// takes no focus. Made only while the rule is approved and Sunshine runs; <see cref="Dispose"/> closes it.
/// </summary>
internal sealed class DisplayChangeWindow : IDisplayEvents
{
    private const uint WmDisplayChange = 0x007E, WmClose = 0x0010, WmDestroy = 0x0002;
    private const uint WsPopup = 0x80000000, WsExToolWindow = 0x00000080, WsExNoActivate = 0x08000000;

    private static int _classCounter;

    private readonly Thread _thread;
    private IntPtr _hwnd;
    private WndProc? _proc;   // kept alive for the window's life
    private volatile bool _disposed;

    public event Action? Changed;

    public DisplayChangeWindow()
    {
        var ready = new ManualResetEventSlim(false);   // not disposed: the thread sets it again when it ends, after this constructor has returned
        _thread = new Thread(() => Pump(ready)) { IsBackground = true, Name = "Rigbay sunshine display changes" };
        _thread.Start();
        ready.Wait(TimeSpan.FromSeconds(5));
    }

    private void Pump(ManualResetEventSlim ready)
    {
        string className = "RigbaySunshineDisplay" + Interlocked.Increment(ref _classCounter) + "_" + Environment.ProcessId;
        IntPtr instance = GetModuleHandleW(null);
        bool registered = false;
        try
        {
            _proc = WindowProc;
            var wc = new WndClassEx { cbSize = (uint)Marshal.SizeOf<WndClassEx>(), lpfnWndProc = _proc, hInstance = instance, lpszClassName = className };
            if (RegisterClassExW(ref wc) == 0) return;
            registered = true;
            _hwnd = CreateWindowExW(WsExToolWindow | WsExNoActivate, className, "", WsPopup, 0, 0, 0, 0, IntPtr.Zero, IntPtr.Zero, instance, IntPtr.Zero);
            if (_hwnd == IntPtr.Zero) return;
            ready.Set();
            while (!_disposed && GetMessageW(out var msg, IntPtr.Zero, 0, 0) > 0)
            {
                TranslateMessage(ref msg);
                DispatchMessageW(ref msg);
            }
        }
        catch (Exception) { /* a thread of ours: nothing may escape */ }
        finally
        {
            try
            {
                if (_hwnd != IntPtr.Zero) DestroyWindow(_hwnd);
                if (registered) UnregisterClassW(className, instance);
            }
            catch (Exception) { }
            _hwnd = IntPtr.Zero;
            ready.Set();
        }
    }

    private IntPtr WindowProc(IntPtr hwnd, uint message, IntPtr wParam, IntPtr lParam)
    {
        try
        {
            if (message == WmDisplayChange) { if (!_disposed) Changed?.Invoke(); return IntPtr.Zero; }
            if (message == WmClose) { DestroyWindow(hwnd); return IntPtr.Zero; }
            if (message == WmDestroy) { PostQuitMessage(0); return IntPtr.Zero; }
        }
        catch (Exception) { /* raised on the window thread, outside the host's fault boundary */ }
        return DefWindowProcW(hwnd, message, wParam, lParam);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        var hwnd = _hwnd;
        if (hwnd != IntPtr.Zero) PostMessageW(hwnd, WmClose, IntPtr.Zero, IntPtr.Zero);
        _thread.Join(TimeSpan.FromSeconds(2));
    }

    private delegate IntPtr WndProc(IntPtr hwnd, uint message, IntPtr wParam, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WndClassEx
    {
        public uint cbSize;
        public uint style;
        public WndProc lpfnWndProc;
        public int cbClsExtra;
        public int cbWndExtra;
        public IntPtr hInstance;
        public IntPtr hIcon;
        public IntPtr hCursor;
        public IntPtr hbrBackground;
        [MarshalAs(UnmanagedType.LPWStr)] public string? lpszMenuName;
        [MarshalAs(UnmanagedType.LPWStr)] public string lpszClassName;
        public IntPtr hIconSm;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Msg
    {
        public IntPtr hwnd;
        public uint message;
        public IntPtr wParam;
        public IntPtr lParam;
        public uint time;
        public int ptX, ptY;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr GetModuleHandleW(string? name);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern ushort RegisterClassExW(ref WndClassEx wc);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern bool UnregisterClassW(string className, IntPtr instance);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr CreateWindowExW(uint exStyle, string className, string windowName, uint style, int x, int y, int w, int h, IntPtr parent, IntPtr menu, IntPtr instance, IntPtr param);
    [DllImport("user32.dll")] private static extern bool DestroyWindow(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern IntPtr DefWindowProcW(IntPtr hwnd, uint message, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll")] private static extern int GetMessageW(out Msg msg, IntPtr hwnd, uint min, uint max);
    [DllImport("user32.dll")] private static extern bool TranslateMessage(ref Msg msg);
    [DllImport("user32.dll")] private static extern IntPtr DispatchMessageW(ref Msg msg);
    [DllImport("user32.dll")] private static extern bool PostMessageW(IntPtr hwnd, uint message, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll")] private static extern void PostQuitMessage(int exitCode);
}
