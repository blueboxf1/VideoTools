using System.Globalization;
using System.IO;
using System.Text.RegularExpressions;

namespace VideoTools.Models;

public enum ExternalAudioMode
{
    Replace,
    AddAsExtraTrack
}

public enum AudioExtractFormat
{
    Copy,
    Mp3_320,
    Aac_192,
    Wav_Pcm,
    Flac
}

public enum ColorRangeMode
{
    Auto,
    Limited,
    Full
}

public sealed record ComputedDimensions(
    int SourceWidth,
    int SourceHeight,
    int PostRotateWidth,
    int PostRotateHeight,
    int CroppedWidth,
    int CroppedHeight,
    int ScaledWidth,
    int ScaledHeight,
    int FinalWidth,
    int FinalHeight)
{
    public bool HasValidSource => SourceWidth > 0 && SourceHeight > 0;
}

public sealed record CropRegion(int X, int Y, int Width, int Height)
{
    public bool IsValid => Width >= 16 && Height >= 16;

    public CropRegion NormalizeForFrame(int frameWidth, int frameHeight)
    {
        if (frameWidth <= 0 || frameHeight <= 0)
            return this;

        int maxW = Math.Max(2, frameWidth & ~1);
        int maxH = Math.Max(2, frameHeight & ~1);

        int x = Math.Clamp(X, 0, Math.Max(0, frameWidth - 2));
        int y = Math.Clamp(Y, 0, Math.Max(0, frameHeight - 2));

        // Even coordinates reduce chroma subsampling shift in yuv420p
        x &= ~1;
        y &= ~1;

        int availW = Math.Max(2, (frameWidth - x) & ~1);
        int availH = Math.Max(2, (frameHeight - y) & ~1);

        int minW = Math.Min(16, availW);
        int minH = Math.Min(16, availH);

        int w = Math.Clamp(Width & ~1, minW, Math.Min(maxW, availW));
        int h = Math.Clamp(Height & ~1, minH, Math.Min(maxH, availH));

        if (x + w > frameWidth)
            x = Math.Max(0, (frameWidth - w) & ~1);
        if (y + h > frameHeight)
            y = Math.Max(0, (frameHeight - h) & ~1);

        return new CropRegion(x, y, w, h);
    }

    public bool IsFullFrame(int frameWidth, int frameHeight)
    {
        if (frameWidth <= 0 || frameHeight <= 0)
            return false;

        return X <= 1 && Y <= 1 && Width >= frameWidth - 2 && Height >= frameHeight - 2;
    }
}

public sealed class VideoTransformOptions
{
    private static readonly Regex HexColorRegex = new(@"^#?[0-9A-Fa-f]{6}$", RegexOptions.Compiled);

    public int RotationDegrees { get; set; }
    public bool FlipHorizontal { get; set; }
    public bool FlipVertical { get; set; }

    public CropRegion? Crop { get; set; }
    public int CropTop { get; set; }
    public int CropBottom { get; set; }
    public int CropLeft { get; set; }
    public int CropRight { get; set; }
    public bool AutoCropApplied { get; set; }

    public int BorderTop { get; set; }
    public int BorderBottom { get; set; }
    public int BorderLeft { get; set; }
    public int BorderRight { get; set; }
    public string BorderColorHex { get; set; } = "#000000";

    public bool HasRotationOrFlip => NormalizeRotation(RotationDegrees) != 0 || FlipHorizontal || FlipVertical;
    public bool HasCropMargins => CropTop > 0 || CropBottom > 0 || CropLeft > 0 || CropRight > 0;
    public bool HasCrop => Crop is { IsValid: true } || HasCropMargins;
    public bool HasBorders => BorderTop > 0 || BorderBottom > 0 || BorderLeft > 0 || BorderRight > 0;
    public bool HasAnyTransform => HasRotationOrFlip || HasCrop || HasBorders;

    public static int NormalizeRotation(int degrees)
    {
        int norm = ((degrees % 360) + 360) % 360;
        return norm switch
        {
            90 => 90,
            180 => 180,
            270 => 270,
            _ => 0
        };
    }

