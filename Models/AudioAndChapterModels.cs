using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Runtime.CompilerServices;
using VideoTools.Core;

namespace VideoTools.Models;

public enum AudioCodecId
{
    AutoPassthru,
    Aac,
    AacPassthru,
    Opus,
    OpusPassthru,
    Flac16,
    Flac24,
    FlacPassthru,
    Alac,
    AlacPassthru,
    Pcm,
    PcmPassthru,
    Ac3,
    Ac3Passthru,
    Eac3,
    Eac3Passthru,
    Dts,
    DtsPassthru,
    TrueHd,
    TrueHdPassthru
}

public enum AudioMixdownMode
{
    Auto,
    Mono,
    Stereo,
    DolbyProLogicII,
    Surround51,
    Surround71
}

public enum AudioTrackSelectionBehavior
{
    FirstMatching,
    AllMatching,
    AllTracks
}

public sealed record AudioCodecDescriptor(
    AudioCodecId Id,
    string DisplayName,
    string ShortName,
    string FfmpegEncoder,
    bool IsPassthru,
    bool IsAutoPassthru,
    bool IsLossless,
    bool SupportsBitrate,
    int DefaultBitrateKbps,
    IReadOnlyList<int> AllowedBitrates,
    string? SampleFormat,
    bool RequiresStrictExperimental,
    IReadOnlyList<string> MatchingSourceCodecs);

public static class AudioCodecCatalog
{
    private static readonly int[] StandardBitrates = [64, 96, 128, 160, 192, 256, 320, 384, 448, 512, 640];
    private static readonly int[] OpusBitrates = [64, 96, 128, 160, 192, 256, 320, 384, 448, 512];
    private static readonly int[] Ac3Bitrates = [192, 256, 320, 384, 448, 640];
    private static readonly int[] Eac3Bitrates = [192, 256, 384, 448, 640, 768, 1024];
    private static readonly int[] DtsBitrates = [768, 1536];

    private static readonly AudioCodecDescriptor[] AllDescriptors =
    [
        new(AudioCodecId.AutoPassthru, "Auto Passthru (Akıllı Kopya)", "Auto Passthru", "copy", true, true, false, false, 0, [], null, false, []),
        new(AudioCodecId.Aac, "AAC (avcodec)", "AAC", "aac", false, false, false, true, 192, StandardBitrates, null, false, ["aac"]),
        new(AudioCodecId.AacPassthru, "AAC Passthru", "AAC Copy", "copy", true, false, false, false, 0, [], null, false, ["aac"]),
        new(AudioCodecId.Opus, "Opus (libopus)", "Opus", "libopus", false, false, false, true, 128, OpusBitrates, null, false, ["opus"]),
        new(AudioCodecId.OpusPassthru, "Opus Passthru", "Opus Copy", "copy", true, false, false, false, 0, [], null, false, ["opus"]),
        new(AudioCodecId.Flac16, "FLAC 16-bit (Kayıpsız)", "FLAC 16b", "flac", false, false, true, false, 0, [], "s16", false, ["flac"]),
        new(AudioCodecId.Flac24, "FLAC 24-bit (Kayıpsız)", "FLAC 24b", "flac", false, false, true, false, 0, [], "s32", false, ["flac"]),
        new(AudioCodecId.FlacPassthru, "FLAC Passthru", "FLAC Copy", "copy", true, false, true, false, 0, [], null, false, ["flac"]),
        new(AudioCodecId.Alac, "ALAC (Apple Lossless)", "ALAC", "alac", false, false, true, false, 0, [], null, false, ["alac"]),
        new(AudioCodecId.AlacPassthru, "ALAC Passthru", "ALAC Copy", "copy", true, false, true, false, 0, [], null, false, ["alac"]),
        new(AudioCodecId.Pcm, "PCM 16-bit (Sıkıştırmasız)", "PCM", "pcm_s16le", false, false, true, false, 0, [], null, false, ["pcm"]),
        new(AudioCodecId.PcmPassthru, "PCM Passthru", "PCM Copy", "copy", true, false, true, false, 0, [], null, false, ["pcm"]),
        new(AudioCodecId.Ac3, "AC3 (Dolby Digital)", "AC3", "ac3", false, false, false, true, 384, Ac3Bitrates, null, false, ["ac3"]),
        new(AudioCodecId.Ac3Passthru, "AC3 Passthru", "AC3 Copy", "copy", true, false, false, false, 0, [], null, false, ["ac3"]),
        new(AudioCodecId.Eac3, "E-AC3 (Dolby Digital+)", "E-AC3", "eac3", false, false, false, true, 448, Eac3Bitrates, null, false, ["eac3"]),
        new(AudioCodecId.Eac3Passthru, "E-AC3 Passthru", "E-AC3 Copy", "copy", true, false, false, false, 0, [], null, false, ["eac3"]),
        new(AudioCodecId.Dts, "DTS (DCA)", "DTS", "dca", false, false, false, true, 768, DtsBitrates, null, true, ["dts", "dca"]),
        new(AudioCodecId.DtsPassthru, "DTS Passthru", "DTS Copy", "copy", true, false, false, false, 0, [], null, false, ["dts", "dca"]),
        new(AudioCodecId.TrueHd, "TrueHD (Dolby Lossless)", "TrueHD", "truehd", false, false, true, false, 0, [], null, true, ["truehd"]),
        new(AudioCodecId.TrueHdPassthru, "TrueHD Passthru", "TrueHD Copy", "copy", true, false, true, false, 0, [], null, false, ["truehd"])
    ];

