using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json.Serialization;
using VideoTools.Core;

namespace VideoTools.Models;

public enum ContainerFormat
{
    Mp4,
    Mkv,
    WebM,
    Mov
}

public enum VideoCodecChoice
{
    H264,
    Hevc,
    Av1,
    Vp9
}

public enum VideoEncoderId
{
    Auto,
    NvencH264,
    NvencHevc,
    NvencAv1,
    AmfH264,
    AmfHevc,
    AmfAv1,
    QsvH264,
    QsvHevc,
    QsvAv1,
    X264,
    X265_8Bit,
    X265_10Bit,
    X265_12Bit,
    SvtAv1_8Bit,
    SvtAv1_10Bit,
    Vp9,
    ProRes,
    DnxHr,
    Ffv1
}

public enum RateControlMode
{
    ConstantQuality,
    AverageBitrate,
    TargetFileSize
}

public enum FrameRateMode
{
    SameAsSource,
    Cfr,
    Vfr
}

public enum EncodeSpeedTier
{
    Fast,
    Balanced,
    Quality
}

public enum AudioEncodeMode
{
    Copy,
    Aac192,
    Aac128,
    Opus128,
    Mute
}

public sealed record ResolvedEncoderInfo(
    string VideoEncoder,
    bool IsHardwareAccelerated,
    string DisplayLabel,
    VideoEncoderId EncoderId = VideoEncoderId.X264,
    string ShortBadge = "CPU");

public sealed record VideoEncoderDescriptor(
    VideoEncoderId Id,
    string FfmpegName,
    string DisplayName,
    string ShortCodecName,
    string GroupLabel,
    bool IsHardware,
    bool SupportsRateControl,
    bool SupportsMultiPass,
    bool SupportsTurboFirstPass,
    bool SupportsFastDecode,
    string QualityLabel,
    int QualityMin,
    int QualityMax,
    int QualityDefault,
    string PixelFormat,
    IReadOnlyList<string> Presets,
    int DefaultPresetIndex,
    IReadOnlyList<string> Tunes,
    IReadOnlyList<string> Profiles,
    IReadOnlyList<string> Levels)
{
    public bool SupportsPresets => Presets.Count > 0;
    public bool SupportsTunes => Tunes.Count > 0;
    public bool SupportsProfiles => Profiles.Count > 0;
    public bool SupportsLevels => Levels.Count > 0;
}

public static class VideoEncoderCatalog
{
    private static readonly string[] X264Presets = ["ultrafast", "superfast", "veryfast", "faster", "fast", "medium", "slow", "slower", "veryslow", "placebo"];
    private static readonly string[] X264Tunes = ["", "film", "animation", "grain", "stillimage", "fastdecode", "zerolatency"];
    private static readonly string[] X264Profiles = ["", "baseline", "main", "high"];
    private static readonly string[] H264Levels = ["", "3.0", "3.1", "4.0", "4.1", "4.2", "5.0", "5.1", "5.2", "6.0", "6.1", "6.2"];

    private static readonly string[] X265Tunes = ["", "psnr", "ssim", "grain", "zerolatency", "fastdecode", "animation"];
    private static readonly string[] Hevc8Profiles = ["", "main"];
    private static readonly string[] Hevc10Profiles = ["", "main10"];
    private static readonly string[] Hevc12Profiles = ["", "main12"];
    private static readonly string[] HevcLevels = ["", "3.0", "3.1", "4.0", "4.1", "5.0", "5.1", "5.2", "6.0", "6.1", "6.2"];

    private static readonly string[] NvencPresets = ["p1", "p2", "p3", "p4", "p5", "p6", "p7"];
    private static readonly string[] NvencTunes = ["", "hq", "ll", "ull", "lossless"];
    private static readonly string[] AmfPresets = ["speed", "balanced", "quality"];
    private static readonly string[] QsvPresets = ["veryfast", "faster", "fast", "medium", "slow", "slower", "veryslow"];

    private static readonly string[] SvtAv1Presets = ["12", "11", "10", "9", "8", "7", "6", "5", "4", "3", "2"];
    private static readonly string[] SvtAv1Tunes = ["", "vq", "psnr", "fastdecode"];
    private static readonly string[] Av1Levels = ["", "3.0", "3.1", "4.0", "4.1", "5.0", "5.1", "5.2", "5.3", "6.0", "6.1"];

    private static readonly string[] Vp9Presets = ["5", "4", "3", "2", "1", "0"];
    private static readonly string[] ProResProfiles = ["proxy", "lt", "standard", "hq", "4444"];
    private static readonly string[] DnxHrProfiles = ["dnxhr_lb", "dnxhr_sq", "dnxhr_hq", "dnxhr_hqx", "dnxhr_444"];
    private static readonly string[] Ffv1Levels = ["", "1", "3"];

    private static readonly Dictionary<VideoEncoderId, VideoEncoderDescriptor> Descriptors = new()
    {
        [VideoEncoderId.NvencH264] = new(
            VideoEncoderId.NvencH264, "h264_nvenc", "H.264 (NVIDIA NVENC)", "H.264", "GPU",
            true, true, false, false, false, "CQ", 14, 42, 22, "yuv420p",
            NvencPresets, 3, NvencTunes, X264Profiles, H264Levels),

        [VideoEncoderId.NvencHevc] = new(
            VideoEncoderId.NvencHevc, "hevc_nvenc", "H.265 / HEVC (NVIDIA NVENC)", "HEVC", "GPU",
            true, true, false, false, false, "CQ", 14, 42, 24, "yuv420p",
            NvencPresets, 3, NvencTunes, ["", "main", "main10"], HevcLevels),

        [VideoEncoderId.NvencAv1] = new(
            VideoEncoderId.NvencAv1, "av1_nvenc", "AV1 (NVIDIA NVENC)", "AV1", "GPU",
            true, true, false, false, false, "CQ", 16, 48, 26, "yuv420p",
            NvencPresets, 3, NvencTunes, ["", "main"], Av1Levels),

        [VideoEncoderId.AmfH264] = new(
            VideoEncoderId.AmfH264, "h264_amf", "H.264 (AMD AMF)", "H.264", "GPU",
            true, true, false, false, false, "QP", 14, 42, 22, "yuv420p",
            AmfPresets, 1, [], X264Profiles, H264Levels),

        [VideoEncoderId.AmfHevc] = new(
            VideoEncoderId.AmfHevc, "hevc_amf", "H.265 / HEVC (AMD AMF)", "HEVC", "GPU",
            true, true, false, false, false, "QP", 14, 42, 24, "yuv420p",
            AmfPresets, 1, [], Hevc8Profiles, HevcLevels),

        [VideoEncoderId.AmfAv1] = new(
            VideoEncoderId.AmfAv1, "av1_amf", "AV1 (AMD AMF)", "AV1", "GPU",
            true, true, false, false, false, "QP", 16, 48, 26, "yuv420p",
            AmfPresets, 1, [], ["", "main"], Av1Levels),

        [VideoEncoderId.QsvH264] = new(
            VideoEncoderId.QsvH264, "h264_qsv", "H.264 (Intel QSV)", "H.264", "GPU",
            true, true, false, false, false, "ICQ", 14, 42, 22, "nv12",
            QsvPresets, 3, [], X264Profiles, H264Levels),

        [VideoEncoderId.QsvHevc] = new(
            VideoEncoderId.QsvHevc, "hevc_qsv", "H.265 / HEVC (Intel QSV)", "HEVC", "GPU",
            true, true, false, false, false, "ICQ", 14, 42, 24, "nv12",
            QsvPresets, 3, [], ["", "main", "main10"], HevcLevels),

        [VideoEncoderId.QsvAv1] = new(
            VideoEncoderId.QsvAv1, "av1_qsv", "AV1 (Intel QSV)", "AV1", "GPU",
            true, true, false, false, false, "ICQ", 16, 48, 26, "nv12",
            QsvPresets, 3, [], ["", "main"], Av1Levels),

        [VideoEncoderId.X264] = new(
            VideoEncoderId.X264, "libx264", "H.264 (x264 CPU)", "H.264", "CPU",
            false, true, true, true, true, "RF", 12, 42, 22, "yuv420p",
            X264Presets, 5, X264Tunes, X264Profiles, H264Levels),

        [VideoEncoderId.X265_8Bit] = new(
            VideoEncoderId.X265_8Bit, "libx265", "H.265 (x265 8-bit CPU)", "HEVC 8-bit", "CPU",
            false, true, true, true, true, "RF", 14, 44, 24, "yuv420p",
            X264Presets, 5, X265Tunes, Hevc8Profiles, HevcLevels),

        [VideoEncoderId.X265_10Bit] = new(
            VideoEncoderId.X265_10Bit, "libx265", "H.265 (x265 10-bit CPU)", "HEVC 10-bit", "CPU",
            false, true, true, true, true, "RF", 14, 44, 24, "yuv420p10le",
            X264Presets, 5, X265Tunes, Hevc10Profiles, HevcLevels),

        [VideoEncoderId.X265_12Bit] = new(
            VideoEncoderId.X265_12Bit, "libx265", "H.265 (x265 12-bit CPU)", "HEVC 12-bit", "CPU",
            false, true, true, true, true, "RF", 14, 44, 24, "yuv420p12le",
            X264Presets, 5, X265Tunes, Hevc12Profiles, HevcLevels),

        [VideoEncoderId.SvtAv1_8Bit] = new(
            VideoEncoderId.SvtAv1_8Bit, "libsvtav1", "AV1 (SVT-AV1 8-bit CPU)", "AV1 8-bit", "CPU",
            false, true, true, false, false, "RF", 18, 55, 30, "yuv420p",
            SvtAv1Presets, 6, SvtAv1Tunes, [], Av1Levels),

        [VideoEncoderId.SvtAv1_10Bit] = new(
            VideoEncoderId.SvtAv1_10Bit, "libsvtav1", "AV1 (SVT-AV1 10-bit CPU)", "AV1 10-bit", "CPU",
            false, true, true, false, false, "RF", 18, 55, 30, "yuv420p10le",
            SvtAv1Presets, 6, SvtAv1Tunes, [], Av1Levels),

        [VideoEncoderId.Vp9] = new(
            VideoEncoderId.Vp9, "libvpx-vp9", "VP9 (libvpx CPU)", "VP9", "CPU",
            false, true, true, false, false, "RF", 15, 50, 30, "yuv420p",
            Vp9Presets, 3, [], [], []),

        [VideoEncoderId.ProRes] = new(
            VideoEncoderId.ProRes, "prores_ks", "Apple ProRes (prores_ks)", "ProRes", "CPU",
            false, false, false, false, false, "Profil", 0, 4, 3, "yuv422p10le",
            ProResProfiles, 3, [], ProResProfiles, []),

        [VideoEncoderId.DnxHr] = new(
            VideoEncoderId.DnxHr, "dnxhd", "Avid DNxHR (dnxhd)", "DNxHR", "CPU",
            false, false, false, false, false, "Profil", 0, 4, 2, "yuv422p",
            DnxHrProfiles, 2, [], DnxHrProfiles, []),

        [VideoEncoderId.Ffv1] = new(
            VideoEncoderId.Ffv1, "ffv1", "FFV1 (Kayıpsız Arşiv)", "FFV1", "CPU",
            false, false, false, false, false, "Seviye", 1, 3, 3, "yuv420p",
            ["Hızlı (v3)", "Standart (v3)", "Yüksek Sıkıştırma (v3)"], 1, [], [], Ffv1Levels)
    };