    public static string NormalizeHexColor(string? input)
    {
        if (string.IsNullOrWhiteSpace(input))
            return "#000000";

        string trimmed = input.Trim();
        if (!HexColorRegex.IsMatch(trimmed))
            return "#000000";

        return trimmed.StartsWith('#')
            ? trimmed.ToUpperInvariant()
            : "#" + trimmed.ToUpperInvariant();
    }

    public static int MakeEven(int value)
    {
        int clamped = Math.Max(2, value);
        return (clamped & 1) == 1 ? clamped + 1 : clamped;
    }

    public (int Width, int Height) GetPostRotateDimensions(int sourceWidth, int sourceHeight)
    {
        if (sourceWidth <= 0 || sourceHeight <= 0)
            return (0, 0);

        int rot = NormalizeRotation(RotationDegrees);
        return rot is 90 or 270
            ? (sourceHeight, sourceWidth)
            : (sourceWidth, sourceHeight);
    }

    public CropRegion? GetEffectiveCropRegion(int postRotateWidth, int postRotateHeight)
    {
        if (Crop is { IsValid: true } explicitCrop)
        {
            return postRotateWidth > 0 && postRotateHeight > 0
                ? explicitCrop.NormalizeForFrame(postRotateWidth, postRotateHeight)
                : explicitCrop;
        }

        if (!HasCropMargins || postRotateWidth <= 0 || postRotateHeight <= 0)
            return null;

        int left = Math.Clamp(CropLeft & ~1, 0, Math.Max(0, postRotateWidth - 16));
        int top = Math.Clamp(CropTop & ~1, 0, Math.Max(0, postRotateHeight - 16));
        int right = Math.Clamp(CropRight & ~1, 0, Math.Max(0, postRotateWidth - left - 16));
        int bottom = Math.Clamp(CropBottom & ~1, 0, Math.Max(0, postRotateHeight - top - 16));

        int width = Math.Max(16, (postRotateWidth - left - right) & ~1);
        int height = Math.Max(16, (postRotateHeight - top - bottom) & ~1);

        var region = new CropRegion(left, top, width, height).NormalizeForFrame(postRotateWidth, postRotateHeight);
        return region.IsFullFrame(postRotateWidth, postRotateHeight) ? null : region;
    }

    public void SetCropFromRegion(CropRegion? region, int sourceWidth, int sourceHeight, bool fromAutoCrop = false)
    {
        AutoCropApplied = fromAutoCrop;

        if (region is null || !region.IsValid)
        {
            Crop = null;
            CropTop = 0;
            CropBottom = 0;
            CropLeft = 0;
            CropRight = 0;
            return;
        }

        (int postW, int postH) = GetPostRotateDimensions(sourceWidth, sourceHeight);
        CropRegion normalized = postW > 0 && postH > 0
            ? region.NormalizeForFrame(postW, postH)
            : region;

        if (postW > 0 && postH > 0 && normalized.IsFullFrame(postW, postH))
        {
            Crop = null;
            CropTop = 0;
            CropBottom = 0;
            CropLeft = 0;
            CropRight = 0;
            return;
        }

        Crop = normalized;
        if (postW > 0 && postH > 0)
        {
            CropLeft = Math.Max(0, normalized.X);
            CropTop = Math.Max(0, normalized.Y);
            CropRight = Math.Max(0, postW - (normalized.X + normalized.Width));
            CropBottom = Math.Max(0, postH - (normalized.Y + normalized.Height));
        }
    }

