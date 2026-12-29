using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using VideoTools.Models;

namespace VideoTools.Core;

public enum CutAccuracyMode
{
    FrameAccurate,
    SmartCut,
    KeyframeCopy
}

public sealed class VideoCutOptions
{
    public CutAccuracyMode Mode { get; set; } = CutAccuracyMode.FrameAccurate;
    public bool RemoveSelectedMode { get; set; }
    public HardwareAcceleratorInfo? Hardware { get; set; }
    public MediaInfo? MediaInfo { get; set; }
    public AudioStreamOptions? AudioOptions { get; set; }
    public int QualityValue { get; set; } = 18;

    public VideoCutOptions Clone() => new()
    {
        Mode = Mode,
        RemoveSelectedMode = RemoveSelectedMode,
        Hardware = Hardware,
        MediaInfo = MediaInfo,
        AudioOptions = AudioOptions?.Clone(),
        QualityValue = QualityValue
    };
}

public sealed record CutSegment(double StartSeconds, double EndSeconds)
{
    public double DurationSeconds => Math.Max(0, EndSeconds - StartSeconds);
}

public sealed record LosslessCutProgress(
    int CurrentStep,
    int TotalSteps,
    string StatusMessage,
    double? Percent = null,
    string? Telemetry = null);

public sealed record LosslessCutResult(
    bool Success,
    IReadOnlyList<string> OutputFiles,
    string Message,
    string? ErrorDetails = null);

public static class LosslessCutService
{
    private const double MinSegmentDuration = 0.05;
    private const double KeyframeMatchTolerance = 0.03;
    private const int MaxSinglePassFilterSegments = 16;

    public static string FormatFfmpegTime(double seconds)
    {
        if (double.IsNaN(seconds) || double.IsInfinity(seconds) || seconds <= 0)
            return "0";

        return seconds.ToString("0.######", CultureInfo.InvariantCulture);
    }

    public static List<CutSegment> ResolveEffectiveSegments(
        IReadOnlyList<CutSegment> userSegments,
        double totalDurationSeconds,
        bool removeSelectedMode)
    {
        double maxDur = totalDurationSeconds > 0 ? totalDurationSeconds : double.MaxValue;

        var cleaned = new List<CutSegment>(userSegments.Count);
        foreach (CutSegment seg in userSegments)
        {
            double s = Math.Clamp(Math.Min(seg.StartSeconds, seg.EndSeconds), 0, maxDur);
            double e = Math.Clamp(Math.Max(seg.StartSeconds, seg.EndSeconds), 0, maxDur);
            if (e - s > MinSegmentDuration)
                cleaned.Add(new CutSegment(s, e));
        }

        cleaned.Sort((a, b) => a.StartSeconds.CompareTo(b.StartSeconds));

        if (!removeSelectedMode)
            return cleaned;

        if (totalDurationSeconds <= MinSegmentDuration)
            return [];

        if (cleaned.Count == 0)
            return [new CutSegment(0, totalDurationSeconds)];

        // Merge overlapping or touching removal ranges
        var mergedRemovals = new List<CutSegment>(cleaned.Count);
        CutSegment current = cleaned[0];
        for (int i = 1; i < cleaned.Count; i++)
        {
            CutSegment next = cleaned[i];
            if (next.StartSeconds <= current.EndSeconds + 0.01)
            {
                current = new CutSegment(current.StartSeconds, Math.Max(current.EndSeconds, next.EndSeconds));
            }
            else
            {
                mergedRemovals.Add(current);
                current = next;
            }
        }
        mergedRemovals.Add(current);

        // Build complement intervals to keep
        var keep = new List<CutSegment>(mergedRemovals.Count + 1);
        double cursor = 0;
        foreach (CutSegment rm in mergedRemovals)
        {
            if (rm.StartSeconds - cursor > MinSegmentDuration)
                keep.Add(new CutSegment(cursor, rm.StartSeconds));

            cursor = Math.Max(cursor, rm.EndSeconds);
        }

        if (totalDurationSeconds - cursor > MinSegmentDuration)
            keep.Add(new CutSegment(cursor, totalDurationSeconds));

        return keep;
    }

    public static double? FindPreviousOrCurrentKeyframe(
        IReadOnlyList<double> keyframes,
        double seconds,
        double tolerance = KeyframeMatchTolerance)
    {
        if (keyframes.Count == 0)
            return null;

        double target = seconds + tolerance;
        double? result = null;
        for (int i = 0; i < keyframes.Count; i++)
        {
            if (keyframes[i] <= target)
                result = keyframes[i];
            else
                break;
        }

        return result;
    }

    public static double? FindFirstKeyframeAfter(
        IReadOnlyList<double> keyframes,
        double seconds,
        double minDelta = KeyframeMatchTolerance)
    {
        if (keyframes.Count == 0)
            return null;

        double threshold = seconds + minDelta;
        for (int i = 0; i < keyframes.Count; i++)
        {
            if (keyframes[i] >= threshold)
                return keyframes[i];
        }

        return null;
    }

    public static double ComputeSafeKeyframeSeekTime(IReadOnlyList<double> keyframes, double keyframeTime)
    {
        if (keyframeTime <= 0.0005)
            return 0;

        double eps = 0.004;
        for (int i = 0; i < keyframes.Count; i++)
        {
            if (keyframes[i] > keyframeTime + 0.001)
            {
                double gap = keyframes[i] - keyframeTime;
                eps = Math.Min(0.004, gap * 0.15);
                break;
            }
        }

        return Math.Max(0, keyframeTime + eps);
    }

    public static (double CoarseSeek, double FineSeek, double EffectiveTarget) ComputeHybridKeyframeSeek(
        IReadOnlyList<double> keyframes,
        double keyframeTime,
        MediaInfo? mediaInfo = null)
    {
        if (keyframeTime <= KeyframeMatchTolerance)
            return (0, 0, 0);

        double prevKf = 0;
        for (int i = 0; i < keyframes.Count; i++)
        {
            if (keyframes[i] < keyframeTime - KeyframeMatchTolerance)
                prevKf = keyframes[i];
            else
                break;
        }

        double gapBefore = Math.Max(0.05, keyframeTime - prevKf);
        double fps = mediaInfo is { Fps: > 1 and <= 240 } ? mediaInfo.Fps : 30.0;
        int bFrames = Math.Clamp(mediaInfo?.PrimaryVideoStream?.HasBFrames ?? 2, 0, 6);
        double dtsMargin = Math.Min(gapBefore * 0.4, Math.Max(0.15, (bFrames + 2) / fps));
        double target = Math.Max(0, keyframeTime - dtsMargin);

        if (target > 1.5)
        {
            double coarse = Math.Max(0, target - 1.0);
            double fine = target - coarse;
            return (coarse, fine, target);
        }

        return (0, target, target);
    }

