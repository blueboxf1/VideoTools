using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text.RegularExpressions;
using System.Windows.Media.Imaging;
using VideoTools.Models;

namespace VideoTools.Core;

public sealed record AutoCropResult(
    bool Success,
    int Top,
    int Bottom,
    int Left,
    int Right,
    CropRegion? Region,
    string Message);

public sealed record FrameGrabResult(
    bool Success,
    BitmapSource? Image,
    int PixelWidth,
    int PixelHeight,
    string? ErrorMessage = null);

public sealed record AudioExtractResult(
    bool Success,
    string OutputFilePath,
    string Message,
    TimeSpan Elapsed,
    string? ErrorDetails = null);

public static class MediaToolsService
{
    public static async Task<FrameGrabResult> CaptureFrameAsync(
        string inputFilePath,
        double positionSeconds,
        VideoTransformOptions? preCropTransform = null,
        CancellationToken cancellationToken = default)
    {
        string? ffmpegPath = HardwareDetector.ResolveToolPath("ffmpeg.exe");
        if (string.IsNullOrEmpty(ffmpegPath))
            return new FrameGrabResult(false, null, 0, 0, "bin_tools/ffmpeg.exe bulunamadı.");

        if (!File.Exists(inputFilePath))
            return new FrameGrabResult(false, null, 0, 0, "Video dosyası bulunamadı.");

        string? vf = preCropTransform?.BuildRotateFlipFilterString();

        double[] candidatePositions = positionSeconds > 0.25
            ? [positionSeconds, Math.Max(0, positionSeconds - 0.5), 0.0]
            : [Math.Max(0, positionSeconds), 0.0];

        byte[]? pngBytes = null;
        string? lastErr = null;

        foreach (double pos in candidatePositions)
        {
            cancellationToken.ThrowIfCancellationRequested();

            string posStr = pos.ToString("0.###", CultureInfo.InvariantCulture);
            string vfArg = string.IsNullOrEmpty(vf) ? string.Empty : $" -vf \"{vf}\"";
            string args = $"-v error -ss {posStr} -i \"{inputFilePath}\"{vfArg} -frames:v 1 -f image2pipe -vcodec png pipe:1";

            (byte[] bytes, string stderr) = await RunCaptureBytesAsync(ffmpegPath, args, cancellationToken);
            if (bytes.Length > 0)
            {
                pngBytes = bytes;
                break;
            }

            if (!string.IsNullOrWhiteSpace(stderr))
                lastErr = stderr;
        }

        if (pngBytes is null || pngBytes.Length == 0)
        {
            return new FrameGrabResult(
                false,
                null,
                0,
                0,
                string.IsNullOrWhiteSpace(lastErr) ? "Video karesi yakalanamadı." : lastErr.Trim());
        }

        try
        {
            using var ms = new MemoryStream(pngBytes);
            var bitmap = new BitmapImage();
            bitmap.BeginInit();
            bitmap.CacheOption = BitmapCacheOption.OnLoad;
            bitmap.StreamSource = ms;
            bitmap.EndInit();
            bitmap.Freeze();

            return new FrameGrabResult(true, bitmap, bitmap.PixelWidth, bitmap.PixelHeight);
        }
        catch (Exception ex)
        {
            return new FrameGrabResult(false, null, 0, 0, $"Kare çözümlenemedi: {ex.Message}");
        }
    }

    public static string GetRecommendedAudioExtractExtension(AudioExtractFormat format, string? sourceCodecName)
    {
        return format switch
        {
            AudioExtractFormat.Mp3_320 => ".mp3",
            AudioExtractFormat.Aac_192 => ".m4a",
            AudioExtractFormat.Wav_Pcm => ".wav",
            AudioExtractFormat.Flac => ".flac",
            _ => (sourceCodecName?.ToLowerInvariant()) switch
            {
                "aac" => ".m4a",
                "mp3" => ".mp3",
                "opus" => ".opus",
                "flac" => ".flac",
                "ac3" => ".ac3",
                "eac3" => ".eac3",
                "vorbis" => ".ogg",
                "pcm_s16le" or "pcm_s24le" or "pcm_f32le" => ".wav",
                _ => ".mka"
            }
        };
    }

    public static async Task<AudioExtractResult> ExtractAudioStreamAsync(
        string inputFilePath,
        string outputFilePath,
        int audioStreamRelativeIndex,
        AudioExtractFormat format,
        double durationSeconds,
        IProgress<FFmpegProgressInfo>? progress = null,
        CancellationToken cancellationToken = default)
    {
        if (!File.Exists(inputFilePath))
            return new AudioExtractResult(false, outputFilePath, "Kaynak video dosyası bulunamadı.", TimeSpan.Zero);

        string? outDir = Path.GetDirectoryName(outputFilePath);
        if (!string.IsNullOrEmpty(outDir))
            Directory.CreateDirectory(outDir);

        int safeIdx = Math.Max(0, audioStreamRelativeIndex);
        string codecArgs = format switch
        {
            AudioExtractFormat.Mp3_320 => "-c:a libmp3lame -b:a 320k",
            AudioExtractFormat.Aac_192 => "-c:a aac -b:a 192k",
            AudioExtractFormat.Wav_Pcm => "-c:a pcm_s16le",
            AudioExtractFormat.Flac => "-c:a flac",
            _ => "-c:a copy"
        };

        string arguments = $"-i \"{inputFilePath}\" -map 0:a:{safeIdx} -vn {codecArgs} \"{outputFilePath}\"";
        FFmpegRunResult run = await FFmpegRunner.RunAsync(arguments, durationSeconds, progress, cancellationToken);

        if (!run.Success)
        {
            return new AudioExtractResult(
                false,
                outputFilePath,
                "Ses dışa aktarma sırasında FFmpeg hatası oluştu.",
                run.Elapsed,
                run.ErrorOutput);
        }

        string modeLabel = format == AudioExtractFormat.Copy ? "Kayıpsız Kopya" : format.ToString();
        return new AudioExtractResult(
            true,
            outputFilePath,
            $"Ses akışı çıkarıldı ({modeLabel}): {Path.GetFileName(outputFilePath)}",
            run.Elapsed);
    }