    public void SetCropMargins(int top, int bottom, int left, int right, int sourceWidth, int sourceHeight, bool fromAutoCrop = false)
    {
        CropTop = Math.Max(0, top & ~1);
        CropBottom = Math.Max(0, bottom & ~1);
        CropLeft = Math.Max(0, left & ~1);
        CropRight = Math.Max(0, right & ~1);
        AutoCropApplied = fromAutoCrop;

        if (!HasCropMargins)
        {
            Crop = null;
            return;
        }

        (int postW, int postH) = GetPostRotateDimensions(sourceWidth, sourceHeight);
        if (postW > 0 && postH > 0)
        {
            int maxLeft = Math.Max(0, postW - 16);
            int maxTop = Math.Max(0, postH - 16);
            CropLeft = Math.Clamp(CropLeft, 0, maxLeft);
            CropTop = Math.Clamp(CropTop, 0, maxTop);
            CropRight = Math.Clamp(CropRight, 0, Math.Max(0, postW - CropLeft - 16));
            CropBottom = Math.Clamp(CropBottom, 0, Math.Max(0, postH - CropTop - 16));

            int w = Math.Max(16, (postW - CropLeft - CropRight) & ~1);
            int h = Math.Max(16, (postH - CropTop - CropBottom) & ~1);
            var region = new CropRegion(CropLeft, CropTop, w, h).NormalizeForFrame(postW, postH);
            Crop = region.IsFullFrame(postW, postH) ? null : region;
        }
        else
        {
            Crop = null;
        }
    }

    public void SetBorders(int top, int bottom, int left, int right, string? colorHex = null)
    {
        BorderTop = Math.Clamp(top & ~1, 0, 4096);
        BorderBottom = Math.Clamp(bottom & ~1, 0, 4096);
        BorderLeft = Math.Clamp(left & ~1, 0, 4096);
        BorderRight = Math.Clamp(right & ~1, 0, 4096);

        if (colorHex is not null)
            BorderColorHex = NormalizeHexColor(colorHex);
    }

    public (int Width, int Height) GetEffectiveOutputDimensions(int sourceWidth, int sourceHeight)
    {
        ComputedDimensions dims = ComputeDimensions(sourceWidth, sourceHeight, 0, 0, optimalSize: true, allowUpscaling: false);
        return (dims.FinalWidth, dims.FinalHeight);
    }

    public ComputedDimensions ComputeDimensions(
        int sourceWidth,
        int sourceHeight,
        int limitWidth,
        int limitHeight,
        bool optimalSize,
        bool allowUpscaling)
    {
        (int postW, int postH) = GetPostRotateDimensions(sourceWidth, sourceHeight);
        if (postW <= 0 || postH <= 0)
            return new ComputedDimensions(0, 0, 0, 0, 0, 0, 0, 0, 0, 0);

        int cropW = postW;
        int cropH = postH;
        CropRegion? crop = GetEffectiveCropRegion(postW, postH);
        if (crop is { IsValid: true })
        {
            cropW = crop.Width;
            cropH = crop.Height;
        }

        int scaledW = cropW;
        int scaledH = cropH;

        if (limitWidth > 0 || limitHeight > 0)
        {
            if (optimalSize)
            {
                double scaleX = limitWidth > 0 ? (double)limitWidth / cropW : double.PositiveInfinity;
                double scaleY = limitHeight > 0 ? (double)limitHeight / cropH : double.PositiveInfinity;
                double factor = Math.Min(scaleX, scaleY);

                if (double.IsFinite(factor) && factor > 0)
                {
                    if (!allowUpscaling && factor > 1.0)
                        factor = 1.0;

                    scaledW = MakeEven((int)Math.Round(cropW * factor));
                    scaledH = MakeEven((int)Math.Round(cropH * factor));
                }
            }
            else
            {
                if (limitWidth > 0 && limitHeight > 0)
                {
                    scaledW = MakeEven(allowUpscaling ? limitWidth : Math.Min(cropW, limitWidth));
                    scaledH = MakeEven(allowUpscaling ? limitHeight : Math.Min(cropH, limitHeight));
                }
                else if (limitHeight > 0)
                {
                    int targetH = allowUpscaling ? limitHeight : Math.Min(cropH, limitHeight);
                    double factor = (double)targetH / cropH;
                    scaledH = MakeEven(targetH);
                    scaledW = MakeEven((int)Math.Round(cropW * factor));
                }
                else if (limitWidth > 0)
                {
                    int targetW = allowUpscaling ? limitWidth : Math.Min(cropW, limitWidth);
                    double factor = (double)targetW / cropW;
                    scaledW = MakeEven(targetW);
                    scaledH = MakeEven((int)Math.Round(cropH * factor));
                }
            }
        }

        int finalW = MakeEven(scaledW + Math.Max(0, BorderLeft) + Math.Max(0, BorderRight));
        int finalH = MakeEven(scaledH + Math.Max(0, BorderTop) + Math.Max(0, BorderBottom));

        return new ComputedDimensions(
            sourceWidth,
            sourceHeight,
            postW,
            postH,
            cropW,
            cropH,
            scaledW,
            scaledH,
            finalW,
            finalH);
    }