    public static double EvaluateKeyframeStartOffset(IReadOnlyList<double> keyframes, double startSeconds)
    {
        if (startSeconds <= KeyframeMatchTolerance || keyframes.Count == 0)
            return 0;

        double? prevOrCurrent = FindPreviousOrCurrentKeyframe(keyframes, startSeconds, KeyframeMatchTolerance);
        if (!prevOrCurrent.HasValue)
            return 0;

        double delta = startSeconds - prevOrCurrent.Value;
        return delta > KeyframeMatchTolerance ? delta : 0;
    }

    public static string BuildKeyframeCopyArgs(
        string inputFilePath,
        string outputFilePath,
        CutSegment segment,
        IReadOnlyList<double>? keyframes,
        AudioStreamOptions? audioOptions,
        MediaInfo? mediaInfo = null)
    {
        double start = Math.Max(0, segment.StartSeconds);
        double end = Math.Max(start, segment.EndSeconds);
        double coarseSeek = start;
        double fineSeek = 0;
        double effectiveStart = start;

        if (keyframes is { Count: > 0 } && start > KeyframeMatchTolerance)
        {
            double? kf = FindPreviousOrCurrentKeyframe(keyframes, start, KeyframeMatchTolerance);
            if (kf.HasValue && kf.Value > KeyframeMatchTolerance)
            {
                (coarseSeek, fineSeek, effectiveStart) = ComputeHybridKeyframeSeek(keyframes, kf.Value, mediaInfo);
            }
            else if (kf.HasValue)
            {
                coarseSeek = 0;
                fineSeek = 0;
                effectiveStart = 0;
            }
        }

        double duration = Math.Max(MinSegmentDuration, end - effectiveStart);
        string ext = NormalizeExtension(outputFilePath, inputFilePath);
        string mapAndMute = BuildStreamCopyMappingArgs(audioOptions, mediaInfo, ext, out _);
        string faststart = NeedsFastStart(ext) ? " -movflags +faststart" : string.Empty;
        string preInput = coarseSeek > 0 ? $"-ss {FormatFfmpegTime(coarseSeek)} " : string.Empty;
        string postInput = fineSeek > 0 ? $"-ss {FormatFfmpegTime(fineSeek)} " : string.Empty;

        return $"{preInput}-i \"{inputFilePath}\" {postInput}-t {FormatFfmpegTime(duration)} {mapAndMute} -c copy -avoid_negative_ts make_zero{faststart} \"{outputFilePath}\"";
    }

    public static string BuildFrameAccurateSingleSegmentArgs(
        string inputFilePath,
        string outputFilePath,
        CutSegment segment,
        HardwareAcceleratorInfo? hardware,
        AudioStreamOptions? audioOptions,
        MediaInfo? mediaInfo = null,
        int qualityValue = 18,
        bool forceCpu = false)
    {
        string ext = NormalizeExtension(outputFilePath, inputFilePath);
        string startStr = FormatFfmpegTime(segment.StartSeconds);
        string durStr = FormatFfmpegTime(segment.DurationSeconds);

        bool isWebM = ext.Equals(".webm", StringComparison.OrdinalIgnoreCase);
        bool isMkv = ext.Equals(".mkv", StringComparison.OrdinalIgnoreCase);
        bool preferHevc = !isWebM &&
                          mediaInfo?.VideoCodec.Equals("hevc", StringComparison.OrdinalIgnoreCase) == true &&
                          (ext.Equals(".mkv", StringComparison.OrdinalIgnoreCase) ||
                           ext.Equals(".mp4", StringComparison.OrdinalIgnoreCase) ||
                           ext.Equals(".mov", StringComparison.OrdinalIgnoreCase));

        string videoEncoderArgs = BuildAccurateVideoEncoderArgs(
            isWebM,
            preferHevc,
            forceCpu ? null : hardware,
            qualityValue,
            mediaInfo);

        string audioMapAndCodec = BuildAccurateAudioArgs(audioOptions, mediaInfo, isWebM, inputIndex: 0);
        string subArgs = isMkv ? " -map 0:s? -c:s copy" : string.Empty;
        string faststart = NeedsFastStart(ext) ? " -movflags +faststart" : string.Empty;

        return $"-ss {startStr} -i \"{inputFilePath}\" -t {durStr} -map 0:v:0 {videoEncoderArgs}{audioMapAndCodec}{subArgs} -avoid_negative_ts make_zero{faststart} \"{outputFilePath}\"";
    }

    public static string BuildFrameAccurateMultiSegmentFilterArgs(
        string inputFilePath,
        string outputFilePath,
        IReadOnlyList<CutSegment> segments,
        HardwareAcceleratorInfo? hardware,
        AudioStreamOptions? audioOptions,
        MediaInfo? mediaInfo,
        int qualityValue = 18,
        bool forceCpu = false)
    {
        string ext = NormalizeExtension(outputFilePath, inputFilePath);
        bool isWebM = ext.Equals(".webm", StringComparison.OrdinalIgnoreCase);
        bool preferHevc = !isWebM &&
                          mediaInfo?.VideoCodec.Equals("hevc", StringComparison.OrdinalIgnoreCase) == true &&
                          (ext.Equals(".mkv", StringComparison.OrdinalIgnoreCase) ||
                           ext.Equals(".mp4", StringComparison.OrdinalIgnoreCase) ||
                           ext.Equals(".mov", StringComparison.OrdinalIgnoreCase));

        List<int> audioIndices = ResolveSelectedAudioStreamIndices(audioOptions, mediaInfo);
        int audioCount = audioIndices.Count;

        var inputs = new StringBuilder();
        var filter = new StringBuilder();
        var concatInputs = new StringBuilder();

        for (int i = 0; i < segments.Count; i++)
        {
            CutSegment seg = segments[i];
            inputs.Append($"-ss {FormatFfmpegTime(seg.StartSeconds)} -t {FormatFfmpegTime(seg.DurationSeconds)} -i \"{inputFilePath}\" ");

            filter.Append($"[{i}:v:0]setpts=PTS-STARTPTS[v{i}];");
            concatInputs.Append($"[v{i}]");

            for (int a = 0; a < audioCount; a++)
            {
                int srcIdx = audioIndices[a];
                filter.Append($"[{i}:a:{srcIdx}]aresample=async=1:first_pts=0,asetpts=PTS-STARTPTS[a{i}_{a}];");
                concatInputs.Append($"[a{i}_{a}]");
            }
        }

        filter.Append(concatInputs);
        filter.Append($"concat=n={segments.Count}:v=1:a={audioCount}[vout]");
        for (int a = 0; a < audioCount; a++)
            filter.Append($"[aout{a}]");

        var maps = new StringBuilder("-map \"[vout]\" ");
        string audioCodecArgs;
        if (audioCount == 0)
        {
            audioCodecArgs = " -an";
        }
        else
        {
            for (int a = 0; a < audioCount; a++)
                maps.Append($"-map \"[aout{a}]\" ");

            audioCodecArgs = isWebM
                ? " -c:a libopus -b:a 192k"
                : " -c:a aac -b:a 192k";
        }

        string videoEncoderArgs = BuildAccurateVideoEncoderArgs(
            isWebM,
            preferHevc,
            forceCpu ? null : hardware,
            qualityValue,
            mediaInfo);

        string faststart = NeedsFastStart(ext) ? " -movflags +faststart" : string.Empty;

        return $"{inputs}-filter_complex \"{filter}\" {maps}{videoEncoderArgs}{audioCodecArgs} -avoid_negative_ts make_zero{faststart} \"{outputFilePath}\"";
    }