    public static VideoEncoderDescriptor GetDescriptor(VideoEncoderId id)
        => Descriptors.TryGetValue(id, out VideoEncoderDescriptor? desc)
            ? desc
            : Descriptors[VideoEncoderId.X264];

    public static IReadOnlyList<VideoEncoderDescriptor> GetAvailableEncoders(
        HardwareDetectionResult? detection,
        ContainerFormat? container = null)
    {
        var list = new List<VideoEncoderDescriptor>();

        if (detection is not null)
        {
            foreach (HardwareAcceleratorInfo accel in detection.AvailableAccelerators)
            {
                if (!accel.IsHardwareAccelerated)
                    continue;

                switch (accel.Vendor)
                {
                    case HardwareVendor.Nvidia:
                        if (accel.SupportsH264) list.Add(GetDescriptor(VideoEncoderId.NvencH264));
                        if (accel.SupportsHevc) list.Add(GetDescriptor(VideoEncoderId.NvencHevc));
                        if (accel.SupportsAv1) list.Add(GetDescriptor(VideoEncoderId.NvencAv1));
                        break;

                    case HardwareVendor.Amd:
                        if (accel.SupportsH264) list.Add(GetDescriptor(VideoEncoderId.AmfH264));
                        if (accel.SupportsHevc) list.Add(GetDescriptor(VideoEncoderId.AmfHevc));
                        if (accel.SupportsAv1) list.Add(GetDescriptor(VideoEncoderId.AmfAv1));
                        break;

                    case HardwareVendor.Intel:
                        if (accel.SupportsH264) list.Add(GetDescriptor(VideoEncoderId.QsvH264));
                        if (accel.SupportsHevc) list.Add(GetDescriptor(VideoEncoderId.QsvHevc));
                        if (accel.SupportsAv1) list.Add(GetDescriptor(VideoEncoderId.QsvAv1));
                        break;
                }
            }
        }

        // Always include complete CPU encoder suite
        list.Add(GetDescriptor(VideoEncoderId.X264));
        list.Add(GetDescriptor(VideoEncoderId.X265_8Bit));
        list.Add(GetDescriptor(VideoEncoderId.X265_10Bit));
        list.Add(GetDescriptor(VideoEncoderId.X265_12Bit));
        list.Add(GetDescriptor(VideoEncoderId.SvtAv1_8Bit));
        list.Add(GetDescriptor(VideoEncoderId.SvtAv1_10Bit));
        list.Add(GetDescriptor(VideoEncoderId.Vp9));
        list.Add(GetDescriptor(VideoEncoderId.ProRes));
        list.Add(GetDescriptor(VideoEncoderId.DnxHr));
        list.Add(GetDescriptor(VideoEncoderId.Ffv1));

        if (container is ContainerFormat fmt)
        {
            return list.Where(e => IsEncoderCompatibleWithContainer(e.Id, fmt)).ToList();
        }

        return list;
    }

    public static bool IsEncoderCompatibleWithContainer(VideoEncoderId encoderId, ContainerFormat container)
    {
        return container switch
        {
            ContainerFormat.WebM => encoderId is
                VideoEncoderId.Vp9 or
                VideoEncoderId.SvtAv1_8Bit or
                VideoEncoderId.SvtAv1_10Bit or
                VideoEncoderId.NvencAv1 or
                VideoEncoderId.AmfAv1 or
                VideoEncoderId.QsvAv1,

            ContainerFormat.Mp4 => encoderId is not (VideoEncoderId.ProRes or VideoEncoderId.DnxHr or VideoEncoderId.Ffv1),

            ContainerFormat.Mov => encoderId is not (VideoEncoderId.Vp9 or VideoEncoderId.Ffv1),

            ContainerFormat.Mkv => true,

            _ => true
        };
    }

    public static VideoCodecChoice MapEncoderToLegacyCodec(VideoEncoderId id) => id switch
    {
        VideoEncoderId.NvencH264 or VideoEncoderId.AmfH264 or VideoEncoderId.QsvH264 or VideoEncoderId.X264 => VideoCodecChoice.H264,
        VideoEncoderId.NvencHevc or VideoEncoderId.AmfHevc or VideoEncoderId.QsvHevc or VideoEncoderId.X265_8Bit or VideoEncoderId.X265_10Bit or VideoEncoderId.X265_12Bit => VideoCodecChoice.Hevc,
        VideoEncoderId.NvencAv1 or VideoEncoderId.AmfAv1 or VideoEncoderId.QsvAv1 or VideoEncoderId.SvtAv1_8Bit or VideoEncoderId.SvtAv1_10Bit => VideoCodecChoice.Av1,
        VideoEncoderId.Vp9 => VideoCodecChoice.Vp9,
        _ => VideoCodecChoice.H264
    };
}

public static class PresetCategories
{
    public const string Custom = "Özel";
    public const string General = "General";
    public const string Hardware = "Hardware";
    public const string ProfessionalProxy = "Professional/Proxy";

    public static IReadOnlyList<string> AllOrdered { get; } =
    [
        Custom,
        General,
        Hardware,
        ProfessionalProxy
    ];
}

public sealed class EncodePreset
{
    public const string DefaultCustomPresetId = "custom-starter-mkv-toplu";

    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = "Özel Profil";
    public string Category { get; set; } = PresetCategories.Custom;
    public string Description { get; set; } = string.Empty;
    public bool IsBuiltIn { get; set; }

    [JsonIgnore]
    public bool IsDefault { get; set; }

    public ContainerFormat Container { get; set; } = ContainerFormat.Mp4;
    public bool PassthruMetadata { get; set; } = true;
    public bool IncludeChapters { get; set; } = true;

    public VideoCodecChoice VideoCodec { get; set; } = VideoCodecChoice.H264;
    public VideoEncoderId VideoEncoder { get; set; } = VideoEncoderId.Auto;
    public RateControlMode RateControl { get; set; } = RateControlMode.ConstantQuality;
    public EncodeSpeedTier SpeedTier { get; set; } = EncodeSpeedTier.Balanced;
    public AudioEncodeMode AudioMode { get; set; } = AudioEncodeMode.Aac192;
    public AudioAutoSelectionRules AudioRules { get; set; } = new();

    /// <summary>
    /// CQ / CRF value (lower = higher quality, typical 14..36).
    /// </summary>
    public int QualityValue { get; set; } = 23;

    /// <summary>
    /// Target average video bitrate in kbps when RateControl == AverageBitrate.
    /// </summary>
    public int AverageBitrateKbps { get; set; } = 4000;

    /// <summary>
    /// Target output file size in MiB when RateControl == TargetFileSize.
    /// </summary>
    public double TargetSizeMb { get; set; } = 25.0;

    /// <summary>
    /// Enable 2-pass encoding for bitrate/target-size modes when encoder supports it.
    /// </summary>
    public bool MultiPass { get; set; }

    /// <summary>
    /// Faster first pass analysis for 2-pass encoding.
    /// </summary>
    public bool TurboFirstPass { get; set; } = true;

    /// <summary>
    /// Target output FPS. 0 keeps source framerate.
    /// </summary>
    public double TargetFps { get; set; }

    public FrameRateMode FpsMode { get; set; } = FrameRateMode.SameAsSource;
    public ColorRangeMode ColorRange { get; set; } = ColorRangeMode.Auto;

    /// <summary>
    /// Explicit encoder preset slider index. -1 maps automatically from SpeedTier.
    /// </summary>
    public int EncoderPresetIndex { get; set; } = -1;

    public string EncoderTune { get; set; } = string.Empty;
    public bool FastDecode { get; set; }
    public string EncoderProfile { get; set; } = string.Empty;
    public string EncoderLevel { get; set; } = string.Empty;
    public string AdvancedVideoArgs { get; set; } = string.Empty;