    public List<string> BuildRotateFlipFilters()
    {
        var filters = new List<string>(3);
        int rot = NormalizeRotation(RotationDegrees);

        switch (rot)
        {
            case 90:
                filters.Add("transpose=1");
                break;
            case 180:
                filters.Add("hflip");
                filters.Add("vflip");
                break;
            case 270:
                filters.Add("transpose=2");
                break;
        }

        if (FlipHorizontal)
            filters.Add("hflip");

        if (FlipVertical)
            filters.Add("vflip");

        return filters;
    }

    public string? BuildRotateFlipFilterString()
    {
        List<string> filters = BuildRotateFlipFilters();
        return filters.Count > 0 ? string.Join(",", filters) : null;
    }

    public string? BuildPreviewFilter(int sourceWidth, int sourceHeight)
        => BuildFfmpegVideoFilter(sourceWidth, sourceHeight, targetWidth: 0, targetHeight: 0, optimalSize: true, allowUpscaling: false, colorRange: ColorRangeMode.Auto);

    public string? BuildFfmpegVideoFilter(int sourceWidth, int sourceHeight, int targetHeight)
        => BuildFfmpegVideoFilter(sourceWidth, sourceHeight, targetWidth: 0, targetHeight: targetHeight, optimalSize: true, allowUpscaling: false, colorRange: ColorRangeMode.Auto);