    public static string BuildSmartCutLeadInArgs(
        string inputFilePath,
        string headOutputPath,
        double startSeconds,
        double headDurationSeconds,
        MediaInfo mediaInfo,
        int qualityValue = 17)
    {
        bool isHevc = mediaInfo.VideoCodec.Equals("hevc", StringComparison.OrdinalIgnoreCase);
        MediaStreamInfo? vStream = mediaInfo.PrimaryVideoStream;
        string encoder = isHevc ? "libx265" : "libx264";
        int q = Math.Clamp(qualityValue, 12, 24);
        string ext = NormalizeExtension(headOutputPath, inputFilePath);

        var sb = new StringBuilder();
        sb.Append($"-ss {FormatFfmpegTime(startSeconds)} -i \"{inputFilePath}\" -t {FormatFfmpegTime(headDurationSeconds)} ");
        sb.Append("-map 0:v:0 -an -sn ");
        sb.Append($"-c:v {encoder} -preset fast -crf {q} -pix_fmt yuv420p ");

        string? profile = MapEncoderProfile(vStream?.Profile, isHevc);
        if (!string.IsNullOrEmpty(profile))
            sb.Append($"-profile:v {profile} ");

        string? level = MapEncoderLevel(vStream?.Level ?? 0, isHevc);
        if (!string.IsNullOrEmpty(level))
            sb.Append($"-level:v {level} ");

        if (!isHevc && vStream is { HasBFrames: >= 0 and <= 4 })
            sb.Append($"-bf {vStream.HasBFrames} ");

        AppendColorMetadataArgs(sb, vStream);

        if (NeedsFastStart(ext) && mediaInfo.VideoTimeScale > 0)
            sb.Append($"-video_track_timescale {mediaInfo.VideoTimeScale} ");

        if (isHevc)
        {
            string x265Params = vStream is { HasBFrames: >= 0 and <= 4 }
                ? $"log-level=error:bframes={vStream.HasBFrames}"
                : "log-level=error";
            sb.Append($"-tag:v hvc1 -x265-params {x265Params} ");
        }

        sb.Append($"-avoid_negative_ts make_zero \"{headOutputPath}\"");
        return sb.ToString();
    }

    public static async Task<LosslessCutResult> CutSingleSegmentAsync(
        string inputFilePath,
        string outputFilePath,
        CutSegment segment,
        IProgress<LosslessCutProgress>? progress = null,
        CancellationToken cancellationToken = default,
        AudioStreamOptions? audioOptions = null,
        VideoCutOptions? cutOptions = null)
    {
        string? ffmpegPath = HardwareDetector.ResolveToolPath("ffmpeg.exe");
        if (string.IsNullOrEmpty(ffmpegPath))
            return new LosslessCutResult(false, [], "bin_tools/ffmpeg.exe bulunamadı.");

        if (!File.Exists(inputFilePath))
            return new LosslessCutResult(false, [], "Kaynak video dosyası bulunamadı.");

        if (segment.DurationSeconds <= 0.01)
            return new LosslessCutResult(false, [], "Geçersiz kesim aralığı.");

        VideoCutOptions effectiveOptions = ResolveOptions(cutOptions, audioOptions);
        EnsureParentDirectory(outputFilePath);

        string modeLabel = GetModeActionLabel(effectiveOptions.Mode);
        progress?.Report(new LosslessCutProgress(1, 1, $"{modeLabel} yapılıyor...", 0, $"0% • {modeLabel}"));

        (bool ok, string stderr, string usedNote) = await ExecuteSingleSegmentCutAsync(
            inputFilePath, outputFilePath, segment, effectiveOptions, progress, 1, 1, cancellationToken);

        return ok
            ? new LosslessCutResult(true, [outputFilePath], $"{usedNote} tamamlandı: {Path.GetFileName(outputFilePath)}")
            : new LosslessCutResult(false, [], $"{modeLabel} sırasında FFmpeg hatası oluştu.", stderr);
    }

    public static async Task<LosslessCutResult> CutMultipleSegmentsSeparateAsync(
        string inputFilePath,
        string outputDirectory,
        IReadOnlyList<CutSegment> segments,
        IProgress<LosslessCutProgress>? progress = null,
        CancellationToken cancellationToken = default,
        AudioStreamOptions? audioOptions = null,
        VideoCutOptions? cutOptions = null)
    {
        string? ffmpegPath = HardwareDetector.ResolveToolPath("ffmpeg.exe");
        if (string.IsNullOrEmpty(ffmpegPath))
            return new LosslessCutResult(false, [], "bin_tools/ffmpeg.exe bulunamadı.");

        if (!File.Exists(inputFilePath))
            return new LosslessCutResult(false, [], "Kaynak video dosyası bulunamadı.");

        if (segments.Count == 0)
            return new LosslessCutResult(false, [], "Kesilecek segment seçilmedi.");

        Directory.CreateDirectory(outputDirectory);
        VideoCutOptions effectiveOptions = await PrepareOptionsWithMediaAsync(inputFilePath, cutOptions, audioOptions, cancellationToken);
        string modeLabel = GetModeActionLabel(effectiveOptions.Mode);

        string baseName = Path.GetFileNameWithoutExtension(inputFilePath);
        string ext = Path.GetExtension(inputFilePath);
        if (string.IsNullOrWhiteSpace(ext)) ext = ".mp4";
        var outputs = new List<string>(segments.Count);

        for (int i = 0; i < segments.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();

            string outFile = Path.Combine(outputDirectory, $"{baseName}_part{i + 1:00}{ext}");
            double basePct = 100.0 * i / segments.Count;
            progress?.Report(new LosslessCutProgress(
                i + 1,
                segments.Count,
                $"Segment {i + 1}/{segments.Count} ({modeLabel})...",
                basePct,
                $"{basePct:0}% • {modeLabel} • {i + 1}/{segments.Count}"));

            (bool ok, string stderr, _) = await ExecuteSingleSegmentCutAsync(
                inputFilePath, outFile, segments[i], effectiveOptions, progress, i + 1, segments.Count, cancellationToken);

            if (!ok)
            {
                return new LosslessCutResult(
                    false,
                    outputs,
                    $"Segment {i + 1} kesilirken hata oluştu.",
                    stderr);
            }

            outputs.Add(outFile);
        }

        return new LosslessCutResult(true, outputs, $"{outputs.Count} segment ({modeLabel}) dışa aktarıldı.");
    }