    /// <summary>
    /// Optional target width limit (0 = auto / unlimited).
    /// </summary>
    public int TargetWidth { get; set; } = 0;

    /// <summary>
    /// Target vertical height limit (e.g. 1080, 720). 0 keeps source resolution.
    /// </summary>
    public int TargetHeight { get; set; } = 0;

    /// <summary>
    /// Maintain aspect ratio within resolution limit automatically.
    /// </summary>
    public bool OptimalSize { get; set; } = true;

    /// <summary>
    /// Allow scaling smaller source videos up to the target resolution limit.
    /// </summary>
    public bool AllowUpscaling { get; set; }

    /// <summary>
    /// Prefer GPU hardware encoder when supported by detected hardware (used when VideoEncoder == Auto).
    /// </summary>
    public bool PreferHardware { get; set; } = true;

    [JsonIgnore]
    public string FileExtension => Container switch
    {
        ContainerFormat.Mp4 => ".mp4",
        ContainerFormat.Mkv => ".mkv",
        ContainerFormat.WebM => ".webm",
        ContainerFormat.Mov => ".mov",
        _ => ".mp4"
    };

    [JsonIgnore]
    public string ContainerDisplayName => Container switch
    {
        ContainerFormat.Mp4 => "MP4",
        ContainerFormat.Mkv => "MKV",
        ContainerFormat.WebM => "WebM",
        ContainerFormat.Mov => "MOV",
        _ => "MP4"
    };

    [JsonIgnore]
    public string CodecDisplayName
    {
        get
        {
            if (VideoEncoder != VideoEncoderId.Auto)
                return VideoEncoderCatalog.GetDescriptor(VideoEncoder).ShortCodecName;

            return VideoCodec switch
            {
                VideoCodecChoice.H264 => "H.264",
                VideoCodecChoice.Hevc => "HEVC",
                VideoCodecChoice.Av1 => "AV1",
                VideoCodecChoice.Vp9 => "VP9",
                _ => "H.264"
            };
        }
    }

    [JsonIgnore]
    public string DisplayWithCategory => IsDefault
        ? $"★ [{Category}] {Name}"
        : $"[{Category}] {Name}";

    [JsonIgnore]
    public string QuickSpecsLine
    {
        get
        {
            string rc = RateControl switch
            {
                RateControlMode.ConstantQuality => $"RF {QualityValue}",
                RateControlMode.AverageBitrate => $"{AverageBitrateKbps} kbps",
                RateControlMode.TargetFileSize => $"{TargetSizeMb:0.#} MB",
                _ => $"RF {QualityValue}"
            };

            string res = TargetWidth > 0 && TargetHeight > 0
                ? $"{TargetWidth}×{TargetHeight}"
                : TargetHeight > 0
                    ? $"{TargetHeight}p"
                    : "Kaynak";

            bool isHw = VideoEncoder != VideoEncoderId.Auto
                ? VideoEncoderCatalog.GetDescriptor(VideoEncoder).IsHardware
                : PreferHardware;
            string hw = isHw ? "GPU" : "CPU";
            return $"{ContainerDisplayName} • {CodecDisplayName} • {rc} • {res} • {hw}";
        }
    }

    public EncodePreset Clone() => new()
    {
        Id = Id,
        Name = Name,
        Category = Category,
        Description = Description,
        IsBuiltIn = IsBuiltIn,
        IsDefault = IsDefault,
        Container = Container,
        PassthruMetadata = PassthruMetadata,
        IncludeChapters = IncludeChapters,
        VideoCodec = VideoCodec,
        VideoEncoder = VideoEncoder,
        RateControl = RateControl,
        SpeedTier = SpeedTier,
        AudioMode = AudioMode,
        AudioRules = (AudioRules ?? new AudioAutoSelectionRules()).Clone(),
        QualityValue = QualityValue,
        AverageBitrateKbps = AverageBitrateKbps,
        TargetSizeMb = TargetSizeMb,
        MultiPass = MultiPass,
        TurboFirstPass = TurboFirstPass,
        TargetFps = TargetFps,
        FpsMode = FpsMode,
        ColorRange = ColorRange,
        EncoderPresetIndex = EncoderPresetIndex,
        EncoderTune = EncoderTune,
        FastDecode = FastDecode,
        EncoderProfile = EncoderProfile,
        EncoderLevel = EncoderLevel,
        AdvancedVideoArgs = AdvancedVideoArgs,
        TargetWidth = TargetWidth,
        TargetHeight = TargetHeight,
        OptimalSize = OptimalSize,
        AllowUpscaling = AllowUpscaling,
        PreferHardware = PreferHardware
    };

    public void CopySettingsFrom(EncodePreset source)
    {
        Name = source.Name;
        Category = source.Category;
        Description = source.Description;
        Container = source.Container;
        PassthruMetadata = source.PassthruMetadata;
        IncludeChapters = source.IncludeChapters;
        VideoCodec = source.VideoCodec;
        VideoEncoder = source.VideoEncoder;
        RateControl = source.RateControl;
        SpeedTier = source.SpeedTier;
        AudioMode = source.AudioMode;
        AudioRules = (source.AudioRules ?? new AudioAutoSelectionRules()).Clone();
        QualityValue = source.QualityValue;
        AverageBitrateKbps = source.AverageBitrateKbps;
        TargetSizeMb = source.TargetSizeMb;
        MultiPass = source.MultiPass;
        TurboFirstPass = source.TurboFirstPass;
        TargetFps = source.TargetFps;
        FpsMode = source.FpsMode;
        ColorRange = source.ColorRange;
        EncoderPresetIndex = source.EncoderPresetIndex;
        EncoderTune = source.EncoderTune;
        FastDecode = source.FastDecode;
        EncoderProfile = source.EncoderProfile;
        EncoderLevel = source.EncoderLevel;
        AdvancedVideoArgs = source.AdvancedVideoArgs;
        TargetWidth = source.TargetWidth;
        TargetHeight = source.TargetHeight;
        OptimalSize = source.OptimalSize;
        AllowUpscaling = source.AllowUpscaling;
        PreferHardware = source.PreferHardware;
    }

    public VideoEncoderId ResolveEffectiveEncoderId(HardwareAcceleratorInfo? hardware)
    {
        if (VideoEncoder != VideoEncoderId.Auto)
        {
            if (VideoEncoderCatalog.IsEncoderCompatibleWithContainer(VideoEncoder, Container))
                return VideoEncoder;

            // Container incompatibility fallback
            return Container switch
            {
                ContainerFormat.WebM => VideoEncoderId.Vp9,
                _ => VideoEncoderId.X264
            };
        }

        VideoCodecChoice effectiveCodec = GetEffectiveCodecForContainer();
        bool useGpu = PreferHardware && hardware is not null && hardware.IsHardwareAccelerated;

        if (useGpu && hardware is not null)
        {
            switch (hardware.Vendor)
            {
                case HardwareVendor.Nvidia:
                    if (effectiveCodec == VideoCodecChoice.H264 && hardware.SupportsH264) return VideoEncoderId.NvencH264;
                    if (effectiveCodec == VideoCodecChoice.Hevc && hardware.SupportsHevc) return VideoEncoderId.NvencHevc;
                    if (effectiveCodec == VideoCodecChoice.Av1 && hardware.SupportsAv1) return VideoEncoderId.NvencAv1;
                    break;

                case HardwareVendor.Amd:
                    if (effectiveCodec == VideoCodecChoice.H264 && hardware.SupportsH264) return VideoEncoderId.AmfH264;
                    if (effectiveCodec == VideoCodecChoice.Hevc && hardware.SupportsHevc) return VideoEncoderId.AmfHevc;
                    if (effectiveCodec == VideoCodecChoice.Av1 && hardware.SupportsAv1) return VideoEncoderId.AmfAv1;
                    break;

                case HardwareVendor.Intel:
                    if (effectiveCodec == VideoCodecChoice.H264 && hardware.SupportsH264) return VideoEncoderId.QsvH264;
                    if (effectiveCodec == VideoCodecChoice.Hevc && hardware.SupportsHevc) return VideoEncoderId.QsvHevc;
                    if (effectiveCodec == VideoCodecChoice.Av1 && hardware.SupportsAv1) return VideoEncoderId.QsvAv1;
                    break;
            }
        }

        return effectiveCodec switch
        {
            VideoCodecChoice.H264 => VideoEncoderId.X264,
            VideoCodecChoice.Hevc => VideoEncoderId.X265_8Bit,
            VideoCodecChoice.Av1 => VideoEncoderId.SvtAv1_8Bit,
            VideoCodecChoice.Vp9 => VideoEncoderId.Vp9,
            _ => VideoEncoderId.X264
        };
    }

    public ResolvedEncoderInfo ResolveEncoder(HardwareAcceleratorInfo? hardware)
    {
        VideoEncoderId encId = ResolveEffectiveEncoderId(hardware);
        VideoEncoderDescriptor desc = VideoEncoderCatalog.GetDescriptor(encId);

        if (desc.IsHardware)
        {
            string badge = encId switch
            {
                VideoEncoderId.NvencH264 or VideoEncoderId.NvencHevc or VideoEncoderId.NvencAv1 => "NVENC",
                VideoEncoderId.AmfH264 or VideoEncoderId.AmfHevc or VideoEncoderId.AmfAv1 => "AMF",
                VideoEncoderId.QsvH264 or VideoEncoderId.QsvHevc or VideoEncoderId.QsvAv1 => "QSV",
                _ => hardware?.ShortBadge ?? "GPU"
            };
            return new ResolvedEncoderInfo(desc.FfmpegName, true, $"{desc.FfmpegName} ({badge})", encId, badge);
        }

        return new ResolvedEncoderInfo(desc.FfmpegName, false, $"{desc.FfmpegName} (CPU)", encId, "CPU");
    }

