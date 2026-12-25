using System.Globalization;
using System.IO;

namespace VideoTools.Core;

public enum SplitMode
{
    ByDuration,
    ByTargetSize,
    ByPartCount
}

public sealed class SplitOptions
{
    public SplitMode Mode { get; set; } = SplitMode.ByDuration;

    /// <summary>
    /// Chunk duration in seconds when Mode == ByDuration.
    /// </summary>
    public double ChunkDurationSeconds { get; set; } = 60.0;

    /// <summary>
    /// Target maximum size per part in MiB when Mode == ByTargetSize.
    /// </summary>
    public double TargetSizeMb { get; set; } = 25.0;

    /// <summary>
    /// Number of equal parts when Mode == ByPartCount.
    /// </summary>
    public int PartCount { get; set; } = 2;

    public SplitOptions Clone() => new()
    {
        Mode = Mode,
        ChunkDurationSeconds = ChunkDurationSeconds,
        TargetSizeMb = TargetSizeMb,
        PartCount = PartCount
    };

    public string BuildSummaryText() => Mode switch
    {
        SplitMode.ByDuration => $"Süreye göre • {FormatDurationLabel(ChunkDurationSeconds)} parçalar",
        SplitMode.ByTargetSize => $"Hedef boyut • Maks {TargetSizeMb:0.#} MB",
        SplitMode.ByPartCount => $"Eşit bölme • {Math.Max(2, PartCount)} parça",
        _ => "Otomatik bölme"
    };

    private static string FormatDurationLabel(double seconds)
    {
        if (seconds >= 60 && Math.Abs(seconds % 60) < 0.01)
            return $"{seconds / 60:0} dk";
        return $"{seconds:0.#} sn";
    }
}

public sealed record SplitPlanEstimate(
    bool IsValid,
    int EstimatedPartCount,
    double EstimatedPartDurationSeconds,
    double EstimatedPartSizeMb,
    string SummaryText);

public sealed record SplitResult(
    bool Success,
    IReadOnlyList<string> OutputFiles,
    string Message,
    string? ErrorDetails = null,
    TimeSpan Elapsed = default);

public static class SplitService
{
    private const int MaxSplitParts = 500;

