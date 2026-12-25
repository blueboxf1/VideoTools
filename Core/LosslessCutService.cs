using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using VideoTools.Models;

namespace VideoTools.Core;

public sealed record CutSegment(double StartSeconds, double EndSeconds)
{
    public double DurationSeconds => Math.Max(0, EndSeconds - StartSeconds);
}

public sealed record LosslessCutProgress(int CurrentStep, int TotalSteps, string StatusMessage);

public sealed record LosslessCutResult(
    bool Success,
    IReadOnlyList<string> OutputFiles,
    string Message,
    string? ErrorDetails = null);

public static class LosslessCutService
{
    public static async Task<LosslessCutResult> CutSingleSegmentAsync(
        string inputFilePath,
        string outputFilePath,
        CutSegment segment,
        IProgress<LosslessCutProgress>? progress = null,
        CancellationToken cancellationToken = default,
        AudioStreamOptions? audioOptions = null)
    {
        string? ffmpegPath = HardwareDetector.ResolveToolPath("ffmpeg.exe");
        if (string.IsNullOrEmpty(ffmpegPath))
            return new LosslessCutResult(false, [], "bin_tools/ffmpeg.exe bulunamadı.");

        if (!File.Exists(inputFilePath))
            return new LosslessCutResult(false, [], "Kaynak video dosyası bulunamadı.");

        if (segment.DurationSeconds <= 0.01)
            return new LosslessCutResult(false, [], "Geçersiz kesim aralığı.");

        progress?.Report(new LosslessCutProgress(1, 1, "Kayıpsız kesim yapılıyor..."));

        (bool ok, string stderr) = await RunLosslessSegmentCutAsync(
            ffmpegPath, inputFilePath, outputFilePath, segment, audioOptions, cancellationToken);

        return ok
            ? new LosslessCutResult(true, [outputFilePath], $"Kayıpsız kesim tamamlandı: {Path.GetFileName(outputFilePath)}")
            : new LosslessCutResult(false, [], "Kayıpsız kesim sırasında FFmpeg hatası oluştu.", stderr);
    }

