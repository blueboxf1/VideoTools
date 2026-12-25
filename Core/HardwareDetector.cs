using System.Diagnostics;
using System.IO;

namespace VideoTools.Core;

public enum HardwareVendor
{
    Nvidia,
    Amd,
    Intel,
    Cpu
}

public sealed record HardwareAcceleratorInfo(
    HardwareVendor Vendor,
    string DisplayName,
    string ShortBadge,
    bool IsHardwareAccelerated,
    bool SupportsH264,
    bool SupportsHevc,
    bool SupportsAv1,
    string H264Encoder,
    string HevcEncoder,
    string? Av1Encoder)
{
    public static HardwareAcceleratorInfo CpuFallback { get; } = new(
        HardwareVendor.Cpu,
        "CPU (Yazılım Kodlama)",
        "CPU",
        false,
        true,
        true,
        true,
        "libx264",
        "libx265",
        "libsvtav1");
}

public sealed record HardwareDetectionResult(
    HardwareAcceleratorInfo Recommended,
    IReadOnlyList<HardwareAcceleratorInfo> AvailableAccelerators,
    string? FfmpegPath);

public static class HardwareDetector
{
    private const int ProbeTimeoutMs = 5000;

    public static string? ResolveToolPath(string executableName)
    {
        string baseDir = AppContext.BaseDirectory;
        string[] directCandidates =
        [
            Path.Combine(baseDir, "bin_tools", executableName),
            Path.Combine(baseDir, executableName)
        ];

        foreach (string candidate in directCandidates)
        {
            if (File.Exists(candidate))
                return candidate;
        }

        var dir = new DirectoryInfo(baseDir);
        for (int i = 0; i < 4 && dir.Parent is not null; i++)
        {
            dir = dir.Parent;
            string candidate = Path.Combine(dir.FullName, "bin_tools", executableName);
            if (File.Exists(candidate))
                return candidate;
        }

        return null;
    }

    public static async Task<HardwareDetectionResult> DetectAsync(CancellationToken cancellationToken = default)
    {
        string? ffmpegPath = ResolveToolPath("ffmpeg.exe");
        if (string.IsNullOrEmpty(ffmpegPath))
        {
            return new HardwareDetectionResult(
                HardwareAcceleratorInfo.CpuFallback,
                [HardwareAcceleratorInfo.CpuFallback],
                null);
        }

        Task<HardwareAcceleratorInfo?> nvencTask = ProbeVendorAsync(
            ffmpegPath,
            HardwareVendor.Nvidia,
            "NVIDIA NVENC",
            "NVENC",
            "h264_nvenc",
            "hevc_nvenc",
            "av1_nvenc",
            cancellationToken);

        Task<HardwareAcceleratorInfo?> amfTask = ProbeVendorAsync(
            ffmpegPath,
            HardwareVendor.Amd,
            "AMD AMF",
            "AMF",
            "h264_amf",
            "hevc_amf",
            "av1_amf",
            cancellationToken);

        Task<HardwareAcceleratorInfo?> qsvTask = ProbeVendorAsync(
            ffmpegPath,
            HardwareVendor.Intel,
            "Intel QSV",
            "QSV",
            "h264_qsv",
            "hevc_qsv",
            "av1_qsv",
            cancellationToken);

        HardwareAcceleratorInfo?[] results = await Task.WhenAll(nvencTask, amfTask, qsvTask);

        var available = new List<HardwareAcceleratorInfo>();
        foreach (HardwareAcceleratorInfo? info in results)
        {
            if (info is not null)
                available.Add(info);
        }

        available.Add(HardwareAcceleratorInfo.CpuFallback);

        HardwareAcceleratorInfo recommended = available[0];
        return new HardwareDetectionResult(recommended, available, ffmpegPath);
    }

    private static async Task<HardwareAcceleratorInfo?> ProbeVendorAsync(
        string ffmpegPath,
        HardwareVendor vendor,
        string displayName,
        string shortBadge,
        string h264Encoder,
        string hevcEncoder,
        string av1Encoder,
        CancellationToken cancellationToken)
    {
        bool supportsH264 = await TestEncoderSingleFrameAsync(ffmpegPath, h264Encoder, cancellationToken);
        if (!supportsH264)
            return null;

        Task<bool> hevcTask = TestEncoderSingleFrameAsync(ffmpegPath, hevcEncoder, cancellationToken);
        Task<bool> av1Task = TestEncoderSingleFrameAsync(ffmpegPath, av1Encoder, cancellationToken);
        bool[] codecResults = await Task.WhenAll(hevcTask, av1Task);

        bool supportsHevc = codecResults[0];
        bool supportsAv1 = codecResults[1];

        return new HardwareAcceleratorInfo(
            vendor,
            displayName,
            shortBadge,
            true,
            true,
            supportsHevc,
            supportsAv1,
            h264Encoder,
            supportsHevc ? hevcEncoder : "libx265",
            supportsAv1 ? av1Encoder : null);
    }

    private static async Task<bool> TestEncoderSingleFrameAsync(
        string ffmpegPath,
        string encoderName,
        CancellationToken cancellationToken)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(ProbeTimeoutMs);

        var startInfo = new ProcessStartInfo
        {
            FileName = ffmpegPath,
            Arguments = $"-hide_banner -loglevel error -f lavfi -i color=c=black:s=256x256:d=0.1:r=30 -frames:v 1 -pix_fmt nv12 -c:v {encoderName} -f null -",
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

            Task<string> stderrTask = process.StandardError.ReadToEndAsync(timeoutCts.Token);
            Task<string> stdoutTask = process.StandardOutput.ReadToEndAsync(timeoutCts.Token);

            await process.WaitForExitAsync(timeoutCts.Token);
            await Task.WhenAll(stderrTask, stdoutTask);

            return process.ExitCode == 0;
        }
        catch
        {
            if (process is not null)
            {
                try
                {
                    if (!process.HasExited)
                        process.Kill(entireProcessTree: true);
                }
                catch
                {
                    // Ignore process kill failures
                }
            }

            return false;
        }
        finally
        {
            process?.Dispose();
        }
    }
}