    public static SplitPlanEstimate EstimateSplitPlan(MediaInfo? mediaInfo, SplitOptions options)
    {
        if (mediaInfo is null || mediaInfo.DurationSeconds <= 0.1)
        {
            return new SplitPlanEstimate(
                IsValid: false,
                EstimatedPartCount: 0,
                EstimatedPartDurationSeconds: 0,
                EstimatedPartSizeMb: 0,
                SummaryText: "Video yüklendiğinde tahmini parça sayısı hesaplanır.");
        }

        double totalDur = mediaInfo.DurationSeconds;
        double totalMb = mediaInfo.FileSizeBytes / (1024.0 * 1024.0);

        switch (options.Mode)
        {
            case SplitMode.ByDuration:
            {
                double chunkSec = options.ChunkDurationSeconds;
                if (chunkSec < 1.0)
                    return new SplitPlanEstimate(false, 0, 0, 0, "Parça süresi en az 1 saniye olmalıdır.");

                int count = Math.Max(1, (int)Math.Ceiling(totalDur / chunkSec));
                double avgDur = totalDur / count;
                double avgMb = totalMb > 0 ? totalMb / count : 0;

                if (count > MaxSplitParts)
                    return new SplitPlanEstimate(false, count, avgDur, avgMb, $"Çok fazla parça ({count}). Daha uzun bir süre seçin.");

                string sizePart = avgMb > 0 ? $" • ~{avgMb:0.0} MB/parça" : string.Empty;
                return new SplitPlanEstimate(
                    true,
                    count,
                    avgDur,
                    avgMb,
                    $"Tahmini {count} parça • ~{FormatShortDuration(avgDur)}/parça{sizePart}");
            }

            case SplitMode.ByTargetSize:
            {
                double targetMb = options.TargetSizeMb;
                if (targetMb < 1.0)
                    return new SplitPlanEstimate(false, 0, 0, 0, "Hedef boyut en az 1 MB olmalıdır.");

                if (totalMb <= 0.01)
                    return new SplitPlanEstimate(true, 1, totalDur, targetMb, $"Maks {targetMb:0.#} MB parçalar halinde bölünecek.");

                int count = Math.Max(1, (int)Math.Ceiling(totalMb / (targetMb * 0.96)));
                double avgDur = totalDur / count;
                double avgMb = Math.Min(targetMb, totalMb / count);

                if (count > MaxSplitParts)
                    return new SplitPlanEstimate(false, count, avgDur, avgMb, $"Çok fazla parça (~{count}). Daha büyük MB seçin.");

                return new SplitPlanEstimate(
                    true,
                    count,
                    avgDur,
                    avgMb,
                    $"Tahmini ~{count} parça • ≤ {targetMb:0.#} MB • ~{FormatShortDuration(avgDur)}/parça");
            }

            case SplitMode.ByPartCount:
            {
                int count = options.PartCount;
                if (count < 2)
                    return new SplitPlanEstimate(false, count, 0, 0, "Parça sayısı en az 2 olmalıdır.");
                if (count > MaxSplitParts)
                    return new SplitPlanEstimate(false, count, 0, 0, $"En fazla {MaxSplitParts} parça desteklenir.");

                double avgDur = totalDur / count;
                if (avgDur < 0.5)
                    return new SplitPlanEstimate(false, count, avgDur, 0, "Parça başına süre çok kısa.");

                double avgMb = totalMb > 0 ? totalMb / count : 0;
                string sizePart = avgMb > 0 ? $" • ~{avgMb:0.0} MB/parça" : string.Empty;
                return new SplitPlanEstimate(
                    true,
                    count,
                    avgDur,
                    avgMb,
                    $"{count} eşit parça • ~{FormatShortDuration(avgDur)}/parça{sizePart}");
            }

            default:
                return new SplitPlanEstimate(false, 0, 0, 0, "Geçersiz bölme modu.");
        }
    }

    public static async Task<SplitResult> SplitAsync(
        string inputFilePath,
        string outputDirectory,
        SplitOptions options,
        MediaInfo? mediaInfo = null,
        IProgress<FFmpegProgressInfo>? progress = null,
        CancellationToken cancellationToken = default)
    {
        if (!File.Exists(inputFilePath))
            return new SplitResult(false, [], "Kaynak video dosyası bulunamadı.");

        MediaInfo? info = mediaInfo ?? await FFprobeService.ProbeMediaAsync(inputFilePath, cancellationToken);
        if (info is null || info.DurationSeconds <= 0.1)
            return new SplitResult(false, [], "Video süresi analiz edilemedi (FFprobe başarısız).");

        SplitPlanEstimate estimate = EstimateSplitPlan(info, options);
        if (!estimate.IsValid)
            return new SplitResult(false, [], estimate.SummaryText);

        Directory.CreateDirectory(outputDirectory);

        return options.Mode switch
        {
            SplitMode.ByDuration => await SplitByDurationAsync(inputFilePath, outputDirectory, options.ChunkDurationSeconds, info.DurationSeconds, progress, cancellationToken),
            SplitMode.ByPartCount => await SplitByPartCountAsync(inputFilePath, outputDirectory, options.PartCount, info.DurationSeconds, progress, cancellationToken),
            SplitMode.ByTargetSize => await SplitByTargetSizeAsync(inputFilePath, outputDirectory, options.TargetSizeMb, info, progress, cancellationToken),
            _ => new SplitResult(false, [], "Desteklenmeyen bölme modu.")
        };
    }

