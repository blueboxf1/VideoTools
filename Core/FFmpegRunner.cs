using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace VideoTools.Core;

public sealed class ProcessPauseController
{
    private readonly object _sync = new();
    private Process? _activeProcess;
    private bool _isPaused;
    private bool _isProcessSuspended;
    private TaskCompletionSource<bool>? _resumeTcs;

    public bool IsPaused
    {
        get
        {
            lock (_sync)
                return _isPaused;
        }
    }

    public void AttachProcess(Process process)
    {
        lock (_sync)
        {
            _activeProcess = process;
            _isProcessSuspended = false;
            if (_isPaused)
                TrySuspendLocked(process);
        }
    }

    public void DetachProcess(Process process)
    {
        lock (_sync)
        {
            if (ReferenceEquals(_activeProcess, process))
            {
                if (_isProcessSuspended)
                    TryResumeLocked(process);
                _activeProcess = null;
                _isProcessSuspended = false;
            }
        }
    }

    public void Pause()
    {
        lock (_sync)
        {
            if (_isPaused)
                return;

            _isPaused = true;
            _resumeTcs ??= new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            if (_activeProcess is not null)
                TrySuspendLocked(_activeProcess);
        }
    }

    public void Resume()
    {
        TaskCompletionSource<bool>? tcsToRelease = null;
        lock (_sync)
        {
            if (!_isPaused)
                return;

            _isPaused = false;
            if (_activeProcess is not null && _isProcessSuspended)
                TryResumeLocked(_activeProcess);

            tcsToRelease = _resumeTcs;
            _resumeTcs = null;
        }

        tcsToRelease?.TrySetResult(true);
    }

    public void EnsureResumedForTermination()
    {
        lock (_sync)
        {
            if (_activeProcess is not null && _isProcessSuspended)
                TryResumeLocked(_activeProcess);
        }
    }

    public Task WaitIfPausedAsync(CancellationToken cancellationToken)
    {
        Task? waitTask;
        lock (_sync)
        {
            if (!_isPaused)
                return Task.CompletedTask;

            _resumeTcs ??= new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            waitTask = _resumeTcs.Task;
        }

        return waitTask.WaitAsync(cancellationToken);
    }

    private void TrySuspendLocked(Process process)
    {
        try
        {
            if (!process.HasExited && NtSuspendProcess(process.Handle) == 0)
                _isProcessSuspended = true;
        }
        catch
        {
            // Ignore process suspend failures
        }
    }

    private void TryResumeLocked(Process process)
    {
        try
        {
            if (!process.HasExited)
                _ = NtResumeProcess(process.Handle);
        }
        catch
        {
            // Ignore process resume failures
        }
        finally
        {
            _isProcessSuspended = false;
        }
    }

    [DllImport("ntdll.dll", SetLastError = false)]
    private static extern int NtSuspendProcess(IntPtr processHandle);

    [DllImport("ntdll.dll", SetLastError = false)]
    private static extern int NtResumeProcess(IntPtr processHandle);
}

public sealed class FFmpegExecutionScope
{
    public Action<string, string>? LogCallback { get; }
    public ProcessPauseController? PauseController { get; }

    public FFmpegExecutionScope(Action<string, string>? logCallback, ProcessPauseController? pauseController)
    {
        LogCallback = logCallback;
        PauseController = pauseController;
    }

    public void Log(string level, string message) => LogCallback?.Invoke(level, message);
}

public sealed record FFmpegProgressInfo(
    long Frame,
    double Fps,
    double Speed,
    double Percentage,
    TimeSpan OutTime,
    TimeSpan TotalDuration,
    TimeSpan? EstimatedRemaining,
    long TotalSizeBytes,
    string BitrateText)
{
    public string FormatTelemetryLine()
    {
        string etaText = EstimatedRemaining.HasValue
            ? FormatShortDuration(EstimatedRemaining.Value)
            : "--:--";

        return $"{Percentage:0.#}%  •  {Speed:0.0}x  •  {Fps:0} fps  •  Kalan: {etaText}";
    }

    private static string FormatShortDuration(TimeSpan ts)
    {
        if (ts < TimeSpan.Zero)
            return "00:00";

        return ts.TotalHours >= 1
            ? $"{(int)ts.TotalHours:00}:{ts.Minutes:00}:{ts.Seconds:00}"
            : $"{ts.Minutes:00}:{ts.Seconds:00}";
    }
}