    public static async Task<LosslessCutResult> CutMultipleSegmentsSeparateAsync(
        string inputFilePath,
        string outputDirectory,
        IReadOnlyList<CutSegment> segments,
        IProgress<LosslessCutProgress>? progress = null,
        CancellationToken cancellationToken = default,
        AudioStreamOptions? audioOptions = null)
    {
        string? ffmpegPath = HardwareDetector.ResolveToolPath("ffmpeg.exe");
        if (string.IsNullOrEmpty(ffmpegPath))
            return new LosslessCutResult(false, [], "bin_tools/ffmpeg.exe bulunamadı.");

        if (!File.Exists(inputFilePath))
            return new LosslessCutResult(false, [], "Kaynak video dosyası bulunamadı.");

        if (segments.Count == 0)
            return new LosslessCutResult(false, [], "Kesilecek segment seçilmedi.");

        Directory.CreateDirectory(outputDirectory);

        string baseName = Path.GetFileNameWithoutExtension(inputFilePath);
        string ext = Path.GetExtension(inputFilePath);
        var outputs = new List<string>(segments.Count);

        for (int i = 0; i < segments.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();

            string outFile = Path.Combine(outputDirectory, $"{baseName}_part{i + 1:00}{ext}");
            progress?.Report(new LosslessCutProgress(i + 1, segments.Count, $"Segment {i + 1}/{segments.Count} kesiliyor..."));

            (bool ok, string stderr) = await RunLosslessSegmentCutAsync(
                ffmpegPath, inputFilePath, outFile, segments[i], audioOptions, cancellationToken);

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

        return new LosslessCutResult(true, outputs, $"{outputs.Count} segment kayıpsız olarak dışa aktarıldı.");
    }

    public static async Task<LosslessCutResult> CutAndMergeSegmentsAsync(
        string inputFilePath,
        string outputFilePath,
        IReadOnlyList<CutSegment> segments,
        IProgress<LosslessCutProgress>? progress = null,
        CancellationToken cancellationToken = default,
        AudioStreamOptions? audioOptions = null)
    {
        if (segments.Count == 1)
            return await CutSingleSegmentAsync(inputFilePath, outputFilePath, segments[0], progress, cancellationToken, audioOptions);

        string? ffmpegPath = HardwareDetector.ResolveToolPath("ffmpeg.exe");
        if (string.IsNullOrEmpty(ffmpegPath))
            return new LosslessCutResult(false, [], "bin_tools/ffmpeg.exe bulunamadı.");

        if (!File.Exists(inputFilePath))
            return new LosslessCutResult(false, [], "Kaynak video dosyası bulunamadı.");

        if (segments.Count == 0)
            return new LosslessCutResult(false, [], "Birleştirilecek segment seçilmedi.");

        string tempDir = Path.Combine(Path.GetTempPath(), $"VideoTools_Cut_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);

        try
        {
            string ext = Path.GetExtension(inputFilePath);
            if (string.IsNullOrWhiteSpace(ext)) ext = ".mp4";

            int totalSteps = segments.Count + 1;
            var tempParts = new List<string>(segments.Count);

            for (int i = 0; i < segments.Count; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();

                string tempPart = Path.Combine(tempDir, $"part_{i + 1:000}{ext}");
                progress?.Report(new LosslessCutProgress(i + 1, totalSteps, $"Segment {i + 1}/{segments.Count} hazırlanıyor..."));

                (bool ok, string stderr) = await RunLosslessSegmentCutAsync(
                    ffmpegPath, inputFilePath, tempPart, segments[i], audioOptions, cancellationToken);

                if (!ok)
                {
                    return new LosslessCutResult(false, [], $"Segment {i + 1} hazırlanırken hata oluştu.", stderr);
                }

                tempParts.Add(tempPart);
            }

            string concatListPath = Path.Combine(tempDir, "concat_list.txt");
            var sb = new StringBuilder();
            foreach (string part in tempParts)
            {
                string escaped = part.Replace("\\", "/").Replace("'", "'\\''");
                sb.Append("file '").Append(escaped).AppendLine("'");
            }

            await File.WriteAllTextAsync(concatListPath, sb.ToString(), new UTF8Encoding(false), cancellationToken);

            progress?.Report(new LosslessCutProgress(totalSteps, totalSteps, "Segmentler kayıpsız birleştiriliyor..."));

            string mergeArgs = $"-y -hide_banner -loglevel error -f concat -safe 0 -i \"{concatListPath}\" -map 0:v? -map 0:a? -map 0:s? -c copy \"{outputFilePath}\"";
            (bool mergeOk, string mergeStderr) = await RunFfmpegAsync(ffmpegPath, mergeArgs, cancellationToken);

            return mergeOk
                ? new LosslessCutResult(true, [outputFilePath], $"{segments.Count} segment tek dosyada birleştirildi: {Path.GetFileName(outputFilePath)}")
                : new LosslessCutResult(false, [], "Segment birleştirme sırasında FFmpeg hatası oluştu.", mergeStderr);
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
                // Ignore temp cleanup errors
            }
        }
    }

    private static Task<(bool Success, string Stderr)> RunLosslessSegmentCutAsync(
        string ffmpegPath,
        string inputFilePath,
        string outputFilePath,
        CutSegment segment,
        AudioStreamOptions? audioOptions,
        CancellationToken cancellationToken)
    {
        string startStr = segment.StartSeconds.ToString("0.###", CultureInfo.InvariantCulture);
        string durationStr = segment.DurationSeconds.ToString("0.###", CultureInfo.InvariantCulture);

        var mapSb = new StringBuilder("-map 0:v? ");
        bool muteAudio = false;

        if (audioOptions is { RemoveAllAudio: true })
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

        mapSb.Append("-map 0:s?");
        string muteArg = muteAudio ? " -an" : string.Empty;

        string arguments =
            $"-y -hide_banner -loglevel error -ss {startStr} -i \"{inputFilePath}\" -t {durationStr} {mapSb}{muteArg} -c copy -avoid_negative_ts make_zero \"{outputFilePath}\"";

        return RunFfmpegAsync(ffmpegPath, arguments, cancellationToken);
    }

    private static async Task<(bool Success, string Stderr)> RunFfmpegAsync(
        string ffmpegPath,
        string arguments,
        CancellationToken cancellationToken)
    {
        FFmpegExecutionScope? scope = FFmpegRunner.CurrentScope;
        scope?.Log("CMD", $"ffmpeg {arguments}");

        if (scope?.PauseController is not null)
            await scope.PauseController.WaitIfPausedAsync(cancellationToken);

        var startInfo = new ProcessStartInfo
        {
            FileName = ffmpegPath,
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
                return (false, "FFmpeg işlemi başlatılamadı.");

            scope?.PauseController?.AttachProcess(process);

            Task<string> stdoutTask = process.StandardOutput.ReadToEndAsync(cancellationToken);
            Task<string> stderrTask = process.StandardError.ReadToEndAsync(cancellationToken);

            await process.WaitForExitAsync(cancellationToken);
            await stdoutTask;
            string stderr = await stderrTask;

            if (!string.IsNullOrWhiteSpace(stderr))
            {
                foreach (string line in stderr.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                    scope?.Log("FFMPEG", line);
            }

            return (process.ExitCode == 0, stderr);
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
            return (false, ex.Message);
        }
        finally
        {
            if (process is not null)
                scope?.PauseController?.DetachProcess(process);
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