    private static readonly Dictionary<AudioCodecId, AudioCodecDescriptor> DescriptorMap =
        AllDescriptors.ToDictionary(d => d.Id);

    public static IReadOnlyList<AudioCodecDescriptor> All => AllDescriptors;

    public static IReadOnlyList<AudioCodecDescriptor> FallbackEncoders { get; } =
        AllDescriptors.Where(d => !d.IsPassthru && !d.RequiresStrictExperimental).ToList();

    public static IReadOnlyList<int> StandardSampleRates { get; } = [0, 22050, 32000, 44100, 48000, 96000];

    public static AudioCodecDescriptor GetDescriptor(AudioCodecId id)
        => DescriptorMap.TryGetValue(id, out AudioCodecDescriptor? desc)
            ? desc
            : DescriptorMap[AudioCodecId.Aac];

    public static IReadOnlyList<AudioCodecDescriptor> GetCodecsForContainer(ContainerFormat container)
        => AllDescriptors.Where(d => IsCodecCompatibleWithContainer(d.Id, container)).ToList();

    public static bool IsCodecCompatibleWithContainer(AudioCodecId codec, ContainerFormat container)
    {
        if (codec == AudioCodecId.AutoPassthru)
            return true;

        return container switch
        {
            ContainerFormat.WebM => codec is AudioCodecId.Opus or AudioCodecId.OpusPassthru,
            ContainerFormat.Mp4 => codec is not (
                AudioCodecId.Pcm or AudioCodecId.PcmPassthru or
                AudioCodecId.Dts or AudioCodecId.DtsPassthru or
                AudioCodecId.TrueHd or AudioCodecId.TrueHdPassthru),
            ContainerFormat.Mov => codec is not (
                AudioCodecId.Opus or AudioCodecId.OpusPassthru or
                AudioCodecId.Dts or AudioCodecId.DtsPassthru or
                AudioCodecId.TrueHd or AudioCodecId.TrueHdPassthru),
            ContainerFormat.Mkv => true,
            _ => true
        };
    }