    private static async Task<SplitResult> SplitByDurationAsync(
        string inputFilePath,
        string outputDirectory,
        double chunkDurationSeconds,
        double totalDurationSeconds,
        IProgress<FFmpegProgressInfo>? progress,
        CancellationToken cancellationToken)
    {
        string baseName = Path.GetFileNameWithoutExtension(inputFilePath);
        string ext = NormalizeExtension(Path.GetExtension(inputFilePath));
        string prefix = $"{baseName}_part";
        string escapedPattern = BuildSegmentOutputPattern(outputDirectory, prefix, ext);

        string segTimeStr = Math.Max(1.0, chunkDurationSeconds).ToString("0.###", CultureInfo.InvariantCulture);
        string args = $"-i \"{inputFilePath}\" -map 0:v? -map 0:a? -map 0:s? -c copy -f segment -segment_time {segTimeStr} -segment_start_number 1 -reset_timestamps 1 \"{escapedPattern}\"";

        DateTime startedUtc = DateTime.UtcNow.AddSeconds(-1);
        FFmpegRunResult run = await FFmpegRunner.RunAsync(args, totalDurationSeconds, progress, cancellationToken);
        if (!run.Success)
        {
            return new SplitResult(
                false,
                [],
                "Süreye göre bölme sırasında FFmpeg hatası oluştu.",
                string.IsNullOrWhiteSpace(run.ErrorOutput) ? $"Çıkış kodu: {run.ExitCode}" : run.ErrorOutput,
                run.Elapsed);
        }

        List<string> files = CollectGeneratedParts(outputDirectory, prefix, ext, startedUtc);
        return new SplitResult(
            true,
            files,
            $"{files.Count} parça kayıpsız olarak oluşturuldu ({Path.GetFileName(outputDirectory)}).",
            Elapsed: run.Elapsed);
    }

    private static async Task<SplitResult> SplitByPartCountAsync(
        string inputFilePath,
        string outputDirectory,
        int partCount,
        double totalDurationSeconds,
        IProgress<FFmpegProgressInfo>? progress,
        CancellationToken cancellationToken)
    {
        int safeCount = Math.Clamp(partCount, 2, MaxSplitParts);
        double step = totalDurationSeconds / safeCount;

        var splitPoints = new List<string>(safeCount - 1);
        for (int i = 1; i < safeCount; i++)
        {
            splitPoints.Add((step * i).ToString("0.###", CultureInfo.InvariantCulture));
        }

        string segmentTimes = string.Join(",", splitPoints);
        string baseName = Path.GetFileNameWithoutExtension(inputFilePath);
        string ext = NormalizeExtension(Path.GetExtension(inputFilePath));
        string prefix = $"{baseName}_part";
        string escapedPattern = BuildSegmentOutputPattern(outputDirectory, prefix, ext);

        string args = $"-i \"{inputFilePath}\" -map 0:v? -map 0:a? -map 0:s? -c copy -f segment -segment_times {segmentTimes} -segment_start_number 1 -reset_timestamps 1 \"{escapedPattern}\"";

        DateTime startedUtc = DateTime.UtcNow.AddSeconds(-1);
        FFmpegRunResult run = await FFmpegRunner.RunAsync(args, totalDurationSeconds, progress, cancellationToken);
        if (!run.Success)
        {
            return new SplitResult(
                false,
                [],
                "Eşit parçalara bölme sırasında FFmpeg hatası oluştu.",
                string.IsNullOrWhiteSpace(run.ErrorOutput) ? $"Çıkış kodu: {run.ExitCode}" : run.ErrorOutput,
                run.Elapsed);
        }

        List<string> files = CollectGeneratedParts(outputDirectory, prefix, ext, startedUtc);
        return new SplitResult(
            true,
            files,
            $"{files.Count} eşit parça kayıpsız olarak oluşturuldu ({Path.GetFileName(outputDirectory)}).",
            Elapsed: run.Elapsed);
    }

