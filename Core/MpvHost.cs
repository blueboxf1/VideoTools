using System.Globalization;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Interop;
using System.Windows.Threading;

namespace VideoTools.Core;

public sealed record MpvPositionChangedEventArgs(double PositionSeconds, double DurationSeconds, bool IsPaused);

public sealed class MpvHost : HwndHost
{
    private const string MpvDllName = "libmpv-2.dll";

    private const int WsChild = 0x40000000;
    private const int WsVisible = 0x10000000;
    private const int WsClipChildren = 0x02000000;
    private const int WsClipSiblings = 0x04000000;
    private const int WsDisabled = 0x08000000;

    private static bool _resolverRegistered;
    private static readonly object ResolverLock = new();

    private readonly DispatcherTimer _positionTimer;
    private IntPtr _hwndHost = IntPtr.Zero;
    private IntPtr _mpvHandle = IntPtr.Zero;
    private string? _pendingFilePath;
    private bool _pendingStartPaused;
    private double _lastPosition = -1;
    private double _lastDuration = -1;
    private bool _lastPaused = true;

    public bool IsMpvInitialized => _mpvHandle != IntPtr.Zero;
    public bool IsMediaLoaded { get; private set; }
    public string? CurrentFilePath { get; private set; }
    public string? InitializationError { get; private set; }
    public double Position { get; private set; }
    public double Duration { get; private set; }

    public event EventHandler<string>? MediaLoaded;
    public event EventHandler<bool>? PlaybackStateChanged;
    public event EventHandler<MpvPositionChangedEventArgs>? PositionChanged;