    public static bool CanSourceCodecPassthruInContainer(string? sourceCodecName, ContainerFormat container)
    {
        if (string.IsNullOrWhiteSpace(sourceCodecName))
            return container == ContainerFormat.Mkv;

        string norm = NormalizeCodecFamily(sourceCodecName);
        return container switch
        {
            ContainerFormat.Mkv => true,
            ContainerFormat.WebM => norm is "opus" or "vorbis",
            ContainerFormat.Mp4 => norm is "aac" or "ac3" or "eac3" or "opus" or "alac" or "flac" or "mp3",
            ContainerFormat.Mov => norm is "aac" or "ac3" or "eac3" or "alac" or "pcm" or "flac" or "mp3",
            _ => true
        };
    }

    public static bool MatchesSourceCodec(AudioCodecId passthruCodec, string? sourceCodecName)
    {
        if (string.IsNullOrWhiteSpace(sourceCodecName))
            return true;

        string family = NormalizeCodecFamily(sourceCodecName);
        AudioCodecDescriptor desc = GetDescriptor(passthruCodec);
        return desc.MatchingSourceCodecs.Contains(family, StringComparer.OrdinalIgnoreCase);
    }

    public static string NormalizeCodecFamily(string? codecName)
    {
        if (string.IsNullOrWhiteSpace(codecName))
            return string.Empty;

        string c = codecName.Trim().ToLowerInvariant();
        if (c.StartsWith("pcm_", StringComparison.Ordinal) || c == "pcm")
            return "pcm";
        if (c is "dts" or "dca")
            return "dts";
        if (c is "eac3" or "ec-3")
            return "eac3";
        if (c is "ac3" or "a52")
            return "ac3";
        if (c is "mlp" or "truehd")
            return "truehd";
        return c;
    }

    public static string FormatMixdownLabel(AudioMixdownMode mode) => mode switch
    {
        AudioMixdownMode.Auto => "Otomatik (Kaynak)",
        AudioMixdownMode.Mono => "Mono (1.0)",
        AudioMixdownMode.Stereo => "Stereo (2.0)",
        AudioMixdownMode.DolbyProLogicII => "Dolby Pro Logic II",
        AudioMixdownMode.Surround51 => "5.1 Surround",
        AudioMixdownMode.Surround71 => "7.1 Surround",
        _ => "Stereo (2.0)"
    };

    public static string FormatMixdownShort(AudioMixdownMode mode) => mode switch
    {
        AudioMixdownMode.Auto => "Oto",
        AudioMixdownMode.Mono => "Mono",
        AudioMixdownMode.Stereo => "Stereo",
        AudioMixdownMode.DolbyProLogicII => "DPL II",
        AudioMixdownMode.Surround51 => "5.1",
        AudioMixdownMode.Surround71 => "7.1",
        _ => "Stereo"
    };

    public static int GetMixdownChannelCount(AudioMixdownMode mode) => mode switch
    {
        AudioMixdownMode.Mono => 1,
        AudioMixdownMode.Stereo or AudioMixdownMode.DolbyProLogicII => 2,
        AudioMixdownMode.Surround51 => 6,
        AudioMixdownMode.Surround71 => 8,
        _ => 0
    };

    public static string FormatSampleRateLabel(int hz) => hz <= 0
        ? "Auto"
        : $"{hz / 1000.0:0.##} kHz";

    public static AudioCodecId FromLegacyAudioMode(AudioEncodeMode legacyMode, out int bitrateKbps)
    {
        switch (legacyMode)
        {
            case AudioEncodeMode.Copy:
                bitrateKbps = 0;
                return AudioCodecId.AutoPassthru;
            case AudioEncodeMode.Aac128:
                bitrateKbps = 128;
                return AudioCodecId.Aac;
            case AudioEncodeMode.Opus128:
                bitrateKbps = 128;
                return AudioCodecId.Opus;
            default:
                bitrateKbps = 192;
                return AudioCodecId.Aac;
        }
    }
}

