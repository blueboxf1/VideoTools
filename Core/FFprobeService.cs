using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text.Json;

namespace VideoTools.Core;

public sealed record MediaStreamInfo(
    int Index,
    string CodecType,
    string CodecName,
    string? Language,
    string? Title,
    int Width,
    int Height,
    double Fps,
    int Channels,
    int SampleRate,
    long BitRate,
    string? PixelFormat = null,
    string? Profile = null,
    string? SampleAspectRatio = null,
    int RotationDegrees = 0,
    bool IsAttachedPic = false);

public sealed record MediaChapterInfo(
    int Index,
    double StartSeconds,
    double EndSeconds,
    string Title);

public sealed record MediaInfo(
    string FilePath,
    string FormatName,
    double DurationSeconds,
    long FileSizeBytes,
    long BitRate,
    int Width,
    int Height,
    double Fps,
    string VideoCodec,
    string? AudioCodec,
    IReadOnlyList<MediaStreamInfo> VideoStreams,
    IReadOnlyList<MediaStreamInfo> AudioStreams,
    IReadOnlyList<MediaStreamInfo> SubtitleStreams,
    IReadOnlyList<double> Keyframes,
    IReadOnlyList<MediaChapterInfo>? Chapters = null)
{
    public MediaStreamInfo? PrimaryVideoStream =>
        VideoStreams.FirstOrDefault(v => !v.IsAttachedPic) ?? VideoStreams.FirstOrDefault();

    public int RotationDegrees => PrimaryVideoStream?.RotationDegrees ?? 0;

    public int DisplayWidth => RotationDegrees is 90 or 270 ? Height : Width;

    public int DisplayHeight => RotationDegrees is 90 or 270 ? Width : Height;

    public string? PixelFormat => PrimaryVideoStream?.PixelFormat;

    public string? VideoProfile => PrimaryVideoStream?.Profile;

    public string? SampleAspectRatio => PrimaryVideoStream?.SampleAspectRatio;

    public string ResolutionText => DisplayWidth > 0 && DisplayHeight > 0 ? $"{DisplayWidth}×{DisplayHeight}" : "--";
    public string BitRateText => BitRate > 0 ? $"{BitRate / 1000.0:0} kbps" : "--";
    public IReadOnlyList<MediaChapterInfo> SafeChapters => Chapters ?? [];
}