    public int ResolvePresetIndex(VideoEncoderDescriptor desc)
    {
        if (!desc.SupportsPresets)
            return 0;

        if (EncoderPresetIndex >= 0 && EncoderPresetIndex < desc.Presets.Count)
            return EncoderPresetIndex;

        int max = desc.Presets.Count - 1;
        return SpeedTier switch
        {
            EncodeSpeedTier.Fast => Math.Clamp((int)Math.Round(max * 0.2), 0, max),
            EncodeSpeedTier.Quality => Math.Clamp((int)Math.Round(max * 0.78), 0, max),
            _ => Math.Clamp(desc.DefaultPresetIndex, 0, max)
        };
    }

    public bool ShouldUseTwoPass(HardwareAcceleratorInfo? hardware)
    {
        if (!MultiPass)
            return false;

        if (RateControl is not (RateControlMode.AverageBitrate or RateControlMode.TargetFileSize))
            return false;

        VideoEncoderId encId = ResolveEffectiveEncoderId(hardware);
        return VideoEncoderCatalog.GetDescriptor(encId).SupportsMultiPass;
    }

    public VideoCodecChoice GetEffectiveCodecForContainer()
    {
        if (Container == ContainerFormat.WebM &&
            VideoCodec is not (VideoCodecChoice.Vp9 or VideoCodecChoice.Av1))
        {
            return VideoCodecChoice.Vp9;
        }

        if (Container == ContainerFormat.Mov && VideoCodec == VideoCodecChoice.Vp9)
        {
            return VideoCodecChoice.H264;
        }

        return VideoCodec;
    }

    public AudioEncodeMode GetEffectiveAudioMode()
    {
        if (Container == ContainerFormat.WebM && AudioMode is AudioEncodeMode.Aac192 or AudioEncodeMode.Aac128 or AudioEncodeMode.Copy)
            return AudioEncodeMode.Opus128;

        if (Container == ContainerFormat.Mov && AudioMode == AudioEncodeMode.Opus128)
            return AudioEncodeMode.Aac192;

        return AudioMode;
    }

    public int ComputeTargetVideoBitrateKbps(double durationSeconds, AudioStreamOptions? audioOptions = null)
    {
        if (RateControl == RateControlMode.AverageBitrate)
            return Math.Clamp(AverageBitrateKbps, 100, 250000);

        if (durationSeconds <= 0.1)
            return 2500;

        int audioKbps;
        if (audioOptions?.RemoveAllAudio == true)
        {
            audioKbps = 0;
        }
        else if (audioOptions is { HasMultiTrackConfigs: true })
        {
            audioKbps = 0;
            foreach (AudioTrackEncodeConfig tr in audioOptions.TrackConfigs)
            {
                AudioCodecDescriptor d = AudioCodecCatalog.GetDescriptor(tr.Codec);
                audioKbps += d.SupportsBitrate
                    ? (tr.BitrateKbps > 0 ? tr.BitrateKbps : d.DefaultBitrateKbps)
                    : (d.IsLossless ? 512 : 192);
            }
        }
        else
        {
            audioKbps = GetEffectiveAudioMode() switch
            {
                AudioEncodeMode.Mute => 0,
                AudioEncodeMode.Aac192 => 192,
                AudioEncodeMode.Aac128 => 128,
                AudioEncodeMode.Opus128 => 128,
                AudioEncodeMode.Copy => 160,
                _ => 128
            };
        }

        double targetBytes = Math.Max(1.0, TargetSizeMb) * 1024.0 * 1024.0 * 0.97;
        double totalKbps = targetBytes * 8.0 / durationSeconds / 1000.0;
        return Math.Max(150, (int)Math.Floor(totalKbps - audioKbps));
    }

    public string BuildSummaryText(
        HardwareAcceleratorInfo? hardware,
        VideoTransformOptions? videoTransform = null,
        AudioStreamOptions? audioOptions = null,
        ChapterOptions? chapterOptions = null)
    {
        ResolvedEncoderInfo resolved = ResolveEncoder(hardware);
        VideoEncoderDescriptor desc = VideoEncoderCatalog.GetDescriptor(resolved.EncoderId);

        string rateText = !desc.SupportsRateControl
            ? (desc.SupportsPresets ? desc.Presets[ResolvePresetIndex(desc)] : desc.ShortCodecName)
            : RateControl switch
            {
                RateControlMode.ConstantQuality => $"{desc.QualityLabel} {QualityValue}",
                RateControlMode.AverageBitrate => $"{AverageBitrateKbps}k" + (ShouldUseTwoPass(hardware) ? " 2P" : string.Empty),
                RateControlMode.TargetFileSize => $"{TargetSizeMb:0.#} MB" + (ShouldUseTwoPass(hardware) ? " 2P" : string.Empty),
                _ => $"RF {QualityValue}"
            };

        string scaleText = TargetWidth > 0 && TargetHeight > 0
            ? $" • {TargetWidth}×{TargetHeight}"
            : TargetHeight > 0
                ? $" • {TargetHeight}p"
                : string.Empty;

        string fpsText = TargetFps > 0
            ? $" • {TargetFps:0.##}fps"
            : string.Empty;

        string hwTag = resolved.IsHardwareAccelerated
            ? (resolved.EncoderId switch
            {
                VideoEncoderId.NvencH264 or VideoEncoderId.NvencHevc or VideoEncoderId.NvencAv1 => "NVENC",
                VideoEncoderId.AmfH264 or VideoEncoderId.AmfHevc or VideoEncoderId.AmfAv1 => "AMF",
                VideoEncoderId.QsvH264 or VideoEncoderId.QsvHevc or VideoEncoderId.QsvAv1 => "QSV",
                _ => hardware?.ShortBadge ?? "GPU"
            })
            : "CPU";

        string transformTag = videoTransform is { HasAnyTransform: true }
            ? $" • {videoTransform.BuildSummaryText()}"
            : string.Empty;
        string audioTag = audioOptions is { HasCustomizations: true }
            ? $" • {audioOptions.BuildSummaryTag()}"
            : string.Empty;
        string chapterTag = chapterOptions is { ShouldWriteCustomMetadata: true }
            ? $" • {chapterOptions.Chapters.Count} Bölüm"
            : (chapterOptions is { IncludeChapters: false } ? " • Bölümsüz" : string.Empty);

        return $"{ContainerDisplayName} • {desc.ShortCodecName} ({hwTag}) • {rateText}{scaleText}{fpsText}{transformTag}{audioTag}{chapterTag}";
    }

    public string BuildFfmpegArguments(
        string inputFilePath,
        string outputFilePath,
        HardwareAcceleratorInfo? hardware,
        double durationSeconds,
        CutSegment? trimSegment = null,
        VideoTransformOptions? videoTransform = null,
        AudioStreamOptions? audioOptions = null,
        int sourceWidth = 0,
        int sourceHeight = 0,
        ChapterOptions? chapterOptions = null,
        string? chapterMetadataFilePath = null,
        double sourceFps = 0)
    {
        return BuildFfmpegArgumentsInternal(
            inputFilePath,
            outputFilePath,
            hardware,
            durationSeconds,
            trimSegment,
            videoTransform,
            audioOptions,
            sourceWidth,
            sourceHeight,
            chapterOptions,
            chapterMetadataFilePath,
            passNumber: 0,
            passLogPrefix: null,
            sourceFps: sourceFps);
    }

    public (string Pass1Args, string Pass2Args) BuildTwoPassFfmpegArguments(
        string inputFilePath,
        string outputFilePath,
        string passLogPrefix,
        HardwareAcceleratorInfo? hardware,
        double durationSeconds,
        CutSegment? trimSegment = null,
        VideoTransformOptions? videoTransform = null,
        AudioStreamOptions? audioOptions = null,
        int sourceWidth = 0,
        int sourceHeight = 0,
        ChapterOptions? chapterOptions = null,
        string? chapterMetadataFilePath = null,
        double sourceFps = 0)
    {
        string pass1 = BuildFfmpegArgumentsInternal(
            inputFilePath,
            outputFilePath,
            hardware,
            durationSeconds,
            trimSegment,
            videoTransform,
            audioOptions,
            sourceWidth,
            sourceHeight,
            chapterOptions,
            chapterMetadataFilePath: null,
            passNumber: 1,
            passLogPrefix: passLogPrefix,
            sourceFps: sourceFps);

        string pass2 = BuildFfmpegArgumentsInternal(
            inputFilePath,
            outputFilePath,
            hardware,
            durationSeconds,
            trimSegment,
            videoTransform,
            audioOptions,
            sourceWidth,
            sourceHeight,
            chapterOptions,
            chapterMetadataFilePath,
            passNumber: 2,
            passLogPrefix: passLogPrefix,
            sourceFps: sourceFps);

        return (pass1, pass2);
    }