public sealed record FFmpegRunResult(
    bool Success,
    int ExitCode,
    string ErrorOutput,
    TimeSpan Elapsed);

public static class FFmpegRunner
{
    private static readonly AsyncLocal<FFmpegExecutionScope?> _currentScope = new();

    public static FFmpegExecutionScope? CurrentScope => _currentScope.Value;

    public static IDisposable BeginScope(
        Action<string, string>? logCallback,
        ProcessPauseController? pauseController = null)
    {
        FFmpegExecutionScope? previous = _currentScope.Value;
        _currentScope.Value = new FFmpegExecutionScope(logCallback, pauseController);
        return new ScopeRestorer(previous);
    }

    private sealed class ScopeRestorer(FFmpegExecutionScope? previous) : IDisposable
    {
        private bool _disposed;

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _currentScope.Value = previous;
        }
    }

    public static async Task<FFmpegRunResult> RunTwoPassAsync(
        Func<string, (string Pass1Args, string Pass2Args)> buildPassArguments,
        double totalDurationSeconds,
        IProgress<FFmpegProgressInfo>? progress = null,
        CancellationToken cancellationToken = default)
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"VideoTools_2Pass_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        string passLogPrefix = Path.Combine(tempDir, "passlog");

        var totalWatch = Stopwatch.StartNew();

        try
        {
            (string pass1Args, string pass2Args) = buildPassArguments(passLogPrefix);

            var pass1Progress = progress is null
                ? null
                : new Progress<FFmpegProgressInfo>(p =>
                {
                    double scaledPct = Math.Clamp(p.Percentage * 0.45, 0.0, 45.0);
                    progress.Report(p with { Percentage = scaledPct, BitrateText = $"1/2 • {p.BitrateText}" });
                });

            FFmpegRunResult pass1 = await RunAsync(pass1Args, totalDurationSeconds, pass1Progress, cancellationToken);
            if (!pass1.Success)
            {
                totalWatch.Stop();
                return new FFmpegRunResult(false, pass1.ExitCode, $"[1. Geçiş] {pass1.ErrorOutput}", totalWatch.Elapsed);
            }

            var pass2Progress = progress is null
                ? null
                : new Progress<FFmpegProgressInfo>(p =>
                {
                    double scaledPct = Math.Clamp(45.0 + p.Percentage * 0.55, 45.0, 100.0);
                    progress.Report(p with { Percentage = scaledPct, BitrateText = $"2/2 • {p.BitrateText}" });
                });

            FFmpegRunResult pass2 = await RunAsync(pass2Args, totalDurationSeconds, pass2Progress, cancellationToken);
            totalWatch.Stop();
            return new FFmpegRunResult(
                pass2.Success,
                pass2.ExitCode,
                pass2.Success ? string.Empty : $"[2. Geçiş] {pass2.ErrorOutput}",
                totalWatch.Elapsed);
        }
        finally
        {
            try
            {
                if (Directory.Exists(tempDir))
                    Directory.Delete(tempDir, recursive: true);
            }
            catch
            {
                // Ignore temp cleanup failure
            }
        }
    }

    public static async Task<FFmpegRunResult> RunAsync(
        string arguments,
        double totalDurationSeconds,
        IProgress<FFmpegProgressInfo>? progress = null,
        CancellationToken cancellationToken = default)
    {
        string? ffmpegPath = HardwareDetector.ResolveToolPath("ffmpeg.exe");
        if (string.IsNullOrEmpty(ffmpegPath))
            return new FFmpegRunResult(false, -1, "bin_tools/ffmpeg.exe bulunamadı.", TimeSpan.Zero);

        string fullArguments = $"-y -hide_banner -loglevel warning -progress pipe:1 -nostats {arguments}";
        FFmpegExecutionScope? scope = _currentScope.Value;
        scope?.Log("CMD", $"ffmpeg {fullArguments}");

        if (scope?.PauseController is not null)
            await scope.PauseController.WaitIfPausedAsync(cancellationToken);

        var startInfo = new ProcessStartInfo
        {
            FileName = ffmpegPath,
            Arguments = fullArguments,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };

        var stopwatch = Stopwatch.StartNew();
        Process? process = null;

        try
        {
            process = Process.Start(startInfo);
            if (process is null)
                return new FFmpegRunResult(false, -1, "FFmpeg işlemi başlatılamadı.", stopwatch.Elapsed);

            scope?.PauseController?.AttachProcess(process);

            Task<string> stderrTask = ReadStderrAsync(process, scope, cancellationToken);

            await ParseProgressStreamAsync(
                process,
                totalDurationSeconds,
                stopwatch,
                progress,
                cancellationToken);

            await process.WaitForExitAsync(cancellationToken);
            string stderr = await stderrTask;

            stopwatch.Stop();

            if (process.ExitCode == 0 && totalDurationSeconds > 0)
            {
                TimeSpan totalTs = TimeSpan.FromSeconds(totalDurationSeconds);
                double avgSpeed = stopwatch.Elapsed.TotalSeconds > 0.05
                    ? totalDurationSeconds / stopwatch.Elapsed.TotalSeconds
                    : 0;

                progress?.Report(new FFmpegProgressInfo(
                    Frame: 0,
                    Fps: 0,
                    Speed: avgSpeed,
                    Percentage: 100.0,
                    OutTime: totalTs,
                    TotalDuration: totalTs,
                    EstimatedRemaining: TimeSpan.Zero,
                    TotalSizeBytes: 0,
                    BitrateText: "--"));
            }

            return new FFmpegRunResult(process.ExitCode == 0, process.ExitCode, stderr.Trim(), stopwatch.Elapsed);
        }
        catch (OperationCanceledException)
        {
            scope?.PauseController?.EnsureResumedForTermination();
            TryKill(process);
            throw;
        }
        catch (Exception ex)
        {
            scope?.PauseController?.EnsureResumedForTermination();
            TryKill(process);
            stopwatch.Stop();
            return new FFmpegRunResult(false, -1, ex.Message, stopwatch.Elapsed);
        }
        finally
        {
            if (process is not null)
                scope?.PauseController?.DetachProcess(process);
            process?.Dispose();
        }
    }

    private static async Task ParseProgressStreamAsync(
        Process process,
        double totalDurationSeconds,
        Stopwatch stopwatch,
        IProgress<FFmpegProgressInfo>? progress,
        CancellationToken cancellationToken)
    {
        long frame = 0;
        double fps = 0;
        double speed = 0;
        long totalSize = 0;
        string bitrate = "--";
        double outTimeSeconds = 0;
        bool hasOutTimeUs = false;

        TimeSpan totalTs = totalDurationSeconds > 0
            ? TimeSpan.FromSeconds(totalDurationSeconds)
            : TimeSpan.Zero;

        while (true)
        {
            string? line = await process.StandardOutput.ReadLineAsync(cancellationToken);
            if (line is null)
                break;

            int eq = line.IndexOf('=');
            if (eq <= 0)
                continue;

            string key = line[..eq].Trim();
            string value = line[(eq + 1)..].Trim();

            switch (key)
            {
                case "frame":
                    if (long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out long f))
                        frame = f;
                    break;

                case "fps":
                    if (double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out double parsedFps))
                        fps = parsedFps;
                    break;

                case "bitrate":
                    bitrate = value == "N/A" ? "--" : value;
                    break;

                case "total_size":
                    if (long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out long sz))
                        totalSize = sz;
                    break;

                case "out_time_us":
                    if (long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out long us) && us >= 0)
                    {
                        outTimeSeconds = us / 1_000_000.0;
                        hasOutTimeUs = true;
                    }
                    break;

                case "out_time_ms":
                    // FFmpeg historically emits microseconds in out_time_ms; use only as fallback
                    if (!hasOutTimeUs &&
                        long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out long msAsUs) &&
                        msAsUs >= 0)
                    {
                        outTimeSeconds = msAsUs / 1_000_000.0;
                    }
                    break;

                case "out_time":
                    if (!hasOutTimeUs && TimeSpan.TryParse(value, CultureInfo.InvariantCulture, out TimeSpan parsedOut))
                    {
                        outTimeSeconds = Math.Max(0, parsedOut.TotalSeconds);
                    }
                    break;

                case "speed":
                    string cleaned = value.TrimEnd('x', 'X', ' ');
                    if (double.TryParse(cleaned, NumberStyles.Float, CultureInfo.InvariantCulture, out double parsedSpeed) &&
                        parsedSpeed > 0)
                    {
                        speed = parsedSpeed;
                    }
                    break;

                case "progress":
                    bool isEnd = value.Equals("end", StringComparison.OrdinalIgnoreCase);

                    double pct = 0;
                    if (isEnd)
                    {
                        pct = 100.0;
                    }
                    else if (totalDurationSeconds > 0)
                    {
                        pct = Math.Clamp(outTimeSeconds / totalDurationSeconds * 100.0, 0.0, 99.9);
                    }

                    TimeSpan? eta = CalculateEta(totalDurationSeconds, outTimeSeconds, speed, pct, stopwatch.Elapsed, isEnd);

                    progress?.Report(new FFmpegProgressInfo(
                        Frame: frame,
                        Fps: fps,
                        Speed: speed,
                        Percentage: pct,
                        OutTime: TimeSpan.FromSeconds(Math.Max(0, outTimeSeconds)),
                        TotalDuration: totalTs,
                        EstimatedRemaining: eta,
                        TotalSizeBytes: totalSize,
                        BitrateText: bitrate));

                    hasOutTimeUs = false;
                    break;
            }
        }
    }

    private static TimeSpan? CalculateEta(
        double totalDurationSeconds,
        double outTimeSeconds,
        double speed,
        double pct,
        TimeSpan elapsed,
        bool isEnd)
    {
        if (isEnd)
            return TimeSpan.Zero;

        if (totalDurationSeconds <= 0)
            return null;

        double remainingMedia = Math.Max(0, totalDurationSeconds - outTimeSeconds);
        if (speed > 0.01)
            return TimeSpan.FromSeconds(remainingMedia / speed);

        if (pct >= 1.0 && elapsed.TotalSeconds > 0.5)
        {
            double estimatedTotal = elapsed.TotalSeconds / (pct / 100.0);
            return TimeSpan.FromSeconds(Math.Max(0, estimatedTotal - elapsed.TotalSeconds));
        }

        return null;
    }

    private static async Task<string> ReadStderrAsync(
        Process process,
        FFmpegExecutionScope? scope,
        CancellationToken cancellationToken)
    {
        var sb = new StringBuilder();
        try
        {
            while (true)
            {
                string? line = await process.StandardError.ReadLineAsync(cancellationToken);
                if (line is null)
                    break;

                if (!string.IsNullOrWhiteSpace(line))
                    scope?.Log("FFMPEG", line);

                if (sb.Length < 8192)
                    sb.AppendLine(line);
            }
        }
        catch (OperationCanceledException)
        {
            // Expected on cancel
        }

        return sb.ToString();
    }

    private static void TryKill(Process? process)
    {
        if (process is null)
            return;

        try
        {
            if (!process.HasExited)
                process.Kill(entireProcessTree: true);
        }
        catch
        {
            // Ignore cleanup errors
        }
    }
}