    public string? BuildFfmpegVideoFilter(
        int sourceWidth,
        int sourceHeight,
        int targetWidth,
        int targetHeight,
        bool optimalSize,
        bool allowUpscaling,
        ColorRangeMode colorRange = ColorRangeMode.Auto)
    {
        List<string> filters = BuildRotateFlipFilters();

        (int postW, int postH) = GetPostRotateDimensions(sourceWidth, sourceHeight);
        CropRegion? effectiveCrop = GetEffectiveCropRegion(postW, postH);

        if (effectiveCrop is { IsValid: true })
        {
            if (!(postW > 0 && postH > 0 && effectiveCrop.IsFullFrame(postW, postH)))
            {
                filters.Add(string.Format(
                    CultureInfo.InvariantCulture,
                    "crop={0}:{1}:{2}:{3}",
                    effectiveCrop.Width,
                    effectiveCrop.Height,
                    effectiveCrop.X,
                    effectiveCrop.Y));
            }
        }
        else if (HasCropMargins && (postW <= 0 || postH <= 0))
        {
            int lr = Math.Max(0, CropLeft) + Math.Max(0, CropRight);
            int tb = Math.Max(0, CropTop) + Math.Max(0, CropBottom);
            filters.Add(string.Format(
                CultureInfo.InvariantCulture,
                "crop=max(16\\,iw-{0}):max(16\\,ih-{1}):{2}:{3}",
                lr,
                tb,
                Math.Max(0, CropLeft),
                Math.Max(0, CropTop)));
        }

        string rangeOpt = colorRange switch
        {
            ColorRangeMode.Limited => ":out_range=tv",
            ColorRangeMode.Full => ":out_range=pc",
            _ => string.Empty
        };

        bool scaleAdded = false;
        if (targetWidth > 0 || targetHeight > 0)
        {
            if (postW > 0 && postH > 0)
            {
                ComputedDimensions dims = ComputeDimensions(
                    sourceWidth,
                    sourceHeight,
                    targetWidth,
                    targetHeight,
                    optimalSize,
                    allowUpscaling);

                if (dims.ScaledWidth != dims.CroppedWidth || dims.ScaledHeight != dims.CroppedHeight)
                {
                    filters.Add($"scale={dims.ScaledWidth}:{dims.ScaledHeight}:flags=lanczos{rangeOpt}");
                    scaleAdded = true;
                }
            }
            else
            {
                if (targetWidth > 0 && targetHeight > 0)
                {
                    if (optimalSize)
                    {
                        string wExpr = allowUpscaling ? targetWidth.ToString(CultureInfo.InvariantCulture) : $"'min(iw,{targetWidth})'";
                        string hExpr = allowUpscaling ? targetHeight.ToString(CultureInfo.InvariantCulture) : $"'min(ih,{targetHeight})'";
                        filters.Add($"scale={wExpr}:{hExpr}:force_original_aspect_ratio=decrease:force_divisible_by=2:flags=lanczos{rangeOpt}");
                    }
                    else
                    {
                        string wExpr = allowUpscaling ? targetWidth.ToString(CultureInfo.InvariantCulture) : $"'min(iw,{targetWidth})'";
                        string hExpr = allowUpscaling ? targetHeight.ToString(CultureInfo.InvariantCulture) : $"'min(ih,{targetHeight})'";
                        filters.Add($"scale={wExpr}:{hExpr}:flags=lanczos{rangeOpt}");
                    }
                }
                else if (targetHeight > 0)
                {
                    string hExpr = allowUpscaling ? targetHeight.ToString(CultureInfo.InvariantCulture) : $"'min(ih,{targetHeight})'";
                    filters.Add($"scale=-2:{hExpr}:flags=lanczos{rangeOpt}");
                }
                else if (targetWidth > 0)
                {
                    string wExpr = allowUpscaling ? targetWidth.ToString(CultureInfo.InvariantCulture) : $"'min(iw,{targetWidth})'";
                    filters.Add($"scale={wExpr}:-2:flags=lanczos{rangeOpt}");
                }

                scaleAdded = true;
            }
        }

        if (HasBorders)
        {
            int padW = Math.Max(0, BorderLeft) + Math.Max(0, BorderRight);
            int padH = Math.Max(0, BorderTop) + Math.Max(0, BorderBottom);
            string normalizedColor = NormalizeHexColor(BorderColorHex);
            string ffmpegColor = "0x" + normalizedColor.TrimStart('#');
            filters.Add(string.Format(
                CultureInfo.InvariantCulture,
                "pad=iw+{0}:ih+{1}:{2}:{3}:color={4}",
                padW,
                padH,
                Math.Max(0, BorderLeft),
                Math.Max(0, BorderTop),
                ffmpegColor));
        }

        if (!scaleAdded && colorRange != ColorRangeMode.Auto)
        {
            string outRange = colorRange == ColorRangeMode.Full ? "pc" : "tv";
            filters.Add($"scale=out_range={outRange}");
        }

        return filters.Count > 0 ? string.Join(",", filters) : null;
    }

    public string BuildSummaryText()
    {
        var parts = new List<string>(5);
        int rot = NormalizeRotation(RotationDegrees);

        if (Crop is { IsValid: true } c)
            parts.Add($"Kırp {c.Width}×{c.Height}");
        else if (HasCropMargins)
            parts.Add($"Kırp {CropTop}/{CropBottom}/{CropLeft}/{CropRight}");

        if (HasBorders)
            parts.Add($"Dolgu +{BorderLeft + BorderRight}×{BorderTop + BorderBottom}");

        if (rot != 0)
            parts.Add($"{rot}°");

        if (FlipHorizontal)
            parts.Add("Yatay");

        if (FlipVertical)
            parts.Add("Dikey");

        return parts.Count > 0 ? string.Join(" • ", parts) : "Kapalı";
    }

