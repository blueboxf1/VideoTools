using System.Globalization;
using System.IO;
using System.Text;
using VideoTools.Models;

namespace VideoTools.Core;

public enum MergeMode
{
    Auto,
    ForceLossless,
    ForceReencode
}

public enum MergeScaleMode
{
    FitWithPad,
    CropFill
}

public sealed record MergeClipSource(string FilePath, MediaInfo? MediaInfo);

public sealed record MergeCompatibilityReport(
    bool HasEnoughClips,
    bool AllClipsProbed,
    bool CanLosslessConcat,
    IReadOnlyList<string> MismatchReasons,
    int RecommendedWidth,
    int RecommendedHeight,
    double RecommendedFps,
    double TotalDurationSeconds,
    long TotalSizeBytes,
    bool AnyClipHasAudio,
    string DefaultLosslessExtension);

public sealed class MergeOptions
{
    public MergeMode Mode { get; set; } = MergeMode.Auto;
    public MergeScaleMode ScaleMode { get; set; } = MergeScaleMode.FitWithPad;

    /// <summary>
    /// 0 means auto (derived from first clip or largest clip).
    /// </summary>
    public int TargetWidth { get; set; }
    public int TargetHeight { get; set; }

    /// <summary>
    /// 0 means auto (derived from first clip).
    /// </summary>
    public double TargetFps { get; set; }

    public EncodePreset ReencodePreset { get; set; } = EncodePreset.BuiltInPresets[0].Clone();

    public MergeOptions Clone() => new()
    {
        Mode = Mode,
        ScaleMode = ScaleMode,
        TargetWidth = TargetWidth,
        TargetHeight = TargetHeight,
        TargetFps = TargetFps,
        ReencodePreset = ReencodePreset.Clone()
    };
}

public sealed record MergeResult(
    bool Success,
    bool UsedLosslessConcat,
    string OutputFilePath,
    string Message,
    string? ErrorDetails = null,
    TimeSpan Elapsed = default);