public sealed class AudioTrackEncodeConfig : INotifyPropertyChanged
{
    private int _sourceStreamRelativeIndex;
    private string _sourceLabel = "Kanal #1";
    private string _sourceCodecName = string.Empty;
    private string? _sourceLanguage;
    private int _sourceChannels = 2;
    private string? _externalAudioPath;
    private AudioCodecId _codec = AudioCodecId.Aac;
    private int _bitrateKbps = 192;
    private AudioMixdownMode _mixdown = AudioMixdownMode.Stereo;
    private int _sampleRateHz;
    private double _drc;
    private double _gainDb;
    private string _trackName = string.Empty;

    public int SourceStreamRelativeIndex
    {
        get => _sourceStreamRelativeIndex;
        set { if (SetField(ref _sourceStreamRelativeIndex, value)) NotifyDisplayChanged(); }
    }

    public string SourceLabel
    {
        get => _sourceLabel;
        set { if (SetField(ref _sourceLabel, value)) NotifyDisplayChanged(); }
    }

    public string SourceCodecName
    {
        get => _sourceCodecName;
        set { if (SetField(ref _sourceCodecName, value)) NotifyDisplayChanged(); }
    }

    public string? SourceLanguage
    {
        get => _sourceLanguage;
        set { if (SetField(ref _sourceLanguage, value)) NotifyDisplayChanged(); }
    }

    public int SourceChannels
    {
        get => _sourceChannels;
        set { if (SetField(ref _sourceChannels, value)) NotifyDisplayChanged(); }
    }

    public string? ExternalAudioPath
    {
        get => _externalAudioPath;
        set { if (SetField(ref _externalAudioPath, value)) NotifyDisplayChanged(); }
    }

    public bool IsExternalTrack => !string.IsNullOrWhiteSpace(ExternalAudioPath) && File.Exists(ExternalAudioPath);

    public AudioCodecId Codec
    {
        get => _codec;
        set { if (SetField(ref _codec, value)) NotifyDisplayChanged(); }
    }

    public int BitrateKbps
    {
        get => _bitrateKbps;
        set { if (SetField(ref _bitrateKbps, value)) NotifyDisplayChanged(); }
    }

    public AudioMixdownMode Mixdown
    {
        get => _mixdown;
        set { if (SetField(ref _mixdown, value)) NotifyDisplayChanged(); }
    }

    public int SampleRateHz
    {
        get => _sampleRateHz;
        set { if (SetField(ref _sampleRateHz, value)) NotifyDisplayChanged(); }
    }

    public double Drc
    {
        get => _drc;
        set { if (SetField(ref _drc, Math.Clamp(Math.Round(value, 1), 0.0, 4.0))) NotifyDisplayChanged(); }
    }

    public double GainDb
    {
        get => _gainDb;
        set { if (SetField(ref _gainDb, Math.Clamp(Math.Round(value, 1), -20.0, 20.0))) NotifyDisplayChanged(); }
    }

    public string TrackName
    {
        get => _trackName;
        set { if (SetField(ref _trackName, value)) NotifyDisplayChanged(); }
    }

    public bool HasDspFilters =>
        !AudioCodecCatalog.GetDescriptor(Codec).IsPassthru &&
        (Drc >= 0.1 ||
         Math.Abs(GainDb) >= 0.1 ||
         Mixdown != AudioMixdownMode.Auto ||
         SampleRateHz > 0);

    public string HeaderDisplay
    {
        get
        {
            if (IsExternalTrack)
                return $"Harici • {Path.GetFileName(ExternalAudioPath)}";

            return string.IsNullOrWhiteSpace(SourceLabel)
                ? $"Kanal #{SourceStreamRelativeIndex + 1}"
                : SourceLabel;
        }
    }