    private string BuildFfmpegArgumentsInternal(
        string inputFilePath,
        string outputFilePath,
        HardwareAcceleratorInfo? hardware,
        double durationSeconds,
        CutSegment? trimSegment,
        VideoTransformOptions? videoTransform,
        AudioStreamOptions? audioOptions,
        int sourceWidth,
        int sourceHeight,
        ChapterOptions? chapterOptions,
        string? chapterMetadataFilePath,
        int passNumber,
        string? passLogPrefix,
        double sourceFps = 0)
    {
        bool isPass1 = passNumber == 1;
        var sb = new StringBuilder();

        bool hasTrim = trimSegment is not null && trimSegment.DurationSeconds > 0.05;
        if (hasTrim)
        {
            string startStr = trimSegment!.StartSeconds.ToString("0.###", CultureInfo.InvariantCulture);
            sb.Append($"-ss {startStr} ");
        }

        sb.Append($"-i \"{inputFilePath}\" ");

        int nextInputIndex = 1;
        bool useMultiTrack = !isPass1 &&
                             audioOptions is { RemoveAllAudio: false, HasMultiTrackConfigs: true };

        var externalInputIndexMap = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        bool hasAnyExternalAudio = false;

        if (useMultiTrack)
        {
            foreach (AudioTrackEncodeConfig tr in audioOptions!.TrackConfigs)
            {
                if (tr.IsExternalTrack && !externalInputIndexMap.ContainsKey(tr.ExternalAudioPath!))
                {
                    externalInputIndexMap[tr.ExternalAudioPath!] = nextInputIndex++;
                    sb.Append($"-i \"{tr.ExternalAudioPath}\" ");
                    hasAnyExternalAudio = true;
                }
            }
        }
        else if (!isPass1 && audioOptions is { RemoveAllAudio: false, HasExternalAudio: true })
        {
            externalInputIndexMap[audioOptions.ExternalAudioPath!] = nextInputIndex++;
            sb.Append($"-i \"{audioOptions.ExternalAudioPath}\" ");
            hasAnyExternalAudio = true;
        }

        int chapterInputIndex = -1;
        bool includeChapters = chapterOptions?.IncludeChapters ?? IncludeChapters;
        if (!isPass1 && includeChapters &&
            !string.IsNullOrWhiteSpace(chapterMetadataFilePath) &&
            File.Exists(chapterMetadataFilePath))
        {
            chapterInputIndex = nextInputIndex++;
            sb.Append($"-f ffmetadata -i \"{chapterMetadataFilePath}\" ");
        }

        if (hasTrim)
        {
            string durStr = trimSegment!.DurationSeconds.ToString("0.###", CultureInfo.InvariantCulture);
            sb.Append($"-t {durStr} ");
            durationSeconds = trimSegment.DurationSeconds;
        }
        else if (hasAnyExternalAudio && durationSeconds > 0.1)
        {
            string durStr = durationSeconds.ToString("0.###", CultureInfo.InvariantCulture);
            sb.Append($"-t {durStr} ");
        }

        sb.Append("-map 0:v:0 ");

        bool muteAudio = isPass1 ||
                         audioOptions?.RemoveAllAudio == true ||
                         (!useMultiTrack && GetEffectiveAudioMode() == AudioEncodeMode.Mute);

        bool includeAudio = false;
        if (!muteAudio)
        {
            if (useMultiTrack)
            {
                foreach (AudioTrackEncodeConfig tr in audioOptions!.TrackConfigs)
                {
                    if (tr.IsExternalTrack && externalInputIndexMap.TryGetValue(tr.ExternalAudioPath!, out int extIdx))
                        sb.Append($"-map {extIdx}:a:0 ");
                    else
                        sb.Append($"-map 0:a:{Math.Max(0, tr.SourceStreamRelativeIndex)}? ");
                }

                includeAudio = audioOptions.TrackConfigs.Count > 0;
            }
            else if (hasAnyExternalAudio && audioOptions?.ExternalAudioPath is not null)
            {
                if (audioOptions.ExternalMode == ExternalAudioMode.AddAsExtraTrack)
                {
                    AppendInternalAudioMaps(sb, audioOptions);
                }

                int extIdx = externalInputIndexMap[audioOptions.ExternalAudioPath];
                sb.Append($"-map {extIdx}:a:0 ");
                includeAudio = true;
            }
            else if (audioOptions is { HasExplicitTrackSelection: true })
            {
                if (audioOptions.SelectedAudioStreamIndices.Count > 0)
                {
                    AppendInternalAudioMaps(sb, audioOptions);
                    includeAudio = true;
                }
            }
            else
            {
                sb.Append("-map 0:a:0? ");
                includeAudio = true;
            }
        }

        if (!isPass1)
        {
            sb.Append(PassthruMetadata ? "-map_metadata 0 " : "-map_metadata -1 ");

            if (!includeChapters)
                sb.Append("-map_chapters -1 ");
            else if (chapterInputIndex >= 0)
                sb.Append($"-map_chapters {chapterInputIndex} ");
            else
                sb.Append("-map_chapters 0 ");
        }

        VideoTransformOptions effectiveTransform = videoTransform ?? new VideoTransformOptions();
        string? vf = effectiveTransform.BuildFfmpegVideoFilter(
            sourceWidth,
            sourceHeight,
            TargetWidth,
            TargetHeight,
            OptimalSize,
            AllowUpscaling,
            ColorRange);

        if (!string.IsNullOrEmpty(vf))
        {
            sb.Append($"-vf \"{vf}\" ");
        }

        if (TargetFps > 0.1)
        {
            sb.Append($"-r {TargetFps.ToString("0.###", CultureInfo.InvariantCulture)} ");
        }

        switch (FpsMode)
        {
            case FrameRateMode.Cfr:
                sb.Append("-fps_mode cfr ");
                break;
            case FrameRateMode.Vfr:
                sb.Append("-fps_mode vfr ");
                break;
            case FrameRateMode.SameAsSource:
                if (TargetFps <= 0.1)
                    sb.Append("-fps_mode passthrough ");
                break;
        }

        if (ColorRange == ColorRangeMode.Limited)
        {
            sb.Append("-color_range tv ");
        }
        else if (ColorRange == ColorRangeMode.Full)
        {
            sb.Append("-color_range pc ");
        }

        if (useMultiTrack && includeAudio)
        {
            AppendVideoOnlyEncodingArguments(sb, hardware, durationSeconds, audioOptions, passNumber, passLogPrefix, sourceFps);
            AppendMultiTrackAudioArguments(sb, audioOptions!);
        }
        else
        {
            string? af = includeAudio ? audioOptions?.BuildVolumeFilter() : null;
            if (!string.IsNullOrEmpty(af))
            {
                sb.Append($"-af \"{af}\" ");
            }

            bool allowAudioCopy = string.IsNullOrEmpty(af) && !hasAnyExternalAudio;
            AppendOutputEncodingArguments(
                sb,
                hardware,
                durationSeconds,
                includeAudio,
                allowAudioCopy,
                passNumber,
                passLogPrefix,
                sourceFps);
        }

        if (passNumber != 1 && Container is ContainerFormat.Mp4 or ContainerFormat.Mov && useMultiTrack && includeAudio)
        {
            sb.Append("-movflags +faststart ");
        }

        if (isPass1)
        {
            sb.Append("-f null NUL");
        }
        else
        {
            sb.Append($"\"{outputFilePath}\"");
        }

        return sb.ToString();
    }

    private void AppendVideoOnlyEncodingArguments(
        StringBuilder sb,
        HardwareAcceleratorInfo? hardware,
        double durationSeconds,
        AudioStreamOptions? audioOptions,
        int passNumber,
        string? passLogPrefix,
        double sourceFps = 0)
    {
        ResolvedEncoderInfo resolved = ResolveEncoder(hardware);
        VideoEncoderDescriptor desc = VideoEncoderCatalog.GetDescriptor(resolved.EncoderId);
        int targetBitrateKbps = ComputeTargetVideoBitrateKbps(durationSeconds, audioOptions);
        int q = Math.Clamp(QualityValue, desc.QualityMin, desc.QualityMax);

        AppendVideoEncoderArgs(sb, desc, q, targetBitrateKbps, passNumber, passLogPrefix, sourceFps);

        if (!string.IsNullOrWhiteSpace(AdvancedVideoArgs))
        {
            sb.Append(AdvancedVideoArgs.Trim()).Append(' ');
        }
    }

    private void AppendMultiTrackAudioArguments(StringBuilder sb, AudioStreamOptions audioOptions)
    {
        AudioAutoSelectionRules rules = AudioRules ?? new AudioAutoSelectionRules();
        string? globalVol = audioOptions.BuildVolumeFilter();

        for (int outIdx = 0; outIdx < audioOptions.TrackConfigs.Count; outIdx++)
        {
            AudioTrackEncodeConfig track = audioOptions.TrackConfigs[outIdx];
            AudioCodecDescriptor requestedDesc = AudioCodecCatalog.GetDescriptor(track.Codec);
            bool hasDsp = track.HasDspFilters || !string.IsNullOrEmpty(globalVol);

            bool useCopy = false;
            AudioCodecId effectiveCodec = track.Codec;
            int effectiveBitrate = track.BitrateKbps;
            AudioMixdownMode effectiveMixdown = track.Mixdown;
            int effectiveSampleRate = track.SampleRateHz;

            if (track.Codec == AudioCodecId.AutoPassthru)
            {
                if (!hasDsp && !track.IsExternalTrack &&
                    rules.IsSourceCodecAllowedForAutoPassthru(track.SourceCodecName, Container))
                {
                    useCopy = true;
                }
                else
                {
                    effectiveCodec = rules.ResolveSafeFallbackEncoder(Container);
                    AudioCodecDescriptor fbDesc = AudioCodecCatalog.GetDescriptor(effectiveCodec);
                    effectiveBitrate = rules.FallbackBitrateKbps > 0 ? rules.FallbackBitrateKbps : fbDesc.DefaultBitrateKbps;
                    if (effectiveMixdown == AudioMixdownMode.Auto)
                        effectiveMixdown = rules.FallbackMixdown;
                    if (effectiveSampleRate <= 0)
                        effectiveSampleRate = rules.FallbackSampleRateHz;
                }
            }
            else if (requestedDesc.IsPassthru)
            {
                bool compatible = AudioCodecCatalog.IsCodecCompatibleWithContainer(track.Codec, Container) &&
                                  (track.IsExternalTrack || AudioCodecCatalog.MatchesSourceCodec(track.Codec, track.SourceCodecName));
                if (!hasDsp && compatible)
                {
                    useCopy = true;
                }
                else
                {
                    effectiveCodec = rules.ResolveSafeFallbackEncoder(Container);
                    AudioCodecDescriptor fbDesc = AudioCodecCatalog.GetDescriptor(effectiveCodec);
                    effectiveBitrate = rules.FallbackBitrateKbps > 0 ? rules.FallbackBitrateKbps : fbDesc.DefaultBitrateKbps;
                    if (effectiveMixdown == AudioMixdownMode.Auto)
                        effectiveMixdown = rules.FallbackMixdown;
                    if (effectiveSampleRate <= 0)
                        effectiveSampleRate = rules.FallbackSampleRateHz;
                }
            }
            else if (!AudioCodecCatalog.IsCodecCompatibleWithContainer(track.Codec, Container))
            {
                effectiveCodec = rules.ResolveSafeFallbackEncoder(Container);
                AudioCodecDescriptor fbDesc = AudioCodecCatalog.GetDescriptor(effectiveCodec);
                if (effectiveBitrate <= 0)
                    effectiveBitrate = rules.FallbackBitrateKbps > 0 ? rules.FallbackBitrateKbps : fbDesc.DefaultBitrateKbps;
            }

            if (useCopy)
            {
                sb.Append($"-c:a:{outIdx} copy ");
            }
            else
            {
                AudioCodecDescriptor effDesc = AudioCodecCatalog.GetDescriptor(effectiveCodec);
                sb.Append($"-c:a:{outIdx} {effDesc.FfmpegEncoder} ");

                if (effDesc.RequiresStrictExperimental)
                    sb.Append("-strict -2 ");

                if (!string.IsNullOrEmpty(effDesc.SampleFormat))
                    sb.Append($"-sample_fmt:a:{outIdx} {effDesc.SampleFormat} ");

                if (effDesc.SupportsBitrate)
                {
                    int br = effectiveBitrate > 0 ? effectiveBitrate : effDesc.DefaultBitrateKbps;
                    if (br > 0)
                        sb.Append($"-b:a:{outIdx} {br}k ");
                }

                int ch = AudioCodecCatalog.GetMixdownChannelCount(effectiveMixdown);
                if (ch > 0)
                    sb.Append($"-ac:a:{outIdx} {ch} ");

                if (effectiveSampleRate > 0)
                    sb.Append($"-ar:a:{outIdx} {effectiveSampleRate} ");

                var afList = new List<string>(4);
                if (effectiveMixdown == AudioMixdownMode.DolbyProLogicII)
                    afList.Add("aresample=matrix_encoding=dplii");

                if (track.Drc >= 0.1)
                {
                    double ratio = Math.Clamp(1.0 + track.Drc * 1.25, 1.2, 8.0);
                    double thresholdDb = Math.Clamp(-14.0 - track.Drc * 3.5, -30.0, -10.0);
                    double makeup = Math.Clamp(1.0 + track.Drc * 0.6, 1.0, 4.0);
                    afList.Add(string.Format(
                        CultureInfo.InvariantCulture,
                        "acompressor=threshold={0:0.#}dB:ratio={1:0.##}:attack=20:release=250:makeup={2:0.##}",
                        thresholdDb,
                        ratio,
                        makeup));
                }

                if (Math.Abs(track.GainDb) >= 0.1)
                {
                    afList.Add(string.Format(CultureInfo.InvariantCulture, "volume={0:0.#}dB", track.GainDb));
                }

                if (!string.IsNullOrEmpty(globalVol))
                {
                    afList.Add(globalVol);
                }

                if (afList.Count > 0)
                {
                    sb.Append($"-filter:a:{outIdx} \"{string.Join(",", afList)}\" ");
                }
            }

            if (!string.IsNullOrWhiteSpace(track.TrackName))
            {
                string safeTitle = track.TrackName.Trim().Replace("\"", "\\\"");
                sb.Append($"-metadata:s:a:{outIdx} title=\"{safeTitle}\" ");
            }

            if (!string.IsNullOrWhiteSpace(track.SourceLanguage))
            {
                string safeLang = track.SourceLanguage.Trim().Replace("\"", string.Empty);
                sb.Append($"-metadata:s:a:{outIdx} language={safeLang} ");
            }
        }
    }

    private static void AppendInternalAudioMaps(StringBuilder sb, AudioStreamOptions audioOptions)
    {
        if (audioOptions.HasExplicitTrackSelection)
        {
            foreach (int idx in audioOptions.SelectedAudioStreamIndices.Where(i => i >= 0).Distinct().OrderBy(i => i))
            {
                sb.Append($"-map 0:a:{idx}? ");
            }
        }
        else
        {
            sb.Append("-map 0:a:0? ");
        }
    }

    public void AppendOutputEncodingArguments(
        StringBuilder sb,
        HardwareAcceleratorInfo? hardware,
        double durationSeconds,
        bool includeAudio,
        bool allowAudioCopy = true,
        int passNumber = 0,
        string? passLogPrefix = null,
        double sourceFps = 0)
    {
        ResolvedEncoderInfo resolved = ResolveEncoder(hardware);
        VideoEncoderDescriptor desc = VideoEncoderCatalog.GetDescriptor(resolved.EncoderId);
        int targetBitrateKbps = ComputeTargetVideoBitrateKbps(durationSeconds);
        int q = Math.Clamp(QualityValue, desc.QualityMin, desc.QualityMax);

        AppendVideoEncoderArgs(sb, desc, q, targetBitrateKbps, passNumber, passLogPrefix, sourceFps);

        if (!string.IsNullOrWhiteSpace(AdvancedVideoArgs))
        {
            sb.Append(AdvancedVideoArgs.Trim()).Append(' ');
        }

        if (!includeAudio)
        {
            sb.Append("-an ");
        }
        else
        {
            AudioEncodeMode effectiveAudio = GetEffectiveAudioMode();
            if (!allowAudioCopy && effectiveAudio == AudioEncodeMode.Copy)
            {
                effectiveAudio = Container == ContainerFormat.WebM
                    ? AudioEncodeMode.Opus128
                    : AudioEncodeMode.Aac192;
            }

            AppendAudioArgs(sb, effectiveAudio);
        }

        if (passNumber != 1 && Container is ContainerFormat.Mp4 or ContainerFormat.Mov)
        {
            sb.Append("-movflags +faststart ");
        }
    }

    private void AppendVideoEncoderArgs(
        StringBuilder sb,
        VideoEncoderDescriptor desc,
        int quality,
        int targetKbps,
        int passNumber,
        string? passLogPrefix,
        double sourceFps = 0)
    {
        sb.Append($"-c:v {desc.FfmpegName} ");

        int presetIdx = ResolvePresetIndex(desc);
        string presetToken = desc.SupportsPresets ? desc.Presets[presetIdx] : string.Empty;
        string tune = EncoderTune?.Trim() ?? string.Empty;
        string profile = EncoderProfile?.Trim() ?? string.Empty;
        string level = EncoderLevel?.Trim() ?? string.Empty;
        (int? minKeyint, int? maxKeyint) = ComputeDynamicKeyint(sourceFps);

        switch (desc.Id)
        {
            case VideoEncoderId.NvencH264:
            case VideoEncoderId.NvencHevc:
            case VideoEncoderId.NvencAv1:
                if (!string.IsNullOrEmpty(presetToken))
                    sb.Append($"-preset {presetToken} ");
                if (!string.IsNullOrEmpty(tune))
                    sb.Append($"-tune {tune} ");
                if (!string.IsNullOrEmpty(profile))
                    sb.Append($"-profile:v {profile} ");
                if (!string.IsNullOrEmpty(level))
                    sb.Append($"-level:v {level} ");

                if (RateControl == RateControlMode.ConstantQuality)
                {
                    sb.Append($"-rc vbr -cq {quality} -b:v 0 ");
                }
                else
                {
                    int maxRate = (int)(targetKbps * 1.35);
                    sb.Append($"-rc vbr -b:v {targetKbps}k -maxrate {maxRate}k -bufsize {targetKbps * 2}k ");
                }

                string nvencPixFmt = string.Equals(profile, "main10", StringComparison.OrdinalIgnoreCase)
                    ? "p010le"
                    : desc.PixelFormat;
                sb.Append($"-pix_fmt {nvencPixFmt} ");
                return;

            case VideoEncoderId.AmfH264:
            case VideoEncoderId.AmfHevc:
            case VideoEncoderId.AmfAv1:
                if (!string.IsNullOrEmpty(presetToken))
                    sb.Append($"-quality {presetToken} ");
                if (!string.IsNullOrEmpty(profile))
                    sb.Append($"-profile:v {profile} ");
                if (!string.IsNullOrEmpty(level))
                    sb.Append($"-level:v {level} ");

                if (RateControl == RateControlMode.ConstantQuality)
                {
                    sb.Append($"-rc cqp -qp_i {quality} -qp_p {quality} ");
                }
                else
                {
                    int maxRate = (int)(targetKbps * 1.35);
                    sb.Append($"-rc vbr_peak -b:v {targetKbps}k -maxrate {maxRate}k ");
                }

                sb.Append($"-pix_fmt {desc.PixelFormat} ");
                return;

            case VideoEncoderId.QsvH264:
            case VideoEncoderId.QsvHevc:
            case VideoEncoderId.QsvAv1:
                if (!string.IsNullOrEmpty(presetToken))
                    sb.Append($"-preset {presetToken} ");
                if (!string.IsNullOrEmpty(profile))
                    sb.Append($"-profile:v {profile} ");
                if (!string.IsNullOrEmpty(level))
                    sb.Append($"-level:v {level} ");

                if (RateControl == RateControlMode.ConstantQuality)
                {
                    sb.Append($"-global_quality {quality} ");
                }
                else
                {
                    int maxRate = (int)(targetKbps * 1.35);
                    sb.Append($"-b:v {targetKbps}k -maxrate {maxRate}k ");
                }

                sb.Append($"-pix_fmt {desc.PixelFormat} ");
                return;

            case VideoEncoderId.X264:
                if (!string.IsNullOrEmpty(presetToken))
                    sb.Append($"-preset {presetToken} ");

                string effectiveX264Tune = CombineTuneWithFastDecode(tune, FastDecode);
                if (!string.IsNullOrEmpty(effectiveX264Tune))
                    sb.Append($"-tune {effectiveX264Tune} ");

                if (!string.IsNullOrEmpty(profile))
                    sb.Append($"-profile:v {profile} ");
                if (!string.IsNullOrEmpty(level))
                    sb.Append($"-level:v {level} ");

                if (RateControl == RateControlMode.ConstantQuality)
                {
                    sb.Append($"-crf {quality} ");
                }
                else
                {
                    int maxRate = (int)(targetKbps * 1.35);
                    sb.Append($"-b:v {targetKbps}k -maxrate {maxRate}k -bufsize {targetKbps * 2}k ");
                    if (passNumber is 1 or 2 && !string.IsNullOrWhiteSpace(passLogPrefix))
                    {
                        sb.Append($"-pass {passNumber} -passlogfile \"{passLogPrefix}\" ");
                        if (passNumber == 1)
                            sb.Append(TurboFirstPass ? "-fastfirstpass 1 " : "-fastfirstpass 0 ");
                    }
                }

                if (minKeyint.HasValue && maxKeyint.HasValue)
                    sb.Append($"-g {maxKeyint.Value} -keyint_min {minKeyint.Value} ");

                sb.Append($"-pix_fmt {desc.PixelFormat} ");
                return;

            case VideoEncoderId.X265_8Bit:
            case VideoEncoderId.X265_10Bit:
            case VideoEncoderId.X265_12Bit:
                if (!string.IsNullOrEmpty(presetToken))
                    sb.Append($"-preset {presetToken} ");

                if (!string.IsNullOrEmpty(tune))
                    sb.Append($"-tune {tune} ");
                else if (FastDecode)
                    sb.Append("-tune fastdecode ");

                if (!string.IsNullOrEmpty(profile))
                    sb.Append($"-profile:v {profile} ");

                var x265Params = new List<string>();
                if (minKeyint.HasValue && maxKeyint.HasValue)
                {
                    x265Params.Add($"min-keyint={minKeyint.Value}");
                    x265Params.Add($"keyint={maxKeyint.Value}");
                }

                if (!string.IsNullOrEmpty(level))
                    x265Params.Add($"level-idc={level}");

                if (FastDecode && !string.IsNullOrEmpty(tune) && !tune.Equals("fastdecode", StringComparison.OrdinalIgnoreCase))
                {
                    x265Params.Add("no-deblock=1");
                    x265Params.Add("no-sao=1");
                    x265Params.Add("no-weightp=1");
                    x265Params.Add("no-weightb=1");
                }

                if (RateControl == RateControlMode.ConstantQuality)
                {
                    sb.Append($"-crf {quality} ");
                }
                else
                {
                    sb.Append($"-b:v {targetKbps}k ");
                    if (passNumber is 1 or 2 && !string.IsNullOrWhiteSpace(passLogPrefix))
                    {
                        string statsPath = (passLogPrefix + ".x265.log").Replace("\\", "/").Replace(":", "\\:");
                        x265Params.Add($"pass={passNumber}");
                        x265Params.Add($"stats={statsPath}");
                        if (passNumber == 1 && !TurboFirstPass)
                            x265Params.Add("slow-firstpass=1");
                    }
                }

                if (x265Params.Count > 0)
                    sb.Append($"-x265-params \"{string.Join(":", x265Params)}\" ");

                sb.Append($"-pix_fmt {desc.PixelFormat} ");
                return;

            case VideoEncoderId.SvtAv1_8Bit:
            case VideoEncoderId.SvtAv1_10Bit:
                if (!string.IsNullOrEmpty(presetToken))
                    sb.Append($"-preset {presetToken} ");

                var svtParams = new List<string>();
                if (tune.Equals("vq", StringComparison.OrdinalIgnoreCase))
                    svtParams.Add("tune=0");
                else if (tune.Equals("psnr", StringComparison.OrdinalIgnoreCase))
                    svtParams.Add("tune=1");
                else if (tune.Equals("fastdecode", StringComparison.OrdinalIgnoreCase))
                    svtParams.Add("fast-decode=1");

                if (!string.IsNullOrEmpty(level))
                    svtParams.Add($"level={level}");

                if (RateControl == RateControlMode.ConstantQuality)
                {
                    sb.Append($"-crf {quality} ");
                }
                else
                {
                    sb.Append($"-b:v {targetKbps}k ");
                    if (passNumber is 1 or 2 && !string.IsNullOrWhiteSpace(passLogPrefix))
                    {
                        sb.Append($"-pass {passNumber} -passlogfile \"{passLogPrefix}\" ");
                    }
                }

                if (svtParams.Count > 0)
                    sb.Append($"-svtav1-params \"{string.Join(":", svtParams)}\" ");

                sb.Append($"-pix_fmt {desc.PixelFormat} ");
                return;

            case VideoEncoderId.Vp9:
                string cpuUsed = string.IsNullOrEmpty(presetToken) ? "2" : presetToken;
                sb.Append($"-deadline good -cpu-used {cpuUsed} ");

                if (RateControl == RateControlMode.ConstantQuality)
                {
                    sb.Append($"-crf {quality} -b:v 0 ");
                }
                else
                {
                    sb.Append($"-b:v {targetKbps}k ");
                    if (passNumber is 1 or 2 && !string.IsNullOrWhiteSpace(passLogPrefix))
                    {
                        sb.Append($"-pass {passNumber} -passlogfile \"{passLogPrefix}\" ");
                    }
                }

                sb.Append($"-pix_fmt {desc.PixelFormat} ");
                return;

            case VideoEncoderId.ProRes:
                string proResProfile = !string.IsNullOrEmpty(profile) ? profile : presetToken;
                int proResNum = proResProfile.ToLowerInvariant() switch
                {
                    "proxy" => 0,
                    "lt" => 1,
                    "standard" => 2,
                    "hq" => 3,
                    "4444" => 4,
                    _ => 3
                };
                string proResPixFmt = proResNum == 4 ? "yuva444p10le" : "yuv422p10le";
                sb.Append($"-profile:v {proResNum} -vendor apl0 -pix_fmt {proResPixFmt} ");
                return;

            case VideoEncoderId.DnxHr:
                string dnxProfile = !string.IsNullOrEmpty(profile) ? profile : presetToken;
                if (string.IsNullOrEmpty(dnxProfile)) dnxProfile = "dnxhr_hq";
                string dnxPixFmt = dnxProfile switch
                {
                    "dnxhr_444" => "yuv444p10le",
                    "dnxhr_hqx" => "yuv422p10le",
                    _ => "yuv422p"
                };
                sb.Append($"-profile:v {dnxProfile} -pix_fmt {dnxPixFmt} ");
                return;

            case VideoEncoderId.Ffv1:
                string ffv1Level = string.IsNullOrEmpty(level) ? "3" : level;
                int coder = presetIdx >= 2 ? 1 : 0;
                int context = presetIdx >= 1 ? 1 : 0;
                sb.Append($"-level {ffv1Level} -coder {coder} -context {context} -g 1 -slices 16 -slicecrc 1 -pix_fmt {desc.PixelFormat} ");
                return;
        }
    }

    private (int? MinKeyint, int? MaxKeyint) ComputeDynamicKeyint(double sourceFps)
    {
        if (!string.IsNullOrWhiteSpace(AdvancedVideoArgs))
        {
            string adv = AdvancedVideoArgs;
            if (adv.Contains("keyint", StringComparison.OrdinalIgnoreCase) ||
                adv.Contains(" -g ", StringComparison.OrdinalIgnoreCase) ||
                adv.StartsWith("-g ", StringComparison.OrdinalIgnoreCase))
            {
                return (null, null);
            }
        }

        double effectiveFps = TargetFps > 0.1 ? TargetFps : sourceFps;
        if (effectiveFps < 1.0 || effectiveFps > 240.0)
            return (null, null);

        // Dinamik 10 sn GOP: min-keyint = round(fps), keyint = min-keyint * 10
        int minKeyint = Math.Max(1, (int)Math.Floor(effectiveFps + 0.5));
        int maxKeyint = minKeyint * 10;
        return (minKeyint, maxKeyint);
    }

    private static string CombineTuneWithFastDecode(string tune, bool fastDecode)
    {
        if (!fastDecode)
            return tune;

        if (string.IsNullOrWhiteSpace(tune))
            return "fastdecode";

        if (tune.Contains("fastdecode", StringComparison.OrdinalIgnoreCase))
            return tune;

        return $"{tune},fastdecode";
    }

    private static void AppendAudioArgs(StringBuilder sb, AudioEncodeMode mode)
    {
        switch (mode)
        {
            case AudioEncodeMode.Copy:
                sb.Append("-c:a copy ");
                break;
            case AudioEncodeMode.Aac192:
                sb.Append("-c:a aac -b:a 192k ");
                break;
            case AudioEncodeMode.Aac128:
                sb.Append("-c:a aac -b:a 128k ");
                break;
            case AudioEncodeMode.Opus128:
                sb.Append("-c:a libopus -b:a 128k ");
                break;
            case AudioEncodeMode.Mute:
                sb.Append("-an ");
                break;
        }
    }

    public static IReadOnlyList<EncodePreset> BuiltInPresets { get; } =
    [
        // General
        new EncodePreset
        {
            Id = "builtin-general-mp4-h264",
            Name = "MP4 • H.264 Dengeli (Evrensel)",
            Category = PresetCategories.General,
            Description = "Tüm cihazlar ve tarayıcılar için yüksek uyumlu dengeli MP4 profili.",
            IsBuiltIn = true,
            Container = ContainerFormat.Mp4,
            VideoCodec = VideoCodecChoice.H264,
            RateControl = RateControlMode.ConstantQuality,
            QualityValue = 23,
            SpeedTier = EncodeSpeedTier.Balanced,
            AudioMode = AudioEncodeMode.Aac192,
            TargetHeight = 0,
            PreferHardware = true
        },
        new EncodePreset
        {
            Id = "builtin-general-mp4-hevc",
            Name = "MP4 • HEVC Yüksek Sıkıştırma",
            Category = PresetCategories.General,
            Description = "H.265/HEVC ile daha düşük dosya boyutunda yüksek görüntü kalitesi.",
            IsBuiltIn = true,
            Container = ContainerFormat.Mp4,
            VideoCodec = VideoCodecChoice.Hevc,
            RateControl = RateControlMode.ConstantQuality,
            QualityValue = 25,
            SpeedTier = EncodeSpeedTier.Balanced,
            AudioMode = AudioEncodeMode.Aac192,
            TargetHeight = 0,
            PreferHardware = true
        },
        new EncodePreset
        {
            Id = "builtin-general-discord-25mb",
            Name = "Discord • Hedef Boyut (25 MB)",
            Category = PresetCategories.General,
            Description = "Videoyu otomatik bitrate hesabıyla 25 MB sınırına sığdırır (720p).",
            IsBuiltIn = true,
            Container = ContainerFormat.Mp4,
            VideoCodec = VideoCodecChoice.H264,
            RateControl = RateControlMode.TargetFileSize,
            TargetSizeMb = 25,
            SpeedTier = EncodeSpeedTier.Balanced,
            AudioMode = AudioEncodeMode.Aac128,
            TargetHeight = 720,
            PreferHardware = true
        },
        new EncodePreset
        {
            Id = "builtin-general-webm-vp9",
            Name = "WebM • VP9 Web Paylaşım",
            Category = PresetCategories.General,
            Description = "Web oynatıcıları için VP9 + Opus sıkıştırmalı 1080p profili.",
            IsBuiltIn = true,
            Container = ContainerFormat.WebM,
            VideoCodec = VideoCodecChoice.Vp9,
            VideoEncoder = VideoEncoderId.Vp9,
            RateControl = RateControlMode.ConstantQuality,
            QualityValue = 30,
            SpeedTier = EncodeSpeedTier.Balanced,
            AudioMode = AudioEncodeMode.Opus128,
            TargetHeight = 1080,
            PreferHardware = false
        },

        // Hardware
        new EncodePreset
        {
            Id = "builtin-hw-h264-fast-1080p",
            Name = "GPU Hızlı • H.264 1080p",
            Category = PresetCategories.Hardware,
            Description = "NVENC / AMF / QSV ile maksimum hızda 1080p H.264 dönüştürme.",
            IsBuiltIn = true,
            Container = ContainerFormat.Mp4,
            VideoCodec = VideoCodecChoice.H264,
            RateControl = RateControlMode.ConstantQuality,
            QualityValue = 22,
            SpeedTier = EncodeSpeedTier.Fast,
            AudioMode = AudioEncodeMode.Aac192,
            TargetHeight = 1080,
            PreferHardware = true
        },
        new EncodePreset
        {
            Id = "builtin-hw-hevc-balanced",
            Name = "GPU Dengeli • HEVC Kaynak",
            Category = PresetCategories.Hardware,
            Description = "Donanım hızlandırmalı HEVC ile kaynak çözünürlüğünde hızlı arşivleme.",
            IsBuiltIn = true,
            Container = ContainerFormat.Mkv,
            VideoCodec = VideoCodecChoice.Hevc,
            RateControl = RateControlMode.ConstantQuality,
            QualityValue = 24,
            SpeedTier = EncodeSpeedTier.Balanced,
            AudioMode = AudioEncodeMode.Aac192,
            TargetHeight = 0,
            PreferHardware = true
        },
        new EncodePreset
        {
            Id = "builtin-hw-av1-archive",
            Name = "GPU / Hibrit • MKV AV1 Arşiv",
            Category = PresetCategories.Hardware,
            Description = "Destekleyen GPU'larda AV1 donanım kodlaması, yoksa SVT-AV1 yedek.",
            IsBuiltIn = true,
            Container = ContainerFormat.Mkv,
            VideoCodec = VideoCodecChoice.Av1,
            RateControl = RateControlMode.ConstantQuality,
            QualityValue = 28,
            SpeedTier = EncodeSpeedTier.Quality,
            AudioMode = AudioEncodeMode.Opus128,
            TargetHeight = 0,
            PreferHardware = true
        },

        // Professional / Proxy
        new EncodePreset
        {
            Id = "builtin-pro-prores-hq",
            Name = "ProRes 422 HQ • MOV Kurgu",
            Category = PresetCategories.ProfessionalProxy,
            Description = "Premiere / DaVinci Resolve için 10-bit 4:2:2 Apple ProRes HQ master profili.",
            IsBuiltIn = true,
            Container = ContainerFormat.Mov,
            VideoCodec = VideoCodecChoice.H264,
            VideoEncoder = VideoEncoderId.ProRes,
            EncoderProfile = "hq",
            AudioMode = AudioEncodeMode.Copy,
            TargetHeight = 0,
            PreferHardware = false
        },
        new EncodePreset
        {
            Id = "builtin-pro-dnxhr-hq",
            Name = "DNxHR HQ • MOV Kurgu",
            Category = PresetCategories.ProfessionalProxy,
            Description = "Avid / DaVinci için düşük CPU tüketimli DNxHR HQ kurgu profili.",
            IsBuiltIn = true,
            Container = ContainerFormat.Mov,
            VideoCodec = VideoCodecChoice.H264,
            VideoEncoder = VideoEncoderId.DnxHr,
            EncoderProfile = "dnxhr_hq",
            AudioMode = AudioEncodeMode.Copy,
            TargetHeight = 0,
            PreferHardware = false
        },
        new EncodePreset
        {
            Id = "builtin-pro-ffv1-lossless",
            Name = "FFV1 • MKV Kayıpsız Arşiv",
            Category = PresetCategories.ProfessionalProxy,
            Description = "Uzun süreli arşivleme için matematiksel olarak kayıpsız FFV1 (v3).",
            IsBuiltIn = true,
            Container = ContainerFormat.Mkv,
            VideoCodec = VideoCodecChoice.H264,
            VideoEncoder = VideoEncoderId.Ffv1,
            AudioMode = AudioEncodeMode.Copy,
            TargetHeight = 0,
            PreferHardware = false
        },
        new EncodePreset
        {
            Id = "builtin-pro-proxy-720p",
            Name = "Proxy • 720p Hızlı Kurgu",
            Category = PresetCategories.ProfessionalProxy,
            Description = "Ağır 4K projelerde akıcı zaman çizelgesi için hafif 720p proxy çıktı.",
            IsBuiltIn = true,
            Container = ContainerFormat.Mov,
            VideoCodec = VideoCodecChoice.H264,
            RateControl = RateControlMode.ConstantQuality,
            QualityValue = 24,
            SpeedTier = EncodeSpeedTier.Fast,
            AudioMode = AudioEncodeMode.Copy,
            TargetHeight = 720,
            PreferHardware = true
        },
        new EncodePreset
        {
            Id = "builtin-pro-master-mkv",
            Name = "Master • MKV x265 10-bit (RF 16)",
            Category = PresetCategories.ProfessionalProxy,
            Description = "Maksimum görsel sadakat için x265 10-bit RF 16 ve orijinal ses kopyası.",
            IsBuiltIn = true,
            Container = ContainerFormat.Mkv,
            VideoCodec = VideoCodecChoice.Hevc,
            VideoEncoder = VideoEncoderId.X265_10Bit,
            RateControl = RateControlMode.ConstantQuality,
            QualityValue = 16,
            SpeedTier = EncodeSpeedTier.Quality,
            AudioMode = AudioEncodeMode.Copy,
            TargetHeight = 0,
            PreferHardware = false
        }
    ];

    public static IReadOnlyList<EncodePreset> CreateStarterCustomPresets() =>
    [
        new EncodePreset
        {
            Id = DefaultCustomPresetId,
            Name = "Default",
            Category = PresetCategories.Custom,
            Description = "Klasör ve çoklu dosya kuyruğu için varsayılan MKV (HEVC x265 fast, RF 22) profili.",
            IsBuiltIn = false,
            Container = ContainerFormat.Mkv,
            VideoCodec = VideoCodecChoice.Hevc,
            VideoEncoder = VideoEncoderId.X265_8Bit,
            RateControl = RateControlMode.ConstantQuality,
            QualityValue = 22,
            SpeedTier = EncodeSpeedTier.Fast,
            EncoderPresetIndex = 4, // x265 "fast"
            AudioMode = AudioEncodeMode.Aac192,
            FpsMode = FrameRateMode.SameAsSource,
            TargetHeight = 0,
            PreferHardware = false
        }
    ];
}