public static class MergeService
{
    public static MergeCompatibilityReport AnalyzeCompatibility(IReadOnlyList<MergeClipSource> clips)
    {
        if (clips.Count == 0)
        {
            return new MergeCompatibilityReport(
                HasEnoughClips: false,
                AllClipsProbed: true,
                CanLosslessConcat: false,
                MismatchReasons: ["Birleştirmek için en az 2 video klibi ekleyin."],
                RecommendedWidth: 1920,
                RecommendedHeight: 1080,
                RecommendedFps: 30,
                TotalDurationSeconds: 0,
                TotalSizeBytes: 0,
                AnyClipHasAudio: false,
                DefaultLosslessExtension: ".mp4");
        }

        double totalDuration = 0;
        long totalSize = 0;
        bool allProbed = true;
        bool anyAudio = false;

        foreach (MergeClipSource clip in clips)
        {
            if (clip.MediaInfo is null)
            {
                allProbed = false;
                if (File.Exists(clip.FilePath))
                    totalSize += new FileInfo(clip.FilePath).Length;
                continue;
            }

            totalDuration += Math.Max(0, clip.MediaInfo.DurationSeconds);
            totalSize += Math.Max(0, clip.MediaInfo.FileSizeBytes);
            if (clip.MediaInfo.AudioStreams.Count > 0)
                anyAudio = true;
        }

        string defaultExt = Path.GetExtension(clips[0].FilePath);
        if (string.IsNullOrWhiteSpace(defaultExt))
            defaultExt = ".mp4";

        MediaInfo? first = clips[0].MediaInfo;
        int recW = MakeEven(first is { DisplayWidth: > 0 } ? first.DisplayWidth : 1920);
        int recH = MakeEven(first is { DisplayHeight: > 0 } ? first.DisplayHeight : 1080);
        double recFps = first is { Fps: > 1 and <= 240 } ? first.Fps : 30.0;

        if (clips.Count < 2)
        {
            return new MergeCompatibilityReport(
                HasEnoughClips: false,
                AllClipsProbed: allProbed,
                CanLosslessConcat: false,
                MismatchReasons: ["Birleştirmek için en az 1 klip daha ekleyin."],
                RecommendedWidth: recW,
                RecommendedHeight: recH,
                RecommendedFps: recFps,
                TotalDurationSeconds: totalDuration,
                TotalSizeBytes: totalSize,
                AnyClipHasAudio: anyAudio,
                DefaultLosslessExtension: defaultExt);
        }

        if (!allProbed || first is null || first.Width <= 0 || first.Height <= 0)
        {
            return new MergeCompatibilityReport(
                HasEnoughClips: true,
                AllClipsProbed: false,
                CanLosslessConcat: false,
                MismatchReasons: ["Klip medya bilgileri analiz ediliyor..."],
                RecommendedWidth: recW,
                RecommendedHeight: recH,
                RecommendedFps: recFps,
                TotalDurationSeconds: totalDuration,
                TotalSizeBytes: totalSize,
                AnyClipHasAudio: anyAudio,
                DefaultLosslessExtension: defaultExt);
        }

        var reasons = new List<string>();
        bool codecDiff = false;
        bool resDiff = false;
        bool pixFmtDiff = false;
        bool fpsDiff = false;
        bool containerDiff = false;
        bool audioDiff = false;

        MediaStreamInfo? firstAudio = first.AudioStreams.FirstOrDefault();
        string firstContainerFamily = GetContainerFamily(clips[0].FilePath);

        for (int i = 1; i < clips.Count; i++)
        {
            MediaInfo? info = clips[i].MediaInfo;
            if (info is null || info.Width <= 0 || info.Height <= 0)
            {
                reasons.Add($"Klip #{i + 1} geçerli video akışı içermiyor.");
                continue;
            }

            if (!string.Equals(first.VideoCodec, info.VideoCodec, StringComparison.OrdinalIgnoreCase) ||
                (!string.IsNullOrEmpty(first.VideoProfile) && !string.IsNullOrEmpty(info.VideoProfile) &&
                 !string.Equals(first.VideoProfile, info.VideoProfile, StringComparison.OrdinalIgnoreCase)))
            {
                codecDiff = true;
            }

            if (first.DisplayWidth != info.DisplayWidth ||
                first.DisplayHeight != info.DisplayHeight ||
                first.RotationDegrees != info.RotationDegrees ||
                !AreSarCompatible(first.SampleAspectRatio, info.SampleAspectRatio))
            {
                resDiff = true;
            }

            if (!string.IsNullOrEmpty(first.PixelFormat) && !string.IsNullOrEmpty(info.PixelFormat) &&
                !string.Equals(first.PixelFormat, info.PixelFormat, StringComparison.OrdinalIgnoreCase))
            {
                pixFmtDiff = true;
            }

            if (first.Fps > 0.1 && info.Fps > 0.1 && Math.Abs(first.Fps - info.Fps) > 0.5)
                fpsDiff = true;

            if (!string.Equals(firstContainerFamily, GetContainerFamily(clips[i].FilePath), StringComparison.OrdinalIgnoreCase))
                containerDiff = true;

            MediaStreamInfo? audio = info.AudioStreams.FirstOrDefault();
            if ((firstAudio is null) != (audio is null))
            {
                audioDiff = true;
            }
            else if (firstAudio is not null && audio is not null)
            {
                bool sameAudioCodec = string.Equals(firstAudio.CodecName, audio.CodecName, StringComparison.OrdinalIgnoreCase);
                bool sameRate = firstAudio.SampleRate <= 0 || audio.SampleRate <= 0 || firstAudio.SampleRate == audio.SampleRate;
                bool sameChannels = firstAudio.Channels <= 0 || audio.Channels <= 0 || firstAudio.Channels == audio.Channels;
                if (!sameAudioCodec || !sameRate || !sameChannels)
                    audioDiff = true;
            }
        }

        if (resDiff)
            reasons.Add("Çözünürlük veya yön farklı");
        if (codecDiff)
            reasons.Add("Video kodek/profil farklı");
        if (pixFmtDiff)
            reasons.Add("Piksel biçimi / bit derinliği farklı");
        if (fpsDiff)
            reasons.Add("Kare hızı (FPS) farklı");
        if (containerDiff)
            reasons.Add("Konteyner formatı farklı");
        if (audioDiff)
            reasons.Add("Ses akışı veya örnekleme farklı");

        bool canLossless = reasons.Count == 0;

        return new MergeCompatibilityReport(
            HasEnoughClips: true,
            AllClipsProbed: true,
            CanLosslessConcat: canLossless,
            MismatchReasons: reasons,
            RecommendedWidth: recW,
            RecommendedHeight: recH,
            RecommendedFps: recFps,
            TotalDurationSeconds: totalDuration,
            TotalSizeBytes: totalSize,
            AnyClipHasAudio: anyAudio,
            DefaultLosslessExtension: defaultExt);
    }