    public string SummaryDisplay
    {
        get
        {
            AudioCodecDescriptor desc = AudioCodecCatalog.GetDescriptor(Codec);
            var parts = new List<string>(5);

            if (desc.SupportsBitrate && BitrateKbps > 0)
                parts.Add($"{desc.ShortName} {BitrateKbps}k");
            else
                parts.Add(desc.ShortName);

            if (!desc.IsPassthru)
            {
                parts.Add(AudioCodecCatalog.FormatMixdownShort(Mixdown));
                if (SampleRateHz > 0)
                    parts.Add(AudioCodecCatalog.FormatSampleRateLabel(SampleRateHz));
                if (Drc >= 0.1)
                    parts.Add($"DRC {Drc:0.0}");
                if (Math.Abs(GainDb) >= 0.1)
                    parts.Add(GainDb > 0 ? $"+{GainDb:0.#} dB" : $"{GainDb:0.#} dB");
            }

            if (!string.IsNullOrWhiteSpace(TrackName))
                parts.Add($"\"{TrackName.Trim()}\"");

            return string.Join(" • ", parts);
        }
    }

    public AudioTrackEncodeConfig Clone() => new()
    {
        SourceStreamRelativeIndex = SourceStreamRelativeIndex,
        SourceLabel = SourceLabel,
        SourceCodecName = SourceCodecName,
        SourceLanguage = SourceLanguage,
        SourceChannels = SourceChannels,
        ExternalAudioPath = ExternalAudioPath,
        Codec = Codec,
        BitrateKbps = BitrateKbps,
        Mixdown = Mixdown,
        SampleRateHz = SampleRateHz,
        Drc = Drc,
        GainDb = GainDb,
        TrackName = TrackName
    };

    public event PropertyChangedEventHandler? PropertyChanged;

    private bool SetField<T>(ref T field, T value, [CallerMemberName] string? propertyName = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value))
            return false;

        field = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
        return true;
    }

    private void NotifyDisplayChanged()
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsExternalTrack)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(HasDspFilters)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(HeaderDisplay)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(SummaryDisplay)));
    }
}

public sealed class AudioAutoSelectionRules
{
    public AudioTrackSelectionBehavior SelectionBehavior { get; set; } = AudioTrackSelectionBehavior.FirstMatching;

    /// <summary>
    /// Ordered ISO-639 language codes (e.g. "tur", "eng"). Empty or containing "any" matches all languages.
    /// </summary>
    public List<string> PreferredLanguages { get; set; } = ["tur", "eng"];

    public bool AutoPassthruAac { get; set; } = true;
    public bool AutoPassthruOpus { get; set; } = true;
    public bool AutoPassthruFlac { get; set; } = true;
    public bool AutoPassthruAlac { get; set; } = true;
    public bool AutoPassthruPcm { get; set; }
    public bool AutoPassthruAc3 { get; set; } = true;
    public bool AutoPassthruEac3 { get; set; } = true;
    public bool AutoPassthruDts { get; set; } = true;
    public bool AutoPassthruTrueHd { get; set; }

    public AudioCodecId FallbackEncoder { get; set; } = AudioCodecId.Aac;
    public int FallbackBitrateKbps { get; set; } = 192;
    public AudioMixdownMode FallbackMixdown { get; set; } = AudioMixdownMode.Stereo;
    public int FallbackSampleRateHz { get; set; }

    public bool IsSourceCodecAllowedForAutoPassthru(string? sourceCodecName, ContainerFormat container)
    {
        if (string.IsNullOrWhiteSpace(sourceCodecName))
            return false;

        if (!AudioCodecCatalog.CanSourceCodecPassthruInContainer(sourceCodecName, container))
            return false;

        string family = AudioCodecCatalog.NormalizeCodecFamily(sourceCodecName);
        return family switch
        {
            "aac" => AutoPassthruAac,
            "opus" => AutoPassthruOpus,
            "flac" => AutoPassthruFlac,
            "alac" => AutoPassthruAlac,
            "pcm" => AutoPassthruPcm,
            "ac3" => AutoPassthruAc3,
            "eac3" => AutoPassthruEac3,
            "dts" => AutoPassthruDts,
            "truehd" => AutoPassthruTrueHd,
            _ => false
        };
    }