    private static async Task<SplitResult> SplitByTargetSizeAsync(
        string inputFilePath,
        string outputDirectory,
        double targetSizeMb,
        MediaInfo mediaInfo,
        IProgress<FFmpegProgressInfo>? progress,
        CancellationToken cancellationToken)
    {
        var totalWatch = System.Diagnostics.Stopwatch.StartNew();
        long targetBytes = (long)(Math.Max(1.0, targetSizeMb) * 1024.0 * 1024.0);
        // Leave ~1.5% headroom for container trailer/moov atom flush
        long fsLimitBytes = Math.Max(256 * 1024, (long)(targetBytes * 0.985));

        string baseName = Path.GetFileNameWithoutExtension(inputFilePath);
        string ext = NormalizeExtension(Path.GetExtension(inputFilePath));
        double totalDuration = mediaInfo.DurationSeconds;

        IReadOnlyList<double> keyframes = mediaInfo.Keyframes.Count > 0
            ? mediaInfo.Keyframes
            : await FFprobeService.ProbeKeyframesAsync(inputFilePath, cancellationToken);

        var outputFiles = new List<string>();
        double currentStart = 0;
        int partIndex = 1;

        while (currentStart < totalDuration - 0.25 && partIndex <= MaxSplitParts)
        {
            cancellationToken.ThrowIfCancellationRequested();

            string partPath = Path.Combine(outputDirectory, $"{baseName}_part{partIndex:000}{ext}");
            string startStr = currentStart.ToString("0.###", CultureInfo.InvariantCulture);
            double remainingDuration = Math.Max(0.1, totalDuration - currentStart);

            double capturedStart = currentStart;
            var partProgress = new Progress<FFmpegProgressInfo>(p =>
            {
                double globalOut = Math.Clamp(capturedStart + p.OutTime.TotalSeconds, 0, totalDuration);
                double globalPct = Math.Clamp(globalOut / totalDuration * 100.0, 0, 99.9);
                TimeSpan? eta = p.Speed > 0.01
                    ? TimeSpan.FromSeconds(Math.Max(0, (totalDuration - globalOut) / p.Speed))
                    : null;

                progress?.Report(new FFmpegProgressInfo(
                    Frame: p.Frame,
                    Fps: p.Fps,
                    Speed: p.Speed,
                    Percentage: globalPct,
                    OutTime: TimeSpan.FromSeconds(globalOut),
                    TotalDuration: TimeSpan.FromSeconds(totalDuration),
                    EstimatedRemaining: eta,
                    TotalSizeBytes: p.TotalSizeBytes,
                    BitrateText: p.BitrateText));
            });

            string faststart = ext.Equals(".mp4", StringComparison.OrdinalIgnoreCase) ||
                               ext.Equals(".mov", StringComparison.OrdinalIgnoreCase)
                ? "-movflags +faststart "
                : string.Empty;

            string args = $"-ss {startStr} -i \"{inputFilePath}\" -map 0:v? -map 0:a? -map 0:s? -c copy -fs {fsLimitBytes} -avoid_negative_ts make_zero {faststart}\"{partPath}\"";
            FFmpegRunResult run = await FFmpegRunner.RunAsync(args, remainingDuration, partProgress, cancellationToken);

            if (!run.Success || !File.Exists(partPath))
            {
                totalWatch.Stop();
                return new SplitResult(
                    false,
                    outputFiles,
                    $"Parça #{partIndex} oluşturulurken FFmpeg hatası oluştu.",
                    string.IsNullOrWhiteSpace(run.ErrorOutput) ? $"Çıkış kodu: {run.ExitCode}" : run.ErrorOutput,
                    totalWatch.Elapsed);
            }

            long producedBytes = new FileInfo(partPath).Length;
            MediaInfo? partInfo = await FFprobeService.ProbeMediaAsync(partPath, cancellationToken);
            double partDuration = partInfo?.DurationSeconds ?? 0;

            if (partDuration <= 0.1 || producedBytes < 1024)
            {
                TryDeleteFile(partPath);
                totalWatch.Stop();
                return new SplitResult(
                    false,
                    outputFiles,
                    $"Hedef boyut ({targetSizeMb:0.#} MB) tek bir keyframe aralığı için çok küçük. Daha büyük bir boyut seçin.",
                    Elapsed: totalWatch.Elapsed);
            }

            outputFiles.Add(partPath);

            double rawNextStart = currentStart + partDuration;
            bool reachedEnd = rawNextStart >= totalDuration - 0.35 ||
                              (producedBytes < fsLimitBytes * 0.85 && rawNextStart >= totalDuration - 2.0);
            if (reachedEnd)
                break;

            double nextStart = AlignNextKeyframe(keyframes, currentStart, rawNextStart);
            if (nextStart <= currentStart + 0.05)
                nextStart = rawNextStart;

            currentStart = nextStart;
            partIndex++;
        }

        totalWatch.Stop();
        progress?.Report(new FFmpegProgressInfo(
            Frame: 0,
            Fps: 0,
            Speed: totalWatch.Elapsed.TotalSeconds > 0.05 ? totalDuration / totalWatch.Elapsed.TotalSeconds : 0,
            Percentage: 100.0,
            OutTime: TimeSpan.FromSeconds(totalDuration),
            TotalDuration: TimeSpan.FromSeconds(totalDuration),
            EstimatedRemaining: TimeSpan.Zero,
            TotalSizeBytes: 0,
            BitrateText: "--"));

        return new SplitResult(
            true,
            outputFiles,
            $"{outputFiles.Count} parça (≤ {targetSizeMb:0.#} MB) kayıpsız olarak oluşturuldu.",
            Elapsed: totalWatch.Elapsed);
    }