    public MpvHost()
    {
        _positionTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(40)
        };
        _positionTimer.Tick += PositionTimer_Tick;
    }

    static MpvHost()
    {
        EnsureDllResolver();
    }

    private static void EnsureDllResolver()
    {
        lock (ResolverLock)
        {
            if (_resolverRegistered)
                return;

            NativeLibrary.SetDllImportResolver(typeof(MpvHost).Assembly, ResolveNativeLibrary);
            _resolverRegistered = true;
        }
    }

    private static IntPtr ResolveNativeLibrary(string libraryName, Assembly assembly, DllImportSearchPath? searchPath)
    {
        if (!string.Equals(libraryName, MpvDllName, StringComparison.OrdinalIgnoreCase))
            return IntPtr.Zero;

        foreach (string candidate in GetCandidateDllPaths())
        {
            if (File.Exists(candidate) && NativeLibrary.TryLoad(candidate, out IntPtr handle))
                return handle;
        }

        return IntPtr.Zero;
    }

    private static IEnumerable<string> GetCandidateDllPaths()
    {
        string baseDir = AppContext.BaseDirectory;
        yield return Path.Combine(baseDir, "bin_tools", MpvDllName);
        yield return Path.Combine(baseDir, MpvDllName);

        var dir = new DirectoryInfo(baseDir);
        for (int i = 0; i < 4 && dir.Parent is not null; i++)
        {
            dir = dir.Parent;
            yield return Path.Combine(dir.FullName, "bin_tools", MpvDllName);
        }
    }

    protected override HandleRef BuildWindowCore(HandleRef hwndParent)
    {
        _hwndHost = CreateWindowEx(
            0,
            "static",
            string.Empty,
            WsChild | WsVisible | WsClipChildren | WsClipSiblings | WsDisabled,
            0, 0,
            Math.Max(1, (int)ActualWidth),
            Math.Max(1, (int)ActualHeight),
            hwndParent.Handle,
            IntPtr.Zero,
            IntPtr.Zero,
            IntPtr.Zero);

        InitializeMpv();

        return new HandleRef(this, _hwndHost);
    }

    private void InitializeMpv()
    {
        try
        {
            _mpvHandle = MpvNative.mpv_create();
            if (_mpvHandle == IntPtr.Zero)
            {
                InitializationError = "libmpv örneği oluşturulamadı.";
                return;
            }

            long wid = _hwndHost.ToInt64();
            MpvNative.mpv_set_option(_mpvHandle, "wid", MpvFormat.Int64, ref wid);

            SetOption("vo", "gpu");
            SetOption("gpu-api", "d3d11");
            SetOption("hwdec", "auto-safe");
            SetOption("keep-open", "yes");
            SetOption("idle", "yes");
            SetOption("osc", "no");
            SetOption("osd-level", "0");
            SetOption("input-default-bindings", "no");
            SetOption("input-vo-keyboard", "no");
            SetOption("hr-seek", "yes");
            SetOption("background-color", "#000000");

            int initResult = MpvNative.mpv_initialize(_mpvHandle);
            if (initResult < 0)
            {
                InitializationError = $"libmpv başlatma hatası: {GetErrorString(initResult)}";
                MpvNative.mpv_terminate_destroy(_mpvHandle);
                _mpvHandle = IntPtr.Zero;
                return;
            }

            InitializationError = null;

            if (!string.IsNullOrEmpty(_pendingFilePath))
            {
                string fileToLoad = _pendingFilePath;
                bool startPaused = _pendingStartPaused;
                _pendingFilePath = null;
                LoadFile(fileToLoad, startPaused);
            }
        }
        catch (Exception ex)
        {
            InitializationError = $"libmpv-2.dll yüklenemedi: {ex.Message}";
            _mpvHandle = IntPtr.Zero;
        }
    }

    protected override void DestroyWindowCore(HandleRef hwnd)
    {
        _positionTimer.Stop();

        if (_mpvHandle != IntPtr.Zero)
        {
            try
            {
                MpvNative.mpv_terminate_destroy(_mpvHandle);
            }
            catch
            {
                // Ignore teardown exceptions during window close
            }
            finally
            {
                _mpvHandle = IntPtr.Zero;
            }
        }

        if (hwnd.Handle != IntPtr.Zero)
        {
            DestroyWindow(hwnd.Handle);
        }

        _hwndHost = IntPtr.Zero;
    }

    public void LoadFile(string filePath, bool startPaused = false)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
            return;

        if (!IsMpvInitialized)
        {
            _pendingFilePath = filePath;
            _pendingStartPaused = startPaused;
            return;
        }

        SetPropertyString("vf", string.Empty);
        SetPropertyString("aid", "auto");
        SetFlagProperty("pause", startPaused);
        int status = SendCommand("loadfile", filePath, "replace");
        if (status >= 0)
        {
            CurrentFilePath = filePath;
            IsMediaLoaded = true;
            Position = 0;
            Duration = 0;
            _lastPosition = -1;
            _lastDuration = -1;
            _lastPaused = startPaused;
            _positionTimer.Start();
            MediaLoaded?.Invoke(this, filePath);
            PlaybackStateChanged?.Invoke(this, startPaused);
        }
    }

    public void Play()
    {
        if (!IsMpvInitialized || !IsMediaLoaded) return;
        SetFlagProperty("pause", false);
        PlaybackStateChanged?.Invoke(this, false);
    }

    public void Pause()
    {
        if (!IsMpvInitialized || !IsMediaLoaded) return;
        SetFlagProperty("pause", true);
        PlaybackStateChanged?.Invoke(this, true);
    }

    public void TogglePlayPause()
    {
        if (!IsMpvInitialized || !IsMediaLoaded) return;
        bool nextPaused = !GetIsPaused();
        SetFlagProperty("pause", nextPaused);
        PlaybackStateChanged?.Invoke(this, nextPaused);
    }

    public void StopPlayback()
    {
        if (!IsMpvInitialized || !IsMediaLoaded) return;
        SetFlagProperty("pause", true);
        SendCommand("seek", "0", "absolute+exact");
        Position = 0;
        _lastPosition = 0;
        _lastPaused = true;
        PlaybackStateChanged?.Invoke(this, true);
        PositionChanged?.Invoke(this, new MpvPositionChangedEventArgs(0, Duration, true));
    }

    public void Stop()
    {
        _positionTimer.Stop();
        if (!IsMpvInitialized) return;
        SetPropertyString("vf", string.Empty);
        SetPropertyString("aid", "auto");
        SendCommand("stop");
        IsMediaLoaded = false;
        CurrentFilePath = null;
        Position = 0;
        Duration = 0;
        _lastPosition = -1;
        _lastDuration = -1;
        PlaybackStateChanged?.Invoke(this, true);
    }

    public void StepForward()
    {
        if (!IsMpvInitialized || !IsMediaLoaded) return;
        SendCommand("frame-step");
        PlaybackStateChanged?.Invoke(this, true);
        PollPositionOnce(forceEmit: true);
    }

    public void StepBackward()
    {
        if (!IsMpvInitialized || !IsMediaLoaded) return;
        SendCommand("frame-back-step");
        PlaybackStateChanged?.Invoke(this, true);
        PollPositionOnce(forceEmit: true);
    }

    public void SeekAbsolute(double seconds)
    {
        if (!IsMpvInitialized || !IsMediaLoaded) return;
        double clamped = Math.Max(0, seconds);
        SendCommand("seek", clamped.ToString("0.###", CultureInfo.InvariantCulture), "absolute+exact");
        Position = clamped;
    }

    private void PositionTimer_Tick(object? sender, EventArgs e)
    {
        PollPositionOnce(forceEmit: false);
    }

    private void PollPositionOnce(bool forceEmit)
    {
        if (!IsMpvInitialized || !IsMediaLoaded)
            return;

        double pos = GetPosition();
        double dur = GetDuration();
        bool paused = GetIsPaused();

        Position = pos;
        if (dur > 0) Duration = dur;

        if (paused != _lastPaused)
        {
            _lastPaused = paused;
            PlaybackStateChanged?.Invoke(this, paused);
        }

        if (forceEmit ||
            Math.Abs(pos - _lastPosition) >= 0.005 ||
            Math.Abs(dur - _lastDuration) >= 0.005)
        {
            _lastPosition = pos;
            _lastDuration = dur;
            PositionChanged?.Invoke(this, new MpvPositionChangedEventArgs(pos, Duration, paused));
        }
    }

    public void SeekRelative(double deltaSeconds)
    {
        if (!IsMpvInitialized || !IsMediaLoaded) return;
        if (Duration > 0)
        {
            double target = Math.Clamp(GetPosition() + deltaSeconds, 0, Duration);
            SeekAbsolute(target);
            PollPositionOnce(forceEmit: true);
            return;
        }

        SendCommand("seek", deltaSeconds.ToString("0.######", CultureInfo.InvariantCulture), "relative+exact");
        PollPositionOnce(forceEmit: true);
    }

    public double GetPosition() => GetDoubleProperty("time-pos", 0.0);

    public double GetDuration() => GetDoubleProperty("duration", 0.0);

    public double GetVideoFps() => GetDoubleProperty("container-fps", 0.0);

    public bool GetIsPaused() => GetFlagProperty("pause", true);

    public double GetVolume() => GetDoubleProperty("volume", 100.0);

    public void SetVolume(double volume)
    {
        if (!IsMpvInitialized) return;
        double clamped = Math.Clamp(volume, 0.0, 100.0);
        MpvNative.mpv_set_property(_mpvHandle, "volume", MpvFormat.Double, ref clamped);
    }

    public bool GetIsMuted() => GetFlagProperty("mute", false);

    public void SetMuted(bool muted)
    {
        if (!IsMpvInitialized) return;
        SetFlagProperty("mute", muted);
    }

    public void SetSpeed(double speed)
    {
        if (!IsMpvInitialized) return;
        double clamped = Math.Clamp(speed, 0.25, 4.0);
        MpvNative.mpv_set_property(_mpvHandle, "speed", MpvFormat.Double, ref clamped);
    }

    public void SetVideoFilterPreview(string? lavfiFilter)
    {
        if (!IsMpvInitialized) return;
        string vfValue = string.IsNullOrWhiteSpace(lavfiFilter)
            ? string.Empty
            : $"lavfi=[{lavfiFilter}]";
        SetPropertyString("vf", vfValue);
    }

    public void SetAudioTrack(string aidValue)
    {
        if (!IsMpvInitialized) return;
        SetPropertyString("aid", string.IsNullOrWhiteSpace(aidValue) ? "auto" : aidValue);
    }

    private void SetPropertyString(string name, string value)
    {
        if (_mpvHandle == IntPtr.Zero) return;
        MpvNative.mpv_set_property_string(_mpvHandle, name, value);
    }

    private void SetOption(string name, string value)
    {
        if (_mpvHandle == IntPtr.Zero) return;
        MpvNative.mpv_set_option_string(_mpvHandle, name, value);
    }

    private void SetFlagProperty(string name, bool value)
    {
        if (_mpvHandle == IntPtr.Zero) return;
        int flag = value ? 1 : 0;
        MpvNative.mpv_set_property(_mpvHandle, name, MpvFormat.Flag, ref flag);
    }

    private bool GetFlagProperty(string name, bool fallback)
    {
        if (_mpvHandle == IntPtr.Zero) return fallback;
        int status = MpvNative.mpv_get_property(_mpvHandle, name, MpvFormat.Flag, out int value);
        return status >= 0 ? value != 0 : fallback;
    }

    private double GetDoubleProperty(string name, double fallback)
    {
        if (_mpvHandle == IntPtr.Zero) return fallback;
        int status = MpvNative.mpv_get_property(_mpvHandle, name, MpvFormat.Double, out double value);
        return status >= 0 && !double.IsNaN(value) && !double.IsInfinity(value) ? value : fallback;
    }

    private int SendCommand(params string[] args)
    {
        if (_mpvHandle == IntPtr.Zero) return -1;

        var allocatedPtrs = new IntPtr[args.Length + 1];
        IntPtr arrayPtr = IntPtr.Zero;

        try
        {
            for (int i = 0; i < args.Length; i++)
            {
                byte[] utf8Bytes = Encoding.UTF8.GetBytes(args[i] + "\0");
                IntPtr strPtr = Marshal.AllocHGlobal(utf8Bytes.Length);
                Marshal.Copy(utf8Bytes, 0, strPtr, utf8Bytes.Length);
                allocatedPtrs[i] = strPtr;
            }

            allocatedPtrs[args.Length] = IntPtr.Zero;

            arrayPtr = Marshal.AllocHGlobal(IntPtr.Size * allocatedPtrs.Length);
            Marshal.Copy(allocatedPtrs, 0, arrayPtr, allocatedPtrs.Length);

            return MpvNative.mpv_command(_mpvHandle, arrayPtr);
        }
        finally
        {
            if (arrayPtr != IntPtr.Zero)
                Marshal.FreeHGlobal(arrayPtr);

            for (int i = 0; i < args.Length; i++)
            {
                if (allocatedPtrs[i] != IntPtr.Zero)
                    Marshal.FreeHGlobal(allocatedPtrs[i]);
            }
        }
    }

    private static string GetErrorString(int errorCode)
    {
        IntPtr ptr = MpvNative.mpv_error_string(errorCode);
        return ptr != IntPtr.Zero ? Marshal.PtrToStringUTF8(ptr) ?? errorCode.ToString() : errorCode.ToString();
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateWindowEx(
        int dwExStyle,
        string lpszClassName,
        string lpszWindowName,
        int style,
        int x,
        int y,
        int width,
        int height,
        IntPtr hwndParent,
        IntPtr hMenu,
        IntPtr hInst,
        IntPtr pvParam);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyWindow(IntPtr hwnd);

    private enum MpvFormat
    {
        None = 0,
        String = 1,
        OsdString = 2,
        Flag = 3,
        Int64 = 4,
        Double = 5
    }

    private static class MpvNative
    {
        [DllImport(MpvDllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern IntPtr mpv_create();

        [DllImport(MpvDllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern int mpv_initialize(IntPtr ctx);

        [DllImport(MpvDllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern void mpv_terminate_destroy(IntPtr ctx);

        [DllImport(MpvDllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern int mpv_set_option_string(
            IntPtr ctx,
            [MarshalAs(UnmanagedType.LPUTF8Str)] string name,
            [MarshalAs(UnmanagedType.LPUTF8Str)] string data);

        [DllImport(MpvDllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern int mpv_set_option(
            IntPtr ctx,
            [MarshalAs(UnmanagedType.LPUTF8Str)] string name,
            MpvFormat format,
            ref long data);

        [DllImport(MpvDllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern int mpv_set_property_string(
            IntPtr ctx,
            [MarshalAs(UnmanagedType.LPUTF8Str)] string name,
            [MarshalAs(UnmanagedType.LPUTF8Str)] string data);

        [DllImport(MpvDllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern int mpv_set_property(
            IntPtr ctx,
            [MarshalAs(UnmanagedType.LPUTF8Str)] string name,
            MpvFormat format,
            ref int data);

        [DllImport(MpvDllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern int mpv_set_property(
            IntPtr ctx,
            [MarshalAs(UnmanagedType.LPUTF8Str)] string name,
            MpvFormat format,
            ref double data);

        [DllImport(MpvDllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern int mpv_get_property(
            IntPtr ctx,
            [MarshalAs(UnmanagedType.LPUTF8Str)] string name,
            MpvFormat format,
            out int data);

        [DllImport(MpvDllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern int mpv_get_property(
            IntPtr ctx,
            [MarshalAs(UnmanagedType.LPUTF8Str)] string name,
            MpvFormat format,
            out double data);

        [DllImport(MpvDllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern int mpv_command(IntPtr ctx, IntPtr args);

        [DllImport(MpvDllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern IntPtr mpv_error_string(int error);
    }
}