    public AudioCodecId ResolveSafeFallbackEncoder(ContainerFormat container)
    {
        AudioCodecId candidate = FallbackEncoder;
        AudioCodecDescriptor desc = AudioCodecCatalog.GetDescriptor(candidate);
        if (desc.IsPassthru || !AudioCodecCatalog.IsCodecCompatibleWithContainer(candidate, container))
        {
            return container == ContainerFormat.WebM
                ? AudioCodecId.Opus
                : AudioCodecId.Aac;
        }

        return candidate;
    }

    public List<AudioTrackEncodeConfig> BuildTracksForStreams(
        IReadOnlyList<MediaStreamInfo> streams,
        ContainerFormat container,
        AudioCodecId defaultCodec,
        int defaultBitrateKbps)
    {
        var result = new List<AudioTrackEncodeConfig>();
        if (streams.Count == 0)
            return result;

        List<int> selectedIndices = SelectStreamIndices(streams);
        if (selectedIndices.Count == 0)
            selectedIndices.Add(0);

        AudioCodecDescriptor chosenDesc = AudioCodecCatalog.GetDescriptor(defaultCodec);
        bool isPassthruDefault = chosenDesc.IsPassthru;

        foreach (int relIdx in selectedIndices)
        {
            MediaStreamInfo s = streams[relIdx];
            AudioCodecId trackCodec = defaultCodec;
            int trackBitrate = defaultBitrateKbps > 0 ? defaultBitrateKbps : chosenDesc.DefaultBitrateKbps;
            AudioMixdownMode mixdown = isPassthruDefault ? AudioMixdownMode.Auto : FallbackMixdown;
            int sampleRate = isPassthruDefault ? 0 : FallbackSampleRateHz;

            if (!AudioCodecCatalog.IsCodecCompatibleWithContainer(trackCodec, container))
            {
                trackCodec = ResolveSafeFallbackEncoder(container);
                trackBitrate = FallbackBitrateKbps > 0
                    ? FallbackBitrateKbps
                    : AudioCodecCatalog.GetDescriptor(trackCodec).DefaultBitrateKbps;
            }

            result.Add(new AudioTrackEncodeConfig
            {
                SourceStreamRelativeIndex = relIdx,
                SourceLabel = FormatStreamSourceLabel(s, relIdx),
                SourceCodecName = s.CodecName,
                SourceLanguage = s.Language,
                SourceChannels = s.Channels > 0 ? s.Channels : 2,
                Codec = trackCodec,
                BitrateKbps = trackBitrate,
                Mixdown = mixdown,
                SampleRateHz = sampleRate,
                Drc = 0.0,
                GainDb = 0.0,
                TrackName = s.Title ?? string.Empty
            });
        }

        return result;
    }

    private List<int> SelectStreamIndices(IReadOnlyList<MediaStreamInfo> streams)
    {
        if (SelectionBehavior == AudioTrackSelectionBehavior.AllTracks)
            return Enumerable.Range(0, streams.Count).ToList();

        List<string> prefs = PreferredLanguages
            .Select(l => l.Trim().ToLowerInvariant())
            .Where(l => !string.IsNullOrEmpty(l))
            .ToList();

        bool matchAny = prefs.Count == 0 || prefs.Contains("any") || prefs.Contains("*");
        if (matchAny)
        {
            return SelectionBehavior == AudioTrackSelectionBehavior.FirstMatching
                ? [0]
                : Enumerable.Range(0, streams.Count).ToList();
        }

        var matched = new List<int>();
        foreach (string pref in prefs)
        {
            for (int i = 0; i < streams.Count; i++)
            {
                if (matched.Contains(i))
                    continue;

                if (LanguageMatches(streams[i].Language, pref))
                {
                    matched.Add(i);
                    if (SelectionBehavior == AudioTrackSelectionBehavior.FirstMatching)
                        return matched;
                }
            }
        }

        if (matched.Count == 0)
            matched.Add(0);

        return matched;
    }