    private static double AlignNextKeyframe(IReadOnlyList<double> keyframes, double previousStart, double rawNextStart)
    {
        if (keyframes.Count == 0)
            return rawNextStart;

        // Find the closest keyframe >= rawNextStart - 0.15 that advances beyond previousStart
        double best = rawNextStart;
        double bestDist = double.MaxValue;

        foreach (double kf in keyframes)
        {
            if (kf <= previousStart + 0.25)
                continue;

            double dist = Math.Abs(kf - rawNextStart);
            if (dist < bestDist && dist <= 2.5)
            {
                bestDist = dist;
                best = kf;
            }
            else if (kf > rawNextStart + 2.5)
            {
                break;
            }
        }

        return best;
    }

    private static string BuildSegmentOutputPattern(string outputDirectory, string prefix, string ext)
    {
        string escapedDir = outputDirectory.Replace("%", "%%");
        string escapedPrefix = prefix.Replace("%", "%%");
        string escapedExt = ext.Replace("%", "%%");
        return Path.Combine(escapedDir, $"{escapedPrefix}%03d{escapedExt}");
    }

    private static List<string> CollectGeneratedParts(string outputDirectory, string prefix, string ext, DateTime? minWriteUtc = null)
    {
        if (!Directory.Exists(outputDirectory))
            return [];

        List<string> all = Directory.EnumerateFiles(outputDirectory, $"{prefix}*{ext}")
            .OrderBy(p => p, StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (!minWriteUtc.HasValue)
            return all;

        List<string> recent = all
            .Where(p => File.GetLastWriteTimeUtc(p) >= minWriteUtc.Value)
            .ToList();

        return recent.Count > 0 ? recent : all;
    }

    private static string NormalizeExtension(string ext)
        => string.IsNullOrWhiteSpace(ext) ? ".mp4" : ext;

    private static string FormatShortDuration(double seconds)
    {
        TimeSpan ts = TimeSpan.FromSeconds(Math.Max(0, seconds));
        if (ts.TotalHours >= 1)
            return $"{(int)ts.TotalHours} sa {ts.Minutes:00} dk";
        if (ts.TotalMinutes >= 1)
            return $"{(int)ts.TotalMinutes} dk {ts.Seconds:00} sn";
        return $"{seconds:0.0} sn";
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch
        {
            // Ignore cleanup errors
        }
    }
}