    private static readonly Regex CropDetectRegex = new(
        @"crop=(?<w>\d+):(?<h>\d+):(?<x>\d+):(?<y>\d+)",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    public static async Task<AutoCropResult> DetectAutoCropAsync(
        string inputFilePath,
        double durationSeconds,
        int sourceWidth,
        int sourceHeight,
        VideoTransformOptions? preCropTransform = null,
        CancellationToken cancellationToken = default)
    {
        string? ffmpegPath = HardwareDetector.ResolveToolPath("ffmpeg.exe");
        if (string.IsNullOrEmpty(ffmpegPath))
            return new AutoCropResult(false, 0, 0, 0, 0, null, "bin_tools/ffmpeg.exe bulunamadı.");

        if (!File.Exists(inputFilePath))
            return new AutoCropResult(false, 0, 0, 0, 0, null, "Kaynak video dosyası bulunamadı.");

        (int postW, int postH) = preCropTransform is not null
            ? preCropTransform.GetPostRotateDimensions(sourceWidth, sourceHeight)
            : (sourceWidth, sourceHeight);

        if (postW <= 0 || postH <= 0)
            return new AutoCropResult(false, 0, 0, 0, 0, null, "Video çözünürlüğü okunamadı.");

        double[] samplePoints = durationSeconds > 12
            ? [durationSeconds * 0.15, durationSeconds * 0.45, durationSeconds * 0.75]
            : durationSeconds > 2
                ? [durationSeconds * 0.25, durationSeconds * 0.65]
                : [0.0];

        string? preVf = preCropTransform?.BuildRotateFlipFilterString();
        string vf = string.IsNullOrEmpty(preVf)
            ? "cropdetect=limit=24:round=2:reset=0"
            : $"{preVf},cropdetect=limit=24:round=2:reset=0";

        int minX = int.MaxValue;
        int minY = int.MaxValue;
        int maxRight = 0;
        int maxBottom = 0;
        int matchCount = 0;

        foreach (double pos in samplePoints)
        {
            cancellationToken.ThrowIfCancellationRequested();
            string posStr = Math.Max(0, pos).ToString("0.###", CultureInfo.InvariantCulture);
            string args = $"-hide_banner -loglevel info -ss {posStr} -i \"{inputFilePath}\" -frames:v 12 -vf \"{vf}\" -an -f null NUL";

            (_, string stderr) = await RunCaptureBytesAsync(ffmpegPath, args, cancellationToken);
            MatchCollection matches = CropDetectRegex.Matches(stderr);
            foreach (Match m in matches)
            {
                if (!int.TryParse(m.Groups["w"].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int w) ||
                    !int.TryParse(m.Groups["h"].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int h) ||
                    !int.TryParse(m.Groups["x"].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int x) ||
                    !int.TryParse(m.Groups["y"].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int y))
                {
                    continue;
                }

                if (w < 16 || h < 16 || w > postW || h > postH)
                    continue;

                minX = Math.Min(minX, x);
                minY = Math.Min(minY, y);
                maxRight = Math.Max(maxRight, x + w);
                maxBottom = Math.Max(maxBottom, y + h);
                matchCount++;
            }
        }

        if (matchCount == 0 || maxRight <= minX || maxBottom <= minY)
            return new AutoCropResult(false, 0, 0, 0, 0, null, "Otomatik kırpma verisi algılanamadı.");

        int left = Math.Clamp(minX & ~1, 0, Math.Max(0, postW - 16));
        int top = Math.Clamp(minY & ~1, 0, Math.Max(0, postH - 16));
        int right = Math.Clamp((postW - maxRight) & ~1, 0, Math.Max(0, postW - left - 16));
        int bottom = Math.Clamp((postH - maxBottom) & ~1, 0, Math.Max(0, postH - top - 16));

        int cropW = Math.Max(16, (postW - left - right) & ~1);
        int cropH = Math.Max(16, (postH - top - bottom) & ~1);
        var region = new CropRegion(left, top, cropW, cropH).NormalizeForFrame(postW, postH);

        if (region.IsFullFrame(postW, postH))
            return new AutoCropResult(true, 0, 0, 0, 0, null, "Siyah kenarlık algılanmadı (tam kare).");

        return new AutoCropResult(
            true,
            top,
            bottom,
            left,
            right,
            region,
            $"Otomatik kırpma algılandı: {region.Width}×{region.Height} (Ü:{top} A:{bottom} S:{left} Sğ:{right})");
    }

    private static async Task<(byte[] Bytes, string Stderr)> RunCaptureBytesAsync(
        string executablePath,
        string arguments,
        CancellationToken cancellationToken)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = executablePath,
            Arguments = arguments,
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
                return ([], "FFmpeg işlemi başlatılamadı.");

            Task<string> stderrTask = process.StandardError.ReadToEndAsync(cancellationToken);

            using var ms = new MemoryStream();
            await process.StandardOutput.BaseStream.CopyToAsync(ms, cancellationToken);
            await process.WaitForExitAsync(cancellationToken);
            string stderr = await stderrTask;

            return process.ExitCode == 0 ? (ms.ToArray(), stderr) : ([], stderr);
        }
        catch (OperationCanceledException)
        {
            TryKill(process);
            throw;
        }
        catch (Exception ex)
        {
            TryKill(process);
            return ([], ex.Message);
        }
        finally
        {
            process?.Dispose();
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