    public static bool LanguageMatches(string? streamLang, string pref)
    {
        if (string.IsNullOrWhiteSpace(streamLang))
            return pref is "und" or "any" or "*";

        string normStream = NormalizeLanguageCode(streamLang);
        string normPref = NormalizeLanguageCode(pref);
        return string.Equals(normStream, normPref, StringComparison.OrdinalIgnoreCase);
    }

    public static string NormalizeLanguageCode(string code)
    {
        string c = code.Trim().ToLowerInvariant();
        return c switch
        {
            "tr" or "tur" or "türkçe" or "turkish" => "tur",
            "en" or "eng" or "english" or "ingilizce" => "eng",
            "de" or "deu" or "ger" or "german" => "deu",
            "fr" or "fra" or "fre" or "french" => "fra",
            "es" or "spa" or "spanish" => "spa",
            "ja" or "jpn" or "japanese" => "jpn",
            "ru" or "rus" or "russian" => "rus",
            "ar" or "ara" or "arabic" => "ara",
            "it" or "ita" or "italian" => "ita",
            "ko" or "kor" or "korean" => "kor",
            "zh" or "zho" or "chi" or "chinese" => "zho",
            _ => c
        };
    }

    public static string FormatStreamSourceLabel(MediaStreamInfo s, int relativeIndex)
    {
        string lang = string.IsNullOrWhiteSpace(s.Language) ? string.Empty : $" [{s.Language.ToUpperInvariant()}]";
        string ch = s.Channels switch
        {
            1 => "Mono",
            2 => "2.0",
            6 => "5.1",
            8 => "7.1",
            > 0 => $"{s.Channels}ch",
            _ => ""
        };
        string chPart = string.IsNullOrEmpty(ch) ? string.Empty : $" {ch}";
        return $"#{relativeIndex + 1}{lang} • {s.CodecName.ToUpperInvariant()}{chPart}";
    }

    public string FormatPreferredLanguagesCsv() =>
        PreferredLanguages.Count > 0 ? string.Join(", ", PreferredLanguages) : "any";

    public void ParsePreferredLanguagesCsv(string? csv)
    {
        PreferredLanguages = string.IsNullOrWhiteSpace(csv)
            ? []
            : csv.Split([',', ';', ' '], StringSplitOptions.RemoveEmptyEntries)
                 .Select(NormalizeLanguageCode)
                 .Distinct(StringComparer.OrdinalIgnoreCase)
                 .ToList();
    }

    public AudioAutoSelectionRules Clone() => new()
    {
        SelectionBehavior = SelectionBehavior,
        PreferredLanguages = [.. PreferredLanguages],
        AutoPassthruAac = AutoPassthruAac,
        AutoPassthruOpus = AutoPassthruOpus,
        AutoPassthruFlac = AutoPassthruFlac,
        AutoPassthruAlac = AutoPassthruAlac,
        AutoPassthruPcm = AutoPassthruPcm,
        AutoPassthruAc3 = AutoPassthruAc3,
        AutoPassthruEac3 = AutoPassthruEac3,
        AutoPassthruDts = AutoPassthruDts,
        AutoPassthruTrueHd = AutoPassthruTrueHd,
        FallbackEncoder = FallbackEncoder,
        FallbackBitrateKbps = FallbackBitrateKbps,
        FallbackMixdown = FallbackMixdown,
        FallbackSampleRateHz = FallbackSampleRateHz
    };
}

public sealed class ChapterMarker : INotifyPropertyChanged
{
    private int _index = 1;
    private double _startSeconds;
    private double _endSeconds;
    private string _title = string.Empty;