public static class FFprobeService
{
    public static async Task<MediaInfo?> ProbeMediaAsync(string filePath, CancellationToken cancellationToken = default)
    {
        string? ffprobePath = HardwareDetector.ResolveToolPath("ffprobe.exe");
        if (string.IsNullOrEmpty(ffprobePath) || !File.Exists(filePath))
            return null;

        string arguments = $"-v error -print_format json -show_format -show_streams -show_chapters \"{filePath}\"";
        string? json = await RunProcessCaptureStdoutAsync(ffprobePath, arguments, cancellationToken);
        if (string.IsNullOrWhiteSpace(json))
            return null;

        try
        {
            using JsonDocument doc = JsonDocument.Parse(json);
            JsonElement root = doc.RootElement;

            string formatName = string.Empty;
            double duration = 0;
            long size = new FileInfo(filePath).Length;
            long formatBitRate = 0;

            if (root.TryGetProperty("format", out JsonElement formatEl))
            {
                formatName = GetString(formatEl, "format_name") ?? string.Empty;
                duration = ParseDouble(GetString(formatEl, "duration"));
                long parsedSize = ParseLong(GetString(formatEl, "size"));
                if (parsedSize > 0) size = parsedSize;
                formatBitRate = ParseLong(GetString(formatEl, "bit_rate"));
            }

            var videoStreams = new List<MediaStreamInfo>();
            var audioStreams = new List<MediaStreamInfo>();
            var subtitleStreams = new List<MediaStreamInfo>();

            if (root.TryGetProperty("streams", out JsonElement streamsEl) && streamsEl.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement streamEl in streamsEl.EnumerateArray())
                {
                    string codecType = GetString(streamEl, "codec_type") ?? string.Empty;
                    string codecName = GetString(streamEl, "codec_name") ?? "unknown";
                    int index = streamEl.TryGetProperty("index", out JsonElement idxEl) && idxEl.TryGetInt32(out int idx) ? idx : 0;
                    int width = streamEl.TryGetProperty("width", out JsonElement wEl) && wEl.TryGetInt32(out int w) ? w : 0;
                    int height = streamEl.TryGetProperty("height", out JsonElement hEl) && hEl.TryGetInt32(out int h) ? h : 0;
                    int channels = streamEl.TryGetProperty("channels", out JsonElement chEl) && chEl.TryGetInt32(out int ch) ? ch : 0;
                    int sampleRate = (int)ParseLong(GetString(streamEl, "sample_rate"));
                    long bitRate = ParseLong(GetString(streamEl, "bit_rate"));

                    double fps = ParseFrameRate(GetString(streamEl, "avg_frame_rate"));
                    if (fps <= 0)
                        fps = ParseFrameRate(GetString(streamEl, "r_frame_rate"));

                    if (duration <= 0)
                        duration = ParseDouble(GetString(streamEl, "duration"));

                    string? language = null;
                    string? title = null;
                    int rotationDegrees = 0;
                    if (streamEl.TryGetProperty("tags", out JsonElement tagsEl) && tagsEl.ValueKind == JsonValueKind.Object)
                    {
                        language = GetString(tagsEl, "language");
                        title = GetString(tagsEl, "title");
                        rotationDegrees = NormalizeRotation(ParseDouble(GetString(tagsEl, "rotate")));
                    }

                    if (rotationDegrees == 0 &&
                        streamEl.TryGetProperty("side_data_list", out JsonElement sideDataEl) &&
                        sideDataEl.ValueKind == JsonValueKind.Array)
                    {
                        foreach (JsonElement sd in sideDataEl.EnumerateArray())
                        {
                            if (sd.TryGetProperty("rotation", out _))
                            {
                                rotationDegrees = NormalizeRotation(ParseDouble(GetString(sd, "rotation")));
                                if (rotationDegrees != 0)
                                    break;
                            }
                        }
                    }

                    bool isAttachedPic = false;
                    if (streamEl.TryGetProperty("disposition", out JsonElement dispEl) &&
                        dispEl.ValueKind == JsonValueKind.Object &&
                        dispEl.TryGetProperty("attached_pic", out JsonElement picEl) &&
                        picEl.TryGetInt32(out int picFlag) &&
                        picFlag != 0)
                    {
                        isAttachedPic = true;
                    }

                    string? pixelFormat = GetString(streamEl, "pix_fmt");
                    string? profile = GetString(streamEl, "profile");
                    string? sar = GetString(streamEl, "sample_aspect_ratio");

                    var streamInfo = new MediaStreamInfo(
                        index, codecType, codecName, language, title, width, height, fps, channels, sampleRate, bitRate,
                        pixelFormat, profile, sar, rotationDegrees, isAttachedPic);

                    switch (codecType)
                    {
                        case "video":
                            videoStreams.Add(streamInfo);
                            break;
                        case "audio":
                            audioStreams.Add(streamInfo);
                            break;
                        case "subtitle":
                            subtitleStreams.Add(streamInfo);
                            break;
                    }
                }
            }

            var chapters = new List<MediaChapterInfo>();
            if (root.TryGetProperty("chapters", out JsonElement chaptersEl) && chaptersEl.ValueKind == JsonValueKind.Array)
            {
                int chIdx = 1;
                foreach (JsonElement chEl in chaptersEl.EnumerateArray())
                {
                    double startSec = ParseDouble(GetString(chEl, "start_time"));
                    double endSec = ParseDouble(GetString(chEl, "end_time"));
                    if (startSec < 0) startSec = 0;
                    if (endSec < startSec) endSec = startSec;

                    string title = $"Bölüm {chIdx}";
                    if (chEl.TryGetProperty("tags", out JsonElement chTagsEl) && chTagsEl.ValueKind == JsonValueKind.Object)
                    {
                        string? rawTitle = GetString(chTagsEl, "title");
                        if (!string.IsNullOrWhiteSpace(rawTitle))
                            title = rawTitle.Trim();
                    }

                    chapters.Add(new MediaChapterInfo(chIdx, startSec, endSec, title));
                    chIdx++;
                }
            }

            MediaStreamInfo? primaryVideo = videoStreams.FirstOrDefault(v => !v.IsAttachedPic) ?? videoStreams.FirstOrDefault();
            MediaStreamInfo? primaryAudio = audioStreams.FirstOrDefault();

            return new MediaInfo(
                FilePath: filePath,
                FormatName: formatName,
                DurationSeconds: duration,
                FileSizeBytes: size,
                BitRate: formatBitRate,
                Width: primaryVideo?.Width ?? 0,
                Height: primaryVideo?.Height ?? 0,
                Fps: primaryVideo?.Fps ?? 0,
                VideoCodec: primaryVideo?.CodecName ?? "--",
                AudioCodec: primaryAudio?.CodecName,
                VideoStreams: videoStreams,
                AudioStreams: audioStreams,
                SubtitleStreams: subtitleStreams,
                Keyframes: [],
                Chapters: chapters);
        }
        catch
        {
            return null;
        }
    }

    public static async Task<IReadOnlyList<double>> ProbeKeyframesAsync(string filePath, CancellationToken cancellationToken = default)
    {
        string? ffprobePath = HardwareDetector.ResolveToolPath("ffprobe.exe");
        if (string.IsNullOrEmpty(ffprobePath) || !File.Exists(filePath))
            return [];

        string arguments = $"-v error -select_streams v:0 -show_entries packet=pts_time,dts_time,flags -of json \"{filePath}\"";
        string? json = await RunProcessCaptureStdoutAsync(ffprobePath, arguments, cancellationToken);
        if (string.IsNullOrWhiteSpace(json))
            return [];

        try
        {
            using JsonDocument doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("packets", out JsonElement packetsEl) ||
                packetsEl.ValueKind != JsonValueKind.Array)
            {
                return [];
            }

            var keyframes = new List<double>();
            foreach (JsonElement packet in packetsEl.EnumerateArray())
            {
                string? flags = GetString(packet, "flags");
                if (string.IsNullOrEmpty(flags) || !flags.Contains('K', StringComparison.OrdinalIgnoreCase))
                    continue;

                double ts = ParseDouble(GetString(packet, "pts_time"));
                if (ts < 0)
                    ts = ParseDouble(GetString(packet, "dts_time"));

                if (ts >= 0)
                    keyframes.Add(ts);
            }

            keyframes.Sort();
            return DeduplicateKeyframes(keyframes);
        }
        catch
        {
            return [];
        }
    }

    public static async Task<float[]> ExtractWaveformPeaksAsync(
        string filePath,
        int bucketCount = 600,
        CancellationToken cancellationToken = default)
    {
        string? ffmpegPath = HardwareDetector.ResolveToolPath("ffmpeg.exe");
        if (string.IsNullOrEmpty(ffmpegPath) || !File.Exists(filePath) || bucketCount <= 0)
            return [];

        var startInfo = new ProcessStartInfo
        {
            FileName = ffmpegPath,
            Arguments = $"-v error -i \"{filePath}\" -vn -ac 1 -ar 4000 -f s16le pipe:1",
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
                return [];

            Task<string> stderrTask = process.StandardError.ReadToEndAsync(cancellationToken);

            using var ms = new MemoryStream();
            await process.StandardOutput.BaseStream.CopyToAsync(ms, cancellationToken);
            await process.WaitForExitAsync(cancellationToken);
            await stderrTask;

            byte[] pcm = ms.ToArray();
            int totalSamples = pcm.Length / 2;
            if (totalSamples == 0)
                return [];

            var peaks = new float[bucketCount];
            double samplesPerBucket = (double)totalSamples / bucketCount;
            float globalMax = 0.0001f;

            for (int b = 0; b < bucketCount; b++)
            {
                int startSample = (int)(b * samplesPerBucket);
                int endSample = Math.Min(totalSamples, Math.Max(startSample + 1, (int)((b + 1) * samplesPerBucket)));

                int maxAbs = 0;
                for (int s = startSample; s < endSample; s++)
                {
                    int byteIdx = s * 2;
                    short sample = (short)(pcm[byteIdx] | (pcm[byteIdx + 1] << 8));
                    int abs = sample == short.MinValue ? short.MaxValue : Math.Abs(sample);
                    if (abs > maxAbs) maxAbs = abs;
                }

                float normalized = maxAbs / 32768f;
                peaks[b] = normalized;
                if (normalized > globalMax) globalMax = normalized;
            }

            if (globalMax > 0.01f)
            {
                for (int b = 0; b < bucketCount; b++)
                    peaks[b] = Math.Clamp(peaks[b] / globalMax, 0f, 1f);
            }

            return peaks;
        }
        catch
        {
            TryKill(process);
            return [];
        }
        finally
        {
            process?.Dispose();
        }
    }

    private static async Task<string?> RunProcessCaptureStdoutAsync(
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
                return null;

            Task<string> stdoutTask = process.StandardOutput.ReadToEndAsync(cancellationToken);
            Task<string> stderrTask = process.StandardError.ReadToEndAsync(cancellationToken);

            await process.WaitForExitAsync(cancellationToken);
            string stdout = await stdoutTask;
            await stderrTask;

            return process.ExitCode == 0 ? stdout : null;
        }
        catch
        {
            TryKill(process);
            return null;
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

    private static List<double> DeduplicateKeyframes(List<double> sorted)
    {
        var result = new List<double>(sorted.Count);
        foreach (double ts in sorted)
        {
            if (result.Count == 0 || Math.Abs(ts - result[^1]) > 0.005)
                result.Add(ts);
        }
        return result;
    }

    private static string? GetString(JsonElement element, string propertyName)
    {
        if (!element.TryGetProperty(propertyName, out JsonElement prop))
            return null;

        return prop.ValueKind == JsonValueKind.String ? prop.GetString() : prop.ToString();
    }

    private static double ParseDouble(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return -1;

        return double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out double result)
            ? result
            : -1;
    }

    private static long ParseLong(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return 0;

        return long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out long result)
            ? result
            : 0;
    }

    private static double ParseFrameRate(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw) || raw == "0/0")
            return 0;

        int slash = raw.IndexOf('/');
        if (slash > 0)
        {
            double num = ParseDouble(raw[..slash]);
            double den = ParseDouble(raw[(slash + 1)..]);
            return num > 0 && den > 0 ? num / den : 0;
        }

        double parsed = ParseDouble(raw);
        return parsed > 0 ? parsed : 0;
    }

    private static int NormalizeRotation(double rawDegrees)
    {
        if (double.IsNaN(rawDegrees) || double.IsInfinity(rawDegrees) || Math.Abs(rawDegrees) < 0.5)
            return 0;

        int rounded = (int)Math.Round(rawDegrees);
        int norm = ((rounded % 360) + 360) % 360;
        return norm switch
        {
            >= 45 and < 135 => 90,
            >= 135 and < 225 => 180,
            >= 225 and < 315 => 270,
            _ => 0
        };
    }
}