    public static bool ShouldUseLosslessConcat(MergeMode mode, MergeCompatibilityReport report) => mode switch
    {
        MergeMode.ForceLossless => true,
        MergeMode.ForceReencode => false,
        _ => report.CanLosslessConcat
    };

    public static bool IsClipCompatibleWithFirst(MediaInfo? first, MediaInfo? candidate)
    {
        if (first is null || candidate is null)
            return true;

        if (first.DisplayWidth != candidate.DisplayWidth ||
            first.DisplayHeight != candidate.DisplayHeight ||
            first.RotationDegrees != candidate.RotationDegrees ||
            !AreSarCompatible(first.SampleAspectRatio, candidate.SampleAspectRatio))
        {
            return false;
        }

        if (!string.Equals(first.VideoCodec, candidate.VideoCodec, StringComparison.OrdinalIgnoreCase))
            return false;

        if (!string.IsNullOrEmpty(first.VideoProfile) && !string.IsNullOrEmpty(candidate.VideoProfile) &&
            !string.Equals(first.VideoProfile, candidate.VideoProfile, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (!string.IsNullOrEmpty(first.PixelFormat) && !string.IsNullOrEmpty(candidate.PixelFormat) &&
            !string.Equals(first.PixelFormat, candidate.PixelFormat, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (first.Fps > 0.1 && candidate.Fps > 0.1 && Math.Abs(first.Fps - candidate.Fps) > 0.5)
            return false;

        if (!string.Equals(GetContainerFamily(first.FilePath), GetContainerFamily(candidate.FilePath), StringComparison.OrdinalIgnoreCase))
            return false;

        MediaStreamInfo? a0 = first.AudioStreams.FirstOrDefault();
        MediaStreamInfo? a1 = candidate.AudioStreams.FirstOrDefault();
        if ((a0 is null) != (a1 is null))
            return false;

        if (a0 is not null && a1 is not null)
        {
            if (!string.Equals(a0.CodecName, a1.CodecName, StringComparison.OrdinalIgnoreCase))
                return false;
            if (a0.SampleRate > 0 && a1.SampleRate > 0 && a0.SampleRate != a1.SampleRate)
                return false;
            if (a0.Channels > 0 && a1.Channels > 0 && a0.Channels != a1.Channels)
                return false;
        }

        return true;
    }

    public static async Task<MergeResult> MergeAsync(
        IReadOnlyList<MergeClipSource> clips,
        string outputFilePath,
        MergeOptions options,
        HardwareAcceleratorInfo? hardware = null,
        IProgress<FFmpegProgressInfo>? progress = null,
        CancellationToken cancellationToken = default)
    {
        if (clips.Count < 2)
            return new MergeResult(false, false, outputFilePath, "Birleştirmek için en az 2 video dosyası gereklidir.");

        foreach (MergeClipSource clip in clips)
        {
            if (!File.Exists(clip.FilePath))
                return new MergeResult(false, false, outputFilePath, $"Kaynak dosya bulunamadı: {Path.GetFileName(clip.FilePath)}");
        }

        // Ensure all clips are probed before deciding lossless vs re-encode
        var probedClips = new List<MergeClipSource>(clips.Count);
        foreach (MergeClipSource clip in clips)
        {
            cancellationToken.ThrowIfCancellationRequested();
            MediaInfo? info = clip.MediaInfo ?? await FFprobeService.ProbeMediaAsync(clip.FilePath, cancellationToken);
            probedClips.Add(new MergeClipSource(clip.FilePath, info));
        }

        MergeCompatibilityReport report = AnalyzeCompatibility(probedClips);
        bool useLossless = ShouldUseLosslessConcat(options.Mode, report);

        string? outDir = Path.GetDirectoryName(outputFilePath);
        if (!string.IsNullOrEmpty(outDir))
            Directory.CreateDirectory(outDir);

        if (useLossless)
        {
            MergeResult losslessResult = await ExecuteLosslessConcatAsync(
                probedClips, outputFilePath, report.TotalDurationSeconds, progress, cancellationToken);

            if (losslessResult.Success || options.Mode == MergeMode.ForceLossless)
                return losslessResult;

            // In Auto mode, fall back cleanly to scaled re-encode when bitstream/container concat fails
            FFmpegRunner.CurrentScope?.Log("WARN", "Kayıpsız birleştirme uyuşmazlık nedeniyle başarısız oldu; otomatik yeniden kodlama moduna geçiliyor...");
        }

        return await ExecuteScaledReencodeMergeAsync(
            probedClips, outputFilePath, options, report, hardware, progress, cancellationToken);
    }

    private static async Task<MergeResult> ExecuteLosslessConcatAsync(
        IReadOnlyList<MergeClipSource> clips,
        string outputFilePath,
        double totalDurationSeconds,
        IProgress<FFmpegProgressInfo>? progress,
        CancellationToken cancellationToken)
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"VideoTools_Merge_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);

        try
        {
            string concatListPath = Path.Combine(tempDir, "concat_list.txt");
            var listBuilder = new StringBuilder();
            foreach (MergeClipSource clip in clips)
            {
                string escaped = clip.FilePath.Replace("\\", "/").Replace("'", "'\\''");
                listBuilder.Append("file '").Append(escaped).AppendLine("'");
            }

            await File.WriteAllTextAsync(concatListPath, listBuilder.ToString(), new UTF8Encoding(false), cancellationToken);

            string ext = Path.GetExtension(outputFilePath);
            string faststart = ext.Equals(".mp4", StringComparison.OrdinalIgnoreCase) ||
                               ext.Equals(".mov", StringComparison.OrdinalIgnoreCase)
                ? "-movflags +faststart "
                : string.Empty;

            // Avoid copying incompatible subtitle/attached_pic streams into MP4/MOV/WebM
            string subtitleMap = ext.Equals(".mkv", StringComparison.OrdinalIgnoreCase)
                ? "-map 0:s? "
                : string.Empty;

            string args = $"-f concat -safe 0 -i \"{concatListPath}\" -map 0:v:0 -map 0:a? {subtitleMap}-c copy {faststart}\"{outputFilePath}\"";
            FFmpegRunResult run = await FFmpegRunner.RunAsync(args, totalDurationSeconds, progress, cancellationToken);

            if (run.Success)
            {
                return new MergeResult(
                    Success: true,
                    UsedLosslessConcat: true,
                    OutputFilePath: outputFilePath,
                    Message: $"{clips.Count} klip kayıpsız birleştirildi: {Path.GetFileName(outputFilePath)}",
                    Elapsed: run.Elapsed);
            }

            string err = string.IsNullOrWhiteSpace(run.ErrorOutput)
                ? $"FFmpeg çıkış kodu: {run.ExitCode}"
                : run.ErrorOutput;

            return new MergeResult(
                Success: false,
                UsedLosslessConcat: true,
                OutputFilePath: outputFilePath,
                Message: "Kayıpsız birleştirme başarısız oldu (farklı formatlar için GPU Ölçekleme modunu deneyin).",
                ErrorDetails: err,
                Elapsed: run.Elapsed);
        }
        finally
        {
            TryDeleteDirectory(tempDir);
        }
    }

    private static async Task<MergeResult> ExecuteScaledReencodeMergeAsync(
        IReadOnlyList<MergeClipSource> clips,
        string outputFilePath,
        MergeOptions options,
        MergeCompatibilityReport report,
        HardwareAcceleratorInfo? hardware,
        IProgress<FFmpegProgressInfo>? progress,
        CancellationToken cancellationToken)
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"VideoTools_MergeEnc_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);

        try
        {
            int targetWidth = MakeEven(options.TargetWidth > 0 ? options.TargetWidth : report.RecommendedWidth);
            int targetHeight = MakeEven(options.TargetHeight > 0 ? options.TargetHeight : report.RecommendedHeight);
            double targetFps = options.TargetFps > 0 ? options.TargetFps : report.RecommendedFps;
            if (targetFps < 1 || targetFps > 240) targetFps = 30.0;

            EncodePreset preset = options.ReencodePreset.Clone();
            preset.Container = ResolveContainerFromExtension(outputFilePath, preset.Container);

            AudioEncodeMode effectiveAudio = preset.GetEffectiveAudioMode();
            bool includeAudio = report.AnyClipHasAudio && effectiveAudio != AudioEncodeMode.Mute;

            string fpsStr = targetFps.ToString("0.###", CultureInfo.InvariantCulture);

            var filterBuilder = new StringBuilder();
            var concatInputs = new StringBuilder();

            for (int i = 0; i < clips.Count; i++)
            {
                MergeClipSource clip = clips[i];
                if (options.ScaleMode == MergeScaleMode.CropFill)
                {
                    filterBuilder.Append(
                        $"[{i}:v:0]scale={targetWidth}:{targetHeight}:force_original_aspect_ratio=increase:flags=lanczos:out_range=tv," +
                        $"crop={targetWidth}:{targetHeight},setsar=1,fps={fpsStr},format=yuv420p,setparams=range=tv,setpts=PTS-STARTPTS[v{i}];\n");
                }
                else
                {
                    filterBuilder.Append(
                        $"[{i}:v:0]scale={targetWidth}:{targetHeight}:force_original_aspect_ratio=decrease:flags=lanczos:out_range=tv," +
                        $"pad={targetWidth}:{targetHeight}:(ow-iw)/2:(oh-ih)/2:color=black,setsar=1,fps={fpsStr},format=yuv420p,setparams=range=tv,setpts=PTS-STARTPTS[v{i}];\n");
                }

                if (includeAudio)
                {
                    bool clipHasAudio = clip.MediaInfo is { AudioStreams.Count: > 0 };
                    if (clipHasAudio)
                    {
                        filterBuilder.Append(
                            $"[{i}:a:0]aresample=48000:async=1:first_pts=0,aformat=sample_fmts=fltp:channel_layouts=stereo,asetpts=PTS-STARTPTS[a{i}];\n");
                    }
                    else
                    {
                        double clipDur = Math.Max(0.1, clip.MediaInfo?.DurationSeconds ?? 1.0);
                        string durStr = clipDur.ToString("0.###", CultureInfo.InvariantCulture);
                        filterBuilder.Append(
                            $"anullsrc=r=48000:cl=stereo,atrim=0:{durStr},asetpts=PTS-STARTPTS[a{i}];\n");
                    }

                    concatInputs.Append($"[v{i}][a{i}]");
                }
                else
                {
                    concatInputs.Append($"[v{i}]");
                }
            }

            if (includeAudio)
            {
                filterBuilder.Append($"{concatInputs}concat=n={clips.Count}:v=1:a=1[vout][aout]");
            }
            else
            {
                filterBuilder.Append($"{concatInputs}concat=n={clips.Count}:v=1:a=0[vout]");
            }

            string filterScriptPath = Path.Combine(tempDir, "merge_filter.txt");
            await File.WriteAllTextAsync(filterScriptPath, filterBuilder.ToString(), new UTF8Encoding(false), cancellationToken);

            string BuildMergeCommandArgs(EncodePreset encodePreset, HardwareAcceleratorInfo? hw)
            {
                var argsBuilder = new StringBuilder();
                foreach (MergeClipSource clip in clips)
                {
                    argsBuilder.Append($"-i \"{clip.FilePath}\" ");
                }

                argsBuilder.Append($"-/filter_complex \"{filterScriptPath}\" ");
                argsBuilder.Append("-map \"[vout]\" ");
                if (includeAudio)
                    argsBuilder.Append("-map \"[aout]\" ");

                encodePreset.AppendOutputEncodingArguments(
                    argsBuilder,
                    hw,
                    report.TotalDurationSeconds,
                    includeAudio: includeAudio,
                    allowAudioCopy: false,
                    sourceFps: targetFps);

                argsBuilder.Append($"\"{outputFilePath}\"");
                return argsBuilder.ToString();
            }

            ResolvedEncoderInfo resolved = preset.ResolveEncoder(hardware);
            FFmpegRunResult run = await FFmpegRunner.RunAsync(
                BuildMergeCommandArgs(preset, hardware),
                report.TotalDurationSeconds,
                progress,
                cancellationToken);

            // Automatic CPU fallback when hardware encoder rejects resolution/format (e.g. 4K portrait on older GPUs)
            if (!run.Success && resolved.IsHardwareAccelerated)
            {
                FFmpegRunner.CurrentScope?.Log("WARN", $"{resolved.VideoEncoder} birleştirme başarısız oldu; otomatik CPU kodlayıcıya geçiliyor...");
                EncodePreset cpuPreset = preset.Clone();
                cpuPreset.PreferHardware = false;
                if (cpuPreset.VideoEncoder != VideoEncoderId.Auto)
                {
                    cpuPreset.VideoCodec = VideoEncoderCatalog.MapEncoderToLegacyCodec(cpuPreset.VideoEncoder);
                    cpuPreset.VideoEncoder = VideoEncoderId.Auto;
                }

                resolved = cpuPreset.ResolveEncoder(null);
                run = await FFmpegRunner.RunAsync(
                    BuildMergeCommandArgs(cpuPreset, null),
                    report.TotalDurationSeconds,
                    progress,
                    cancellationToken);
            }

            if (run.Success)
            {
                return new MergeResult(
                    Success: true,
                    UsedLosslessConcat: false,
                    OutputFilePath: outputFilePath,
                    Message: $"{clips.Count} klip {targetWidth}×{targetHeight} ({resolved.VideoEncoder}) olarak birleştirildi: {Path.GetFileName(outputFilePath)}",
                    Elapsed: run.Elapsed);
            }

            string err = string.IsNullOrWhiteSpace(run.ErrorOutput)
                ? $"FFmpeg çıkış kodu: {run.ExitCode}"
                : run.ErrorOutput;

            return new MergeResult(
                Success: false,
                UsedLosslessConcat: false,
                OutputFilePath: outputFilePath,
                Message: "Ölçekleyerek birleştirme sırasında FFmpeg hatası oluştu.",
                ErrorDetails: err,
                Elapsed: run.Elapsed);
        }
        finally
        {
            TryDeleteDirectory(tempDir);
        }
    }

    private static ContainerFormat ResolveContainerFromExtension(string filePath, ContainerFormat fallback)
    {
        return Path.GetExtension(filePath).ToLowerInvariant() switch
        {
            ".mp4" or ".m4v" => ContainerFormat.Mp4,
            ".mkv" => ContainerFormat.Mkv,
            ".webm" => ContainerFormat.WebM,
            ".mov" => ContainerFormat.Mov,
            _ => fallback
        };
    }

    private static string GetContainerFamily(string filePath)
    {
        return Path.GetExtension(filePath).ToLowerInvariant() switch
        {
            ".mp4" or ".m4v" or ".mov" => "isobmff",
            ".mkv" or ".mka" => "matroska",
            ".webm" => "webm",
            ".ts" or ".m2ts" or ".mts" => "mpegts",
            string ext => ext
        };
    }

    private static bool AreSarCompatible(string? sarA, string? sarB)
    {
        string normA = NormalizeSar(sarA);
        string normB = NormalizeSar(sarB);
        return string.Equals(normA, normB, StringComparison.OrdinalIgnoreCase);
    }

    private static string NormalizeSar(string? sar)
    {
        if (string.IsNullOrWhiteSpace(sar) || sar == "0:1" || sar == "N/A")
            return "1:1";
        return sar.Trim();
    }

    private static int MakeEven(int value)
    {
        int clamped = Math.Max(2, value);
        return (clamped & 1) == 1 ? clamped + 1 : clamped;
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
}