    public int Index
    {
        get => _index;
        set
        {
            if (_index == value) return;
            _index = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(IndexLabel));
        }
    }

    public double StartSeconds
    {
        get => _startSeconds;
        set
        {
            double clamped = Math.Max(0, value);
            if (Math.Abs(_startSeconds - clamped) < 0.0005) return;
            _startSeconds = clamped;
            OnPropertyChanged();
            OnPropertyChanged(nameof(StartTimecode));
        }
    }

    public double EndSeconds
    {
        get => _endSeconds;
        set
        {
            double clamped = Math.Max(0, value);
            if (Math.Abs(_endSeconds - clamped) < 0.0005) return;
            _endSeconds = clamped;
            OnPropertyChanged();
            OnPropertyChanged(nameof(EndTimecode));
        }
    }

    public string Title
    {
        get => _title;
        set
        {
            string val = value ?? string.Empty;
            if (_title == val) return;
            _title = val;
            OnPropertyChanged();
        }
    }

    public string IndexLabel => $"#{Index}";
    public string StartTimecode => FormatTimestamp(StartSeconds);
    public string EndTimecode => FormatTimestamp(EndSeconds);

    public static string FormatTimestamp(double seconds)
    {
        if (double.IsNaN(seconds) || double.IsInfinity(seconds) || seconds < 0)
            return "00:00:00.000";

        TimeSpan ts = TimeSpan.FromSeconds(seconds);
        return $"{(int)ts.TotalHours:00}:{ts.Minutes:00}:{ts.Seconds:00}.{ts.Milliseconds:000}";
    }

    public static bool TryParseTimestamp(string? raw, out double seconds)
    {
        seconds = 0;
        if (string.IsNullOrWhiteSpace(raw))
            return false;

        string s = raw.Trim().Replace(',', '.');
        string[] parts = s.Split(':');

        if (parts.Length == 3 &&
            int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out int h) &&
            int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out int m) &&
            double.TryParse(parts[2], NumberStyles.Float, CultureInfo.InvariantCulture, out double sec) &&
            h >= 0 && m >= 0 && sec >= 0)
        {
            seconds = h * 3600.0 + m * 60.0 + sec;
            return true;
        }

        if (parts.Length == 2 &&
            int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out int m2) &&
            double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out double sec2) &&
            m2 >= 0 && sec2 >= 0)
        {
            seconds = m2 * 60.0 + sec2;
            return true;
        }

        if (parts.Length == 1 &&
            double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out double plain) &&
            plain >= 0)
        {
            seconds = plain;
            return true;
        }

        return false;
    }

    public ChapterMarker Clone() => new()
    {
        Index = Index,
        StartSeconds = StartSeconds,
        EndSeconds = EndSeconds,
        Title = Title
    };

    public event PropertyChangedEventHandler? PropertyChanged;

    private void OnPropertyChanged([CallerMemberName] string? propertyName = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
}

public sealed class ChapterOptions
{
    public bool IncludeChapters { get; set; } = true;
    public bool HasCustomChapters { get; set; }
    public List<ChapterMarker> Chapters { get; set; } = [];

    public bool ShouldWriteCustomMetadata => IncludeChapters && HasCustomChapters && Chapters.Count > 0;

    public string BuildSummaryText()
    {
        if (!IncludeChapters)
            return "Kapalı (Bölümler kaldırılır)";

        if (Chapters.Count > 0)
            return HasCustomChapters
                ? $"{Chapters.Count} bölüm (Özel)"
                : $"{Chapters.Count} bölüm (Kaynak)";

        return "Açık (Kaynak korunur)";
    }

    public void Reset()
    {
        IncludeChapters = true;
        HasCustomChapters = false;
        Chapters.Clear();
    }

    public ChapterOptions Clone() => new()
    {
        IncludeChapters = IncludeChapters,
        HasCustomChapters = HasCustomChapters,
        Chapters = Chapters.Select(c => c.Clone()).ToList()
    };
}