    public void Reset()
    {
        RotationDegrees = 0;
        FlipHorizontal = false;
        FlipVertical = false;
        Crop = null;
        CropTop = 0;
        CropBottom = 0;
        CropLeft = 0;
        CropRight = 0;
        AutoCropApplied = false;
        BorderTop = 0;
        BorderBottom = 0;
        BorderLeft = 0;
        BorderRight = 0;
        BorderColorHex = "#000000";
    }

    public VideoTransformOptions Clone() => new()
    {
        RotationDegrees = NormalizeRotation(RotationDegrees),
        FlipHorizontal = FlipHorizontal,
        FlipVertical = FlipVertical,
        Crop = Crop is not null ? Crop with { } : null,
        CropTop = CropTop,
        CropBottom = CropBottom,
        CropLeft = CropLeft,
        CropRight = CropRight,
        AutoCropApplied = AutoCropApplied,
        BorderTop = BorderTop,
        BorderBottom = BorderBottom,
        BorderLeft = BorderLeft,
        BorderRight = BorderRight,
        BorderColorHex = NormalizeHexColor(BorderColorHex)
    };
}

public sealed class AudioStreamOptions
{
    public bool RemoveAllAudio { get; set; }
    public bool HasExplicitTrackSelection { get; set; }
    public List<int> SelectedAudioStreamIndices { get; set; } = [];
    public List<AudioTrackEncodeConfig> TrackConfigs { get; set; } = [];
    public string? ExternalAudioPath { get; set; }
    public ExternalAudioMode ExternalMode { get; set; } = ExternalAudioMode.Replace;
    public double VolumePercent { get; set; } = 100.0;

    public bool HasExternalAudio =>
        !string.IsNullOrWhiteSpace(ExternalAudioPath) && File.Exists(ExternalAudioPath);

    public bool HasVolumeChange => Math.Abs(VolumePercent - 100.0) >= 0.5;

    public bool HasMultiTrackConfigs => TrackConfigs.Count > 0;

    public bool HasCustomizations =>
        RemoveAllAudio || HasMultiTrackConfigs || HasExternalAudio || HasExplicitTrackSelection || HasVolumeChange;

    public string? BuildVolumeFilter()
    {
        if (!HasVolumeChange)
            return null;

        double factor = Math.Clamp(VolumePercent / 100.0, 0.0, 4.0);
        return $"volume={factor.ToString("0.###", CultureInfo.InvariantCulture)}";
    }

    public string BuildSummaryTag()
    {
        if (RemoveAllAudio)
            return "Sessiz";

        if (HasMultiTrackConfigs)
        {
            if (TrackConfigs.Count == 1)
                return TrackConfigs[0].SummaryDisplay;

            return $"{TrackConfigs.Count} Ses Parçası";
        }

        var parts = new List<string>(3);

        if (HasExternalAudio)
        {
            parts.Add(ExternalMode == ExternalAudioMode.Replace ? "Harici Ses" : "+Harici Ses");
        }
        else if (HasExplicitTrackSelection)
        {
            parts.Add(SelectedAudioStreamIndices.Count == 0
                ? "Sessiz"
                : $"{SelectedAudioStreamIndices.Count} Ses Kanalı");
        }

        if (HasVolumeChange)
            parts.Add($"Ses %{Math.Round(VolumePercent):0}");

        return string.Join(" • ", parts);
    }

    public void Reset()
    {
        RemoveAllAudio = false;
        HasExplicitTrackSelection = false;
        SelectedAudioStreamIndices.Clear();
        TrackConfigs.Clear();
        ExternalAudioPath = null;
        ExternalMode = ExternalAudioMode.Replace;
        VolumePercent = 100.0;
    }

    public AudioStreamOptions Clone() => new()
    {
        RemoveAllAudio = RemoveAllAudio,
        HasExplicitTrackSelection = HasExplicitTrackSelection,
        SelectedAudioStreamIndices = [.. SelectedAudioStreamIndices],
        TrackConfigs = TrackConfigs.Select(t => t.Clone()).ToList(),
        ExternalAudioPath = ExternalAudioPath,
        ExternalMode = ExternalMode,
        VolumePercent = VolumePercent
    };
}