    public static async Task<LosslessCutResult> CutAndMergeSegmentsAsync(
        string inputFilePath,
        string outputFilePath,
        IReadOnlyList<CutSegment> segments,
        IProgress<LosslessCutProgress>? progress = null,
        CancellationToken cancellationToken = default,
        AudioStreamOptions? audioOptions = null,
        VideoCutOptions? cutOptions = null)
    {
        if (segments.Count == 1)
            return await CutSingleSegmentAsync(inputFilePath, outputFilePath, segments[0], progress, cancellationToken, audioOptions, cutOptions);

        string? ffmpegPath = HardwareDetector.ResolveToolPath("ffmpeg.exe");
        if (string.IsNullOrEmpty(ffmpegPath))
            return new LosslessCutResult(false, [], "bin_tools/ffmpeg.exe bulunamadı.");

        if (!File.Exists(inputFilePath))
            return new LosslessCutResult(false, [], "Kaynak video dosyası bulunamadı.");

        if (segments.Count == 0)
            return new LosslessCutResult(false, [], "Birleştirilecek segment seçilmedi.");

        EnsureParentDirectory(outputFilePath);
        VideoCutOptions effectiveOptions = await PrepareOptionsWithMediaAsync(inputFilePath, cutOptions, audioOptions, cancellationToken);

        // Single-pass filter_complex concat for FrameAccurate mode (<= 16 segments)
        if (effectiveOptions.Mode == CutAccuracyMode.FrameAccurate && segments.Count <= MaxSinglePassFilterSegments)
        {
            return await ExecuteFrameAccurateSinglePassMergeAsync(
                inputFilePath, outputFilePath, segments, effectiveOptions, progress, cancellationToken);
        }

        string tempDir = Path.Combine(Path.GetTempPath(), $"VideoTools_Cut_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);

        try
        {
            string ext = NormalizeExtension(outputFilePath, inputFilePath);
            int totalSteps = segments.Count + 1;
            var tempParts = new List<string>(segments.Count);
            string modeLabel = GetModeActionLabel(effectiveOptions.Mode);

            for (int i = 0; i < segments.Count; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();

                string tempPart = Path.Combine(tempDir, $"part_{i + 1:000}{ext}");
                double basePct = 100.0 * i / totalSteps;
                progress?.Report(new LosslessCutProgress(
                    i + 1,
                    totalSteps,
                    $"Segment {i + 1}/{segments.Count} hazırlanıyor ({modeLabel})...",
                    basePct,
                    $"{basePct:0}% • {modeLabel} • {i + 1}/{totalSteps}"));

                (bool ok, string stderr, _) = await ExecuteSingleSegmentCutAsync(
                    inputFilePath, tempPart, segments[i], effectiveOptions, progress, i + 1, totalSteps, cancellationToken);

                if (!ok)
                {
                    if (effectiveOptions.Mode == CutAccuracyMode.SmartCut && segments.Count <= MaxSinglePassFilterSegments)
                    {
                        FFmpegRunner.CurrentScope?.Log("WARN", "Akıllı Hızlı çoklu kesim başarısız oldu; Tam Kare birleştirme moduna geçiliyor...");
                        VideoCutOptions fallback = effectiveOptions.Clone();
                        fallback.Mode = CutAccuracyMode.FrameAccurate;
                        return await ExecuteFrameAccurateSinglePassMergeAsync(
                            inputFilePath, outputFilePath, segments, fallback, progress, cancellationToken);
                    }

                    return new LosslessCutResult(false, [], $"Segment {i + 1} hazırlanırken hata oluştu.", stderr);
                }

                tempParts.Add(tempPart);
            }

            string concatListPath = Path.Combine(tempDir, "concat_list.txt");
            await WriteConcatListAsync(concatListPath, tempParts, cancellationToken);

            progress?.Report(new LosslessCutProgress(
                totalSteps,
                totalSteps,
                "Segmentler birleştiriliyor...",
                95,
                $"95% • Birleştirme • {totalSteps}/{totalSteps}"));

            string subMap = ext.Equals(".mkv", StringComparison.OrdinalIgnoreCase) ? "-map 0:s? " : string.Empty;
            string faststart = NeedsFastStart(ext) ? " -movflags +faststart" : string.Empty;
            string mergeArgs = $"-f concat -safe 0 -i \"{concatListPath}\" -map 0:v:0 -map 0:a? {subMap}-c copy{faststart} \"{outputFilePath}\"";
            double totalDur = segments.Sum(s => s.DurationSeconds);

            FFmpegRunResult mergeRun = await FFmpegRunner.RunAsync(mergeArgs, totalDur, null, cancellationToken);
            if (mergeRun.Success && effectiveOptions.Mode == CutAccuracyMode.SmartCut)
            {
                bool validMerged = await VerifyOutputDurationAsync(outputFilePath, totalDur, cancellationToken);
                if (!validMerged && segments.Count <= MaxSinglePassFilterSegments)
                {
                    FFmpegRunner.CurrentScope?.Log("WARN", "Akıllı Hızlı birleştirme süresi uyumsuz; Tam Kare moduna geçiliyor...");
                    VideoCutOptions fallback = effectiveOptions.Clone();
                    fallback.Mode = CutAccuracyMode.FrameAccurate;
                    return await ExecuteFrameAccurateSinglePassMergeAsync(
                        inputFilePath, outputFilePath, segments, fallback, progress, cancellationToken);
                }
            }

            return mergeRun.Success
                ? new LosslessCutResult(true, [outputFilePath], $"{segments.Count} segment tek dosyada birleştirildi ({modeLabel}): {Path.GetFileName(outputFilePath)}")
                : new LosslessCutResult(false, [], "Segment birleştirme sırasında FFmpeg hatası oluştu.", mergeRun.ErrorOutput);
        }
        finally
        {
            TryDeleteDirectory(tempDir);
        }
    }

    private static async Task<LosslessCutResult> ExecuteFrameAccurateSinglePassMergeAsync(
        string inputFilePath,
        string outputFilePath,
        IReadOnlyList<CutSegment> segments,
        VideoCutOptions options,
        IProgress<LosslessCutProgress>? progress,
        CancellationToken cancellationToken)
    {
        double totalDur = segments.Sum(s => s.DurationSeconds);
        string hwLabel = options.Hardware is { IsHardwareAccelerated: true } hw ? hw.ShortBadge : "CPU";
        progress?.Report(new LosslessCutProgress(1, 1, $"Tam Kare birleştirme ({hwLabel})...", 0, $"0% • Tam Kare ({hwLabel})"));

        var ffmpegProgress = BuildStepProgressAdapter(progress, 1, 1, $"Tam Kare ({hwLabel})");

        string args = BuildFrameAccurateMultiSegmentFilterArgs(
            inputFilePath,
            outputFilePath,
            segments,
            options.Hardware,
            options.AudioOptions,
            options.MediaInfo,
            options.QualityValue,
            forceCpu: false);

        FFmpegRunResult run = await FFmpegRunner.RunAsync(args, totalDur, ffmpegProgress, cancellationToken);
        if (!run.Success && options.Hardware is { IsHardwareAccelerated: true })
        {
            FFmpegRunner.CurrentScope?.Log("WARN", $"{options.Hardware.DisplayName} tam kare birleştirme başarısız oldu; CPU (libx264) yedek moduna geçiliyor...");
            var cpuProgress = BuildStepProgressAdapter(progress, 1, 1, "Tam Kare (CPU)");
            string cpuArgs = BuildFrameAccurateMultiSegmentFilterArgs(
                inputFilePath,
                outputFilePath,
                segments,
                hardware: null,
                options.AudioOptions,
                options.MediaInfo,
                options.QualityValue,
                forceCpu: true);

            run = await FFmpegRunner.RunAsync(cpuArgs, totalDur, cpuProgress, cancellationToken);
        }

        return run.Success
            ? new LosslessCutResult(true, [outputFilePath], $"{segments.Count} segment tam kare olarak birleştirildi: {Path.GetFileName(outputFilePath)}")
            : new LosslessCutResult(false, [], "Tam kare segment birleştirme sırasında FFmpeg hatası oluştu.", run.ErrorOutput);
    }

    private static async Task<(bool Success, string Stderr, string UsedNote)> ExecuteSingleSegmentCutAsync(
        string inputFilePath,
        string outputFilePath,
        CutSegment segment,
        VideoCutOptions options,
        IProgress<LosslessCutProgress>? progress,
        int stepIndex,
        int totalSteps,
        CancellationToken cancellationToken)
    {
        options = await PrepareOptionsWithMediaAsync(inputFilePath, options, options.AudioOptions, cancellationToken);

        return options.Mode switch
        {
            CutAccuracyMode.KeyframeCopy => await RunKeyframeCopyCutAsync(
                inputFilePath, outputFilePath, segment, options, progress, stepIndex, totalSteps, cancellationToken),

            CutAccuracyMode.SmartCut => await RunSmartCutAsync(
                inputFilePath, outputFilePath, segment, options, progress, stepIndex, totalSteps, cancellationToken),

            _ => await RunFrameAccurateCutAsync(
                inputFilePath, outputFilePath, segment, options, progress, stepIndex, totalSteps, cancellationToken)
        };
    }

    private static async Task<(bool Success, string Stderr, string UsedNote)> RunKeyframeCopyCutAsync(
        string inputFilePath,
        string outputFilePath,
        CutSegment segment,
        VideoCutOptions options,
        IProgress<LosslessCutProgress>? progress,
        int stepIndex,
        int totalSteps,
        CancellationToken cancellationToken)
    {
        IReadOnlyList<double> keyframes = await EnsureKeyframesAsync(inputFilePath, options.MediaInfo, cancellationToken);
        string args = BuildKeyframeCopyArgs(inputFilePath, outputFilePath, segment, keyframes, options.AudioOptions, options.MediaInfo);
        var ffmpegProgress = BuildStepProgressAdapter(progress, stepIndex, totalSteps, "Kayıpsız Kopya");

        FFmpegRunResult run = await FFmpegRunner.RunAsync(args, segment.DurationSeconds, ffmpegProgress, cancellationToken);
        return (run.Success, run.ErrorOutput, "Kayıpsız kesim");
    }

    private static async Task<(bool Success, string Stderr, string UsedNote)> RunFrameAccurateCutAsync(
        string inputFilePath,
        string outputFilePath,
        CutSegment segment,
        VideoCutOptions options,
        IProgress<LosslessCutProgress>? progress,
        int stepIndex,
        int totalSteps,
        CancellationToken cancellationToken)
    {
        string hwLabel = options.Hardware is { IsHardwareAccelerated: true } hw ? hw.ShortBadge : "CPU";
        var ffmpegProgress = BuildStepProgressAdapter(progress, stepIndex, totalSteps, $"Tam Kare ({hwLabel})");

        string args = BuildFrameAccurateSingleSegmentArgs(
            inputFilePath,
            outputFilePath,
            segment,
            options.Hardware,
            options.AudioOptions,
            options.MediaInfo,
            options.QualityValue,
            forceCpu: false);

        FFmpegRunResult run = await FFmpegRunner.RunAsync(args, segment.DurationSeconds, ffmpegProgress, cancellationToken);
        if (!run.Success && options.Hardware is { IsHardwareAccelerated: true })
        {
            FFmpegRunner.CurrentScope?.Log("WARN", $"{options.Hardware.DisplayName} tam kare kesim başarısız oldu; CPU yedek moduna geçiliyor...");
            var cpuProgress = BuildStepProgressAdapter(progress, stepIndex, totalSteps, "Tam Kare (CPU)");
            string cpuArgs = BuildFrameAccurateSingleSegmentArgs(
                inputFilePath,
                outputFilePath,
                segment,
                hardware: null,
                options.AudioOptions,
                options.MediaInfo,
                options.QualityValue,
                forceCpu: true);

            run = await FFmpegRunner.RunAsync(cpuArgs, segment.DurationSeconds, cpuProgress, cancellationToken);
        }

        return (run.Success, run.ErrorOutput, "Tam kare kesim");
    }

    private static async Task<(bool Success, string Stderr, string UsedNote)> RunSmartCutAsync(
        string inputFilePath,
        string outputFilePath,
        CutSegment segment,
        VideoCutOptions options,
        IProgress<LosslessCutProgress>? progress,
        int stepIndex,
        int totalSteps,
        CancellationToken cancellationToken)
    {
        MediaInfo? info = options.MediaInfo;
        string ext = NormalizeExtension(outputFilePath, inputFilePath);

        if (!IsSmartCutEligible(info, ext))
        {
            FFmpegRunner.CurrentScope?.Log("INFO", "Kaynak kodek/konteyner Akıllı Hızlı kesim için uygun değil; Tam Kare moduna geçiliyor.");
            return await RunFrameAccurateCutAsync(inputFilePath, outputFilePath, segment, options, progress, stepIndex, totalSteps, cancellationToken);
        }

        IReadOnlyList<double> keyframes = await EnsureKeyframesAsync(inputFilePath, info, cancellationToken);
        if (keyframes.Count == 0)
        {
            FFmpegRunner.CurrentScope?.Log("INFO", "Keyframe bilgisi bulunamadı; Tam Kare moduna geçiliyor.");
            return await RunFrameAccurateCutAsync(inputFilePath, outputFilePath, segment, options, progress, stepIndex, totalSteps, cancellationToken);
        }

        double startOffset = EvaluateKeyframeStartOffset(keyframes, segment.StartSeconds);
        if (startOffset <= KeyframeMatchTolerance)
        {
            // Already aligned with a keyframe — zero video re-encoding required!
            return await RunKeyframeCopyCutAsync(inputFilePath, outputFilePath, segment, options, progress, stepIndex, totalSteps, cancellationToken);
        }

        double? nextKf = FindFirstKeyframeAfter(keyframes, segment.StartSeconds, KeyframeMatchTolerance);
        if (!nextKf.HasValue || nextKf.Value >= segment.EndSeconds - 0.15)
        {
            // Segment fits inside a single GOP — encode directly with exact frame accuracy
            return await RunFrameAccurateCutAsync(inputFilePath, outputFilePath, segment, options, progress, stepIndex, totalSteps, cancellationToken);
        }

        string tempDir = Path.Combine(Path.GetTempPath(), $"VideoTools_SmartCut_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);

        try
        {
            string tempExt = ext.Equals(".ts", StringComparison.OrdinalIgnoreCase) ? ".ts"
                : ext.Equals(".mkv", StringComparison.OrdinalIgnoreCase) ? ".mkv"
                : ".mp4";

            string headPath = Path.Combine(tempDir, $"head_v{tempExt}");
            string bodyPath = Path.Combine(tempDir, $"body_v{tempExt}");
            string concatListPath = Path.Combine(tempDir, "concat_v.txt");

            double headDur = Math.Max(0.04, nextKf.Value - segment.StartSeconds);
            (double bodyCoarse, double bodyFine, double bodyEffectiveTarget) = ComputeHybridKeyframeSeek(keyframes, nextKf.Value, info);
            double bodyDur = Math.Max(0.05, segment.EndSeconds - bodyEffectiveTarget);

            var stepProgress = BuildStepProgressAdapter(progress, stepIndex, totalSteps, "Akıllı Hızlı");

            // 1. Re-encode only the short lead-in segment [S, K_next) video-only
            string headArgs = BuildSmartCutLeadInArgs(inputFilePath, headPath, segment.StartSeconds, headDur, info!, qualityValue: 17);
            FFmpegRunResult headRun = await FFmpegRunner.RunAsync(headArgs, headDur, stepProgress, cancellationToken);
            if (!headRun.Success || !File.Exists(headPath) || new FileInfo(headPath).Length == 0)
            {
                FFmpegRunner.CurrentScope?.Log("WARN", "Akıllı Hızlı başlangıç kodlaması başarısız; Tam Kare moduna geçiliyor...");
                return await RunFrameAccurateCutAsync(inputFilePath, outputFilePath, segment, options, progress, stepIndex, totalSteps, cancellationToken);
            }

            // 2. Stream-copy the remaining video body [K_next, E] video-only using hybrid coarse+fine seek
            string timescaleArg = NeedsFastStart(tempExt) && info!.VideoTimeScale > 0
                ? $" -video_track_timescale {info.VideoTimeScale}"
                : string.Empty;
            string preInput = bodyCoarse > 0 ? $"-ss {FormatFfmpegTime(bodyCoarse)} " : string.Empty;
            string postInput = bodyFine > 0 ? $"-ss {FormatFfmpegTime(bodyFine)} " : string.Empty;
            string bodyArgs =
                $"{preInput}-i \"{inputFilePath}\" {postInput}-t {FormatFfmpegTime(bodyDur)} -map 0:v:0 -an -sn -c:v copy{timescaleArg} -avoid_negative_ts make_zero \"{bodyPath}\"";
            FFmpegRunResult bodyRun = await FFmpegRunner.RunAsync(bodyArgs, bodyDur, null, cancellationToken);
            if (!bodyRun.Success || !File.Exists(bodyPath) || new FileInfo(bodyPath).Length == 0)
            {
                FFmpegRunner.CurrentScope?.Log("WARN", "Akıllı Hızlı gövde kopyalama başarısız; Tam Kare moduna geçiliyor...");
                return await RunFrameAccurateCutAsync(inputFilePath, outputFilePath, segment, options, progress, stepIndex, totalSteps, cancellationToken);
            }

            // 3. Concat video-only head + body and mux with single continuous trimmed audio (and MKV subs)
            await WriteConcatListAsync(concatListPath, [headPath, bodyPath], cancellationToken);

            bool isMkv = ext.Equals(".mkv", StringComparison.OrdinalIgnoreCase);
            bool hasAudioInput = ShouldMapAudio(options.AudioOptions, info);
            bool hasSubInput = isMkv && info!.SubtitleStreams.Count > 0;
            bool needOriginalInput = hasAudioInput || hasSubInput;

            var muxSb = new StringBuilder();
            muxSb.Append($"-f concat -safe 0 -i \"{concatListPath}\" ");
            if (needOriginalInput)
                muxSb.Append($"-ss {FormatFfmpegTime(segment.StartSeconds)} -t {FormatFfmpegTime(segment.DurationSeconds)} -i \"{inputFilePath}\" ");

            muxSb.Append("-map 0:v:0 -c:v copy ");

            if (hasAudioInput)
                muxSb.Append(BuildAccurateAudioArgs(options.AudioOptions, info, isWebM: false, inputIndex: 1));
            else
                muxSb.Append(" -an");

            if (hasSubInput)
                muxSb.Append(" -map 1:s? -c:s copy");

            string faststart = NeedsFastStart(ext) ? " -movflags +faststart" : string.Empty;
            muxSb.Append($" -shortest -avoid_negative_ts make_zero{faststart} \"{outputFilePath}\"");

            FFmpegRunResult muxRun = await FFmpegRunner.RunAsync(muxSb.ToString(), segment.DurationSeconds, null, cancellationToken);
            if (!muxRun.Success || !File.Exists(outputFilePath))
            {
                FFmpegRunner.CurrentScope?.Log("WARN", "Akıllı Hızlı birleştirme başarısız; Tam Kare moduna geçiliyor...");
                return await RunFrameAccurateCutAsync(inputFilePath, outputFilePath, segment, options, progress, stepIndex, totalSteps, cancellationToken);
            }

            // 4. Safety verification: duration accuracy + splice-point decode integrity
            bool durationOk = await VerifyOutputDurationAsync(outputFilePath, segment.DurationSeconds, cancellationToken);
            bool spliceDecodeOk = durationOk && await VerifySpliceDecodeAsync(outputFilePath, headDur, cancellationToken);

            if (!durationOk || !spliceDecodeOk)
            {
                FFmpegRunner.CurrentScope?.Log("WARN",
                    !durationOk
                        ? "Akıllı Hızlı çıktı süresi beklenen aralıkta değil; otomatik Tam Kare moduna geçiliyor..."
                        : "Akıllı Hızlı geçiş noktası doğrulaması başarısız; otomatik Tam Kare moduna geçiliyor...");
                TryDeleteFile(outputFilePath);
                return await RunFrameAccurateCutAsync(inputFilePath, outputFilePath, segment, options, progress, stepIndex, totalSteps, cancellationToken);
            }

            return (true, string.Empty, "Akıllı Hızlı kesim");
        }
        finally
        {
            TryDeleteDirectory(tempDir);
        }
    }

    private static bool IsSmartCutEligible(MediaInfo? info, string outputExt)
    {
        if (info is null)
            return false;

        string codec = info.VideoCodec.ToLowerInvariant();
        if (codec is not ("h264" or "hevc"))
            return false;

        string? pixFmt = info.PixelFormat?.ToLowerInvariant();
        if (!string.IsNullOrEmpty(pixFmt) && pixFmt is not ("yuv420p" or "yuvj420p"))
            return false;

        return outputExt.ToLowerInvariant() is ".mp4" or ".mov" or ".m4v" or ".mkv" or ".ts";
    }

    private static async Task<bool> VerifyOutputDurationAsync(string outputPath, double expectedSeconds, CancellationToken ct)
    {
        MediaInfo? outInfo = await FFprobeService.ProbeMediaAsync(outputPath, ct);
        if (outInfo is null || outInfo.DurationSeconds <= 0.01)
            return false;

        double tolerance = Math.Max(0.4, expectedSeconds * 0.05);
        return Math.Abs(outInfo.DurationSeconds - expectedSeconds) <= tolerance;
    }

    private static async Task<bool> VerifySpliceDecodeAsync(string outputPath, double headDurationSeconds, CancellationToken ct)
    {
        string? ffmpegPath = HardwareDetector.ResolveToolPath("ffmpeg.exe");
        if (string.IsNullOrEmpty(ffmpegPath))
            return false;

        double checkStart = Math.Max(0, headDurationSeconds - 0.15);
        string args = $"-v error -ss {FormatFfmpegTime(checkStart)} -i \"{outputPath}\" -t 0.7 -f null -";

        var startInfo = new ProcessStartInfo
        {
            FileName = ffmpegPath,
            Arguments = args,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };

        Process? process = null;
        try
        {
            process = Process.Start(startInfo);
            if (process is null)
                return false;

            Task<string> stdoutTask = process.StandardOutput.ReadToEndAsync(ct);
            Task<string> stderrTask = process.StandardError.ReadToEndAsync(ct);
            await process.WaitForExitAsync(ct);
            await stdoutTask;
            string stderr = await stderrTask;

            return process.ExitCode == 0 && string.IsNullOrWhiteSpace(stderr);
        }
        catch
        {
            TryKill(process);
            return false;
        }
        finally
        {
            process?.Dispose();
        }
    }

    private static VideoCutOptions ResolveOptions(VideoCutOptions? cutOptions, AudioStreamOptions? fallbackAudio)
    {
        if (cutOptions is not null)
        {
            VideoCutOptions cloned = cutOptions.Clone();
            if (cloned.AudioOptions is null && fallbackAudio is not null)
                cloned.AudioOptions = fallbackAudio.Clone();
            return cloned;
        }

        return new VideoCutOptions
        {
            Mode = CutAccuracyMode.FrameAccurate,
            AudioOptions = fallbackAudio?.Clone()
        };
    }

    private static async Task<VideoCutOptions> PrepareOptionsWithMediaAsync(
        string inputFilePath,
        VideoCutOptions? cutOptions,
        AudioStreamOptions? fallbackAudio,
        CancellationToken cancellationToken)
    {
        VideoCutOptions options = ResolveOptions(cutOptions, fallbackAudio);
        if (options.MediaInfo is null && File.Exists(inputFilePath))
        {
            options.MediaInfo = await FFprobeService.ProbeMediaAsync(inputFilePath, cancellationToken);
        }

        return options;
    }

    private static async Task<IReadOnlyList<double>> EnsureKeyframesAsync(
        string inputFilePath,
        MediaInfo? info,
        CancellationToken cancellationToken)
    {
        if (info is { Keyframes.Count: > 0 })
            return info.Keyframes;

        return await FFprobeService.ProbeKeyframesAsync(
            inputFilePath,
            cancellationToken,
            info?.FormatStartTime ?? 0);
    }

    private static string BuildAccurateVideoEncoderArgs(
        bool isWebM,
        bool preferHevc,
        HardwareAcceleratorInfo? hardware,
        int qualityValue,
        MediaInfo? mediaInfo)
    {
        int q = Math.Clamp(qualityValue, 12, 32);

        if (isWebM)
            return $"-c:v libvpx-vp9 -crf {Math.Clamp(q + 10, 20, 42)} -b:v 0 -row-mt 1 -pix_fmt yuv420p";

        if (hardware is { IsHardwareAccelerated: true })
        {
            bool useHevc = preferHevc && hardware.SupportsHevc;
            switch (hardware.Vendor)
            {
                case HardwareVendor.Nvidia:
                    string nvEnc = useHevc ? hardware.HevcEncoder : hardware.H264Encoder;
                    string nvTag = useHevc ? " -tag:v hvc1" : string.Empty;
                    return $"-c:v {nvEnc} -preset p4 -rc vbr -cq {q} -b:v 0 -pix_fmt yuv420p{nvTag}";

                case HardwareVendor.Amd:
                    string amfEnc = useHevc ? hardware.HevcEncoder : hardware.H264Encoder;
                    string amfTag = useHevc ? " -tag:v hvc1" : string.Empty;
                    return $"-c:v {amfEnc} -quality balanced -rc cqp -qp_i {q} -qp_p {q} -pix_fmt yuv420p{amfTag}";

                case HardwareVendor.Intel:
                    string qsvEnc = useHevc ? hardware.HevcEncoder : hardware.H264Encoder;
                    string qsvTag = useHevc ? " -tag:v hvc1" : string.Empty;
                    return $"-c:v {qsvEnc} -preset medium -global_quality {q} -pix_fmt nv12{qsvTag}";
            }
        }

        if (preferHevc)
        {
            string logArg = mediaInfo?.VideoCodec.Equals("hevc", StringComparison.OrdinalIgnoreCase) == true
                ? " -x265-params log-level=error"
                : string.Empty;
            return $"-c:v libx265 -preset fast -crf {Math.Clamp(q + 2, 14, 34)} -pix_fmt yuv420p -tag:v hvc1{logArg}";
        }

        return $"-c:v libx264 -preset veryfast -crf {q} -pix_fmt yuv420p";
    }

    private static string BuildAccurateAudioArgs(
        AudioStreamOptions? audioOptions,
        MediaInfo? mediaInfo,
        bool isWebM,
        int inputIndex)
    {
        List<int> indices = ResolveSelectedAudioStreamIndices(audioOptions, mediaInfo);
        bool hasExplicitSelection = audioOptions is { HasExplicitTrackSelection: true };

        if (audioOptions is { RemoveAllAudio: true } || (mediaInfo is not null && indices.Count == 0))
            return " -an";

        if (hasExplicitSelection && indices.Count == 0)
            return " -an";

        var mapSb = new StringBuilder();
        if (hasExplicitSelection)
        {
            foreach (int idx in indices)
                mapSb.Append($" -map {inputIndex}:a:{idx}?");
        }
        else if (mediaInfo is not null && indices.Count > 0)
        {
            foreach (int idx in indices)
                mapSb.Append($" -map {inputIndex}:a:{idx}?");
        }
        else
        {
            mapSb.Append($" -map {inputIndex}:a?");
        }

        string codec = isWebM ? "libopus -b:a 192k" : "aac -b:a 192k";
        return $"{mapSb} -c:a {codec} -af \"aresample=async=1:first_pts=0\"";
    }

    private static bool ShouldMapAudio(AudioStreamOptions? audioOptions, MediaInfo? mediaInfo)
    {
        if (audioOptions is { RemoveAllAudio: true })
            return false;

        if (mediaInfo is not null && mediaInfo.AudioStreams.Count == 0)
            return false;

        if (audioOptions is { HasExplicitTrackSelection: true })
            return audioOptions.SelectedAudioStreamIndices.Any(i => i >= 0);

        return true;
    }

    private static List<int> ResolveSelectedAudioStreamIndices(AudioStreamOptions? audioOptions, MediaInfo? mediaInfo)
    {
        if (audioOptions is { RemoveAllAudio: true })
            return [];

        if (mediaInfo is not null && mediaInfo.AudioStreams.Count == 0)
            return [];

        if (audioOptions is { HasExplicitTrackSelection: true })
        {
            return audioOptions.SelectedAudioStreamIndices
                .Where(i => i >= 0 && (mediaInfo is null || i < mediaInfo.AudioStreams.Count))
                .Distinct()
                .OrderBy(i => i)
                .ToList();
        }

        if (mediaInfo is not null)
            return Enumerable.Range(0, mediaInfo.AudioStreams.Count).ToList();

        return [];
    }

    private static string BuildStreamCopyMappingArgs(
        AudioStreamOptions? audioOptions,
        MediaInfo? mediaInfo,
        string outputExt,
        out bool muteAudio)
    {
        var mapSb = new StringBuilder("-map 0:v? ");
        muteAudio = false;

        if (audioOptions is { RemoveAllAudio: true } || (mediaInfo is not null && mediaInfo.AudioStreams.Count == 0))
        {
            muteAudio = true;
        }
        else if (audioOptions is { HasExplicitTrackSelection: true })
        {
            List<int> tracks = audioOptions.SelectedAudioStreamIndices
                .Where(i => i >= 0)
                .Distinct()
                .OrderBy(i => i)
                .ToList();

            if (tracks.Count == 0)
            {
                muteAudio = true;
            }
            else
            {
                foreach (int idx in tracks)
                    mapSb.Append($"-map 0:a:{idx}? ");
            }
        }
        else
        {
            mapSb.Append("-map 0:a? ");
        }

        if (outputExt.Equals(".mkv", StringComparison.OrdinalIgnoreCase))
            mapSb.Append("-map 0:s?");

        if (muteAudio)
            mapSb.Append(" -an");

        return mapSb.ToString().TrimEnd();
    }

    private static string? MapEncoderProfile(string? rawProfile, bool isHevc)
    {
        if (string.IsNullOrWhiteSpace(rawProfile))
            return null;

        string norm = rawProfile.Trim().ToLowerInvariant();
        if (isHevc)
        {
            return norm switch
            {
                "main" => "main",
                "main 10" => "main10",
                _ => null
            };
        }

        return norm switch
        {
            "baseline" or "constrained baseline" => "baseline",
            "main" => "main",
            "high" => "high",
            _ => null
        };
    }

    private static string? MapEncoderLevel(int rawLevel, bool isHevc)
    {
        if (rawLevel <= 0)
            return null;

        double level = isHevc ? rawLevel / 30.0 : rawLevel / 10.0;
        if (level < 1.0 || level > 6.2)
            return null;

        return level.ToString("0.#", CultureInfo.InvariantCulture);
    }

    private static void AppendColorMetadataArgs(StringBuilder sb, MediaStreamInfo? vStream)
    {
        if (vStream is null)
            return;

        if (!string.IsNullOrWhiteSpace(vStream.ColorRange) && !vStream.ColorRange.Equals("unknown", StringComparison.OrdinalIgnoreCase))
            sb.Append($"-color_range {vStream.ColorRange} ");
        if (!string.IsNullOrWhiteSpace(vStream.ColorSpace) && !vStream.ColorSpace.Equals("unknown", StringComparison.OrdinalIgnoreCase))
            sb.Append($"-colorspace {vStream.ColorSpace} ");
        if (!string.IsNullOrWhiteSpace(vStream.ColorTransfer) && !vStream.ColorTransfer.Equals("unknown", StringComparison.OrdinalIgnoreCase))
            sb.Append($"-color_trc {vStream.ColorTransfer} ");
        if (!string.IsNullOrWhiteSpace(vStream.ColorPrimaries) && !vStream.ColorPrimaries.Equals("unknown", StringComparison.OrdinalIgnoreCase))
            sb.Append($"-color_primaries {vStream.ColorPrimaries} ");
    }

    private static IProgress<FFmpegProgressInfo>? BuildStepProgressAdapter(
        IProgress<LosslessCutProgress>? progress,
        int stepIndex,
        int totalSteps,
        string modeLabel)
    {
        if (progress is null || totalSteps <= 0)
            return null;

        double stepStart = 100.0 * (stepIndex - 1) / totalSteps;
        double stepSpan = 100.0 / totalSteps;

        return new Progress<FFmpegProgressInfo>(p =>
        {
            double overall = Math.Clamp(stepStart + (p.Percentage / 100.0) * stepSpan, 0, 100);
            string telemetry = totalSteps > 1
                ? $"{overall:0.#}%  •  {modeLabel}  •  Adım {stepIndex}/{totalSteps}  •  {p.Speed:0.0}x"
                : $"{overall:0.#}%  •  {modeLabel}  •  {p.Speed:0.0}x  •  {p.Fps:0} fps";

            string status = totalSteps > 1
                ? $"{modeLabel} • Segment {stepIndex}/{totalSteps} ({p.Percentage:0}%)"
                : $"{modeLabel} işleniyor ({p.Percentage:0}%)...";

            progress.Report(new LosslessCutProgress(stepIndex, totalSteps, status, overall, telemetry));
        });
    }

    private static string GetModeActionLabel(CutAccuracyMode mode) => mode switch
    {
        CutAccuracyMode.SmartCut => "Akıllı Hızlı kesim",
        CutAccuracyMode.KeyframeCopy => "Kayıpsız kopya kesim",
        _ => "Tam Kare kesim"
    };

    private static string NormalizeExtension(string outputFilePath, string inputFilePath)
    {
        string ext = Path.GetExtension(outputFilePath);
        if (string.IsNullOrWhiteSpace(ext))
            ext = Path.GetExtension(inputFilePath);
        return string.IsNullOrWhiteSpace(ext) ? ".mp4" : ext.ToLowerInvariant();
    }

    private static bool NeedsFastStart(string ext)
        => ext.Equals(".mp4", StringComparison.OrdinalIgnoreCase) ||
           ext.Equals(".mov", StringComparison.OrdinalIgnoreCase) ||
           ext.Equals(".m4v", StringComparison.OrdinalIgnoreCase);

    private static void EnsureParentDirectory(string filePath)
    {
        string? dir = Path.GetDirectoryName(filePath);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);
    }

    private static async Task WriteConcatListAsync(string listPath, IReadOnlyList<string> partPaths, CancellationToken ct)
    {
        var sb = new StringBuilder();
        foreach (string part in partPaths)
        {
            string escaped = part.Replace("\\", "/").Replace("'", "'\\''");
            sb.Append("file '").Append(escaped).AppendLine("'");
        }

        await File.WriteAllTextAsync(listPath, sb.ToString(), new UTF8Encoding(false), ct);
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

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
                Directory.Delete(path, recursive: true);
        }
        catch
        {
            // Ignore temp cleanup errors
        }
    }

    private static void TryKill(Process? process)
    {
        if (process is null) return;
        try
        {
            if (!process.HasExited)
                process.Kill(entireProcessTree: true);
        }
        catch
        {
            // Ignore kill failures
        }
    }
}
