using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.IO;
using System.Runtime.CompilerServices;
using VideoTools.Core;
using VideoTools.Models;

namespace VideoTools.ViewModels;

public sealed class MergeClipItem : INotifyPropertyChanged
{
    private int _orderIndex;
    private MediaInfo? _mediaInfo;
    private bool _isProbing = true;
    private bool _isCompatibleWithFirst = true;

    public Guid Id { get; } = Guid.NewGuid();
    public string FilePath { get; }
    public string FileName { get; }
    public string FolderPath { get; }

    public MergeClipItem(string filePath)
    {
        FilePath = filePath;
        FileName = Path.GetFileName(filePath);
        FolderPath = Path.GetDirectoryName(filePath) ?? string.Empty;
    }

    public int OrderIndex
    {
        get => _orderIndex;
        set
        {
            if (_orderIndex == value) return;
            _orderIndex = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(OrderLabel));
            OnPropertyChanged(nameof(CompatibilityBadgeText));
            OnPropertyChanged(nameof(CompatibilityKind));
        }
    }

    public string OrderLabel => $"#{OrderIndex}";

    public MediaInfo? MediaInfo
    {
        get => _mediaInfo;
        set
        {
            _mediaInfo = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(ResolutionText));
            OnPropertyChanged(nameof(CodecFpsText));
            OnPropertyChanged(nameof(AudioText));
            OnPropertyChanged(nameof(DurationText));
            OnPropertyChanged(nameof(FileSizeText));
            OnPropertyChanged(nameof(CompatibilityBadgeText));
            OnPropertyChanged(nameof(CompatibilityKind));
        }
    }

    public bool IsProbing
    {
        get => _isProbing;
        set
        {
            if (_isProbing == value) return;
            _isProbing = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(ResolutionText));
            OnPropertyChanged(nameof(CodecFpsText));
            OnPropertyChanged(nameof(AudioText));
            OnPropertyChanged(nameof(DurationText));
            OnPropertyChanged(nameof(CompatibilityBadgeText));
            OnPropertyChanged(nameof(CompatibilityKind));
        }
    }

    public bool IsCompatibleWithFirst
    {
        get => _isCompatibleWithFirst;
        set
        {
            if (_isCompatibleWithFirst == value) return;
            _isCompatibleWithFirst = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(CompatibilityBadgeText));
            OnPropertyChanged(nameof(CompatibilityKind));
        }
    }

    public string ResolutionText => IsProbing
        ? "Analiz..."
        : MediaInfo?.ResolutionText ?? "--";

    public string CodecFpsText
    {
        get
        {
            if (IsProbing) return "Taranıyor...";
            if (MediaInfo is null) return "--";
            string codec = MediaInfo.VideoCodec.ToUpperInvariant();
            string fps = MediaInfo.Fps > 0 ? $"{MediaInfo.Fps:0.##} fps" : "--";
            return $"{codec} • {fps}";
        }
    }

    public string AudioText
    {
        get
        {
            if (IsProbing) return "--";
            if (MediaInfo is null) return "--";
            MediaStreamInfo? audio = MediaInfo.AudioStreams.FirstOrDefault();
            if (audio is null) return "Sessiz";
            string ch = audio.Channels > 0 ? $"{audio.Channels}ch" : string.Empty;
            string khz = audio.SampleRate > 0 ? $"{audio.SampleRate / 1000.0:0.#}kHz" : string.Empty;
            string extra = string.Join(" ", new[] { ch, khz }.Where(s => !string.IsNullOrEmpty(s)));
            return string.IsNullOrEmpty(extra)
                ? audio.CodecName.ToUpperInvariant()
                : $"{audio.CodecName.ToUpperInvariant()} {extra}";
        }
    }

    public string DurationText
    {
        get
        {
            if (MediaInfo is null || MediaInfo.DurationSeconds <= 0)
                return "--:--";

            TimeSpan ts = TimeSpan.FromSeconds(MediaInfo.DurationSeconds);
            return ts.TotalHours >= 1
                ? $"{(int)ts.TotalHours:00}:{ts.Minutes:00}:{ts.Seconds:00}"
                : $"{ts.Minutes:00}:{ts.Seconds:00}.{ts.Milliseconds / 100}";
        }
    }

    public string FileSizeText
    {
        get
        {
            long bytes = MediaInfo?.FileSizeBytes ?? (File.Exists(FilePath) ? new FileInfo(FilePath).Length : 0);
            return FormatFileSize(bytes);
        }
    }

    public string CompatibilityBadgeText
    {
        get
        {
            if (IsProbing) return "Analiz...";
            if (OrderIndex == 1) return "Referans";
            return IsCompatibleWithFirst ? "Uyumlu" : "Farklı Format";
        }
    }

    public string CompatibilityKind
    {
        get
        {
            if (IsProbing) return "Probing";
            if (OrderIndex == 1) return "Reference";
            return IsCompatibleWithFirst ? "Match" : "Mismatch";
        }
    }

    public static string FormatFileSize(long bytes)
    {
        if (bytes <= 0) return "--";
        double mb = bytes / (1024.0 * 1024.0);
        if (mb >= 1024.0)
            return $"{mb / 1024.0:0.00} GB";
        if (mb >= 1.0)
            return $"{mb:0.0} MB";
        return $"{bytes / 1024.0:0} KB";
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    private void OnPropertyChanged([CallerMemberName] string? propertyName = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
}

public sealed class MergeViewModel : INotifyPropertyChanged
{
    private MergeCompatibilityReport _compatibility;
    private MergeMode _selectedMode = MergeMode.Auto;
    private HardwareAcceleratorInfo? _hardware;
    private EncodePreset _reencodePreset = EncodePreset.BuiltInPresets[0].Clone();

    public ObservableCollection<MergeClipItem> Clips { get; } = [];

    public event PropertyChangedEventHandler? PropertyChanged;
    public event EventHandler? StateChanged;

    public MergeViewModel()
    {
        _compatibility = MergeService.AnalyzeCompatibility([]);
        Clips.CollectionChanged += Clips_CollectionChanged;
    }

    public MergeCompatibilityReport Compatibility => _compatibility;
    public bool HasClips => Clips.Count > 0;
    public bool IsEmpty => Clips.Count == 0;
    public bool CanMerge => Clips.Count >= 2;
    public int ClipCount => Clips.Count;

    public bool WillUseLossless =>
        CanMerge && MergeService.ShouldUseLosslessConcat(_selectedMode, _compatibility);

    public string HeaderSummaryText
    {
        get
        {
            if (Clips.Count == 0)
                return "Birleştirmek için en az 2 video klibi ekleyin veya sürükleyip bırakın";

            TimeSpan dur = TimeSpan.FromSeconds(Math.Max(0, _compatibility.TotalDurationSeconds));
            string durStr = dur.TotalHours >= 1
                ? $"{(int)dur.TotalHours:00}:{dur.Minutes:00}:{dur.Seconds:00}"
                : $"{dur.Minutes:00}:{dur.Seconds:00}";
            string sizeStr = MergeClipItem.FormatFileSize(_compatibility.TotalSizeBytes);

            return $"{Clips.Count} klip • Toplam süre {durStr} • {sizeStr}";
        }
    }

    public string CompatibilityBannerKind
    {
        get
        {
            if (!CanMerge || !_compatibility.AllClipsProbed)
                return "Neutral";

            if (WillUseLossless)
                return _compatibility.CanLosslessConcat ? "Lossless" : "Warning";

            ResolvedEncoderInfo resolved = _reencodePreset.ResolveEncoder(_hardware);
            return resolved.IsHardwareAccelerated ? "Gpu" : "Cpu";
        }
    }

    public string CompatibilityBannerTitle
    {
        get
        {
            if (Clips.Count == 0)
                return "Klip Bekleniyor";
            if (Clips.Count == 1)
                return "1 Klip Eklendi • En Az 1 Klip Daha Ekleyin";
            if (!_compatibility.AllClipsProbed)
                return "Klipler Analiz Ediliyor...";

            if (WillUseLossless)
            {
                return _compatibility.CanLosslessConcat
                    ? "Kayıpsız Concat Hazır (-c copy)"
                    : "Zorunlu Kayıpsız Mod (Format Uyuşmazlığı Var)";
            }

            ResolvedEncoderInfo resolved = _reencodePreset.ResolveEncoder(_hardware);
            return resolved.IsHardwareAccelerated
                ? $"GPU Ölçekleyerek Birleştirme ({resolved.ShortBadge})"
                : "CPU Ölçekleyerek Birleştirme";
        }
    }

    public string CompatibilityBannerDetail
    {
        get
        {
            if (Clips.Count < 2)
                return "Aynı formattaki klipler saniyeler içinde kayıpsız birleştirilir; farklı formatlar otomatik GPU ile ölçeklenir.";

            if (!_compatibility.AllClipsProbed)
                return "FFprobe ile çözünürlük, kodek, FPS ve ses akışları karşılaştırılıyor...";

            if (_compatibility.CanLosslessConcat)
            {
                return WillUseLossless
                    ? $"Tüm klipler uyumlu ({_compatibility.RecommendedWidth}×{_compatibility.RecommendedHeight} • {_compatibility.RecommendedFps:0.##} fps). Yeniden kodlama olmadan birleştirilecek."
                    : "Tüm klipler kayıpsız birleştirmeye uygun, ancak Yeniden Kodla modu seçili.";
            }

            string mismatch = string.Join(" • ", _compatibility.MismatchReasons);
            return WillUseLossless
                ? $"Uyarı: {mismatch}. Kayıpsız concat bozulmaya yol açabilir."
                : $"{mismatch}. Ortak çözünürlük ve FPS'e ölçeklenerek birleştirilecek.";
        }
    }

    public void UpdateExecutionContext(MergeMode mode, EncodePreset preset, HardwareAcceleratorInfo? hardware)
    {
        _selectedMode = mode;
        _reencodePreset = preset.Clone();
        _hardware = hardware;
        NotifyStateChanged(raiseEvent: false);
    }

    public async Task AddFilesAsync(IEnumerable<string> filePaths, CancellationToken cancellationToken = default)
    {
        var addedItems = new List<MergeClipItem>();

        foreach (string path in filePaths)
        {
            if (!File.Exists(path))
                continue;

            var item = new MergeClipItem(path);
            Clips.Add(item);
            addedItems.Add(item);
        }

        if (addedItems.Count == 0)
            return;

        ReevaluateAll();

        foreach (MergeClipItem item in addedItems)
        {
            if (cancellationToken.IsCancellationRequested)
                break;

            try
            {
                MediaInfo? info = await FFprobeService.ProbeMediaAsync(item.FilePath, cancellationToken);
                if (!Clips.Contains(item))
                    continue;

                item.MediaInfo = info;
                item.IsProbing = false;
                ReevaluateAll();
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch
            {
                item.IsProbing = false;
                ReevaluateAll();
            }
        }
    }

    public void AddProbedFile(string filePath, MediaInfo? existingInfo)
    {
        if (!File.Exists(filePath))
            return;

        var item = new MergeClipItem(filePath)
        {
            MediaInfo = existingInfo,
            IsProbing = existingInfo is null
        };
        Clips.Add(item);
        ReevaluateAll();

        if (existingInfo is null)
        {
            _ = ProbeSingleAsync(item);
        }
    }

    private async Task ProbeSingleAsync(MergeClipItem item)
    {
        try
        {
            MediaInfo? info = await FFprobeService.ProbeMediaAsync(item.FilePath);
            if (!Clips.Contains(item))
                return;

            item.MediaInfo = info;
            item.IsProbing = false;
            ReevaluateAll();
        }
        catch
        {
            item.IsProbing = false;
            ReevaluateAll();
        }
    }

    public void MoveUp(MergeClipItem item)
    {
        int idx = Clips.IndexOf(item);
        if (idx <= 0) return;
        Clips.Move(idx, idx - 1);
        ReevaluateAll();
    }

    public void MoveDown(MergeClipItem item)
    {
        int idx = Clips.IndexOf(item);
        if (idx < 0 || idx >= Clips.Count - 1) return;
        Clips.Move(idx, idx + 1);
        ReevaluateAll();
    }

    public void Remove(MergeClipItem item)
    {
        if (Clips.Remove(item))
            ReevaluateAll();
    }

    public void Clear()
    {
        if (Clips.Count == 0) return;
        Clips.Clear();
        ReevaluateAll();
    }

    public IReadOnlyList<MergeClipSource> ToClipSources()
        => Clips.Select(c => new MergeClipSource(c.FilePath, c.MediaInfo)).ToList();

    private void Clips_CollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        ReevaluateAll();
    }

    private void ReevaluateAll()
    {
        MediaInfo? firstInfo = Clips.Count > 0 ? Clips[0].MediaInfo : null;

        for (int i = 0; i < Clips.Count; i++)
        {
            Clips[i].OrderIndex = i + 1;
            Clips[i].IsCompatibleWithFirst = i == 0 || MergeService.IsClipCompatibleWithFirst(firstInfo, Clips[i].MediaInfo);
        }

        _compatibility = MergeService.AnalyzeCompatibility(ToClipSources());
        NotifyStateChanged(raiseEvent: true);
    }

    private void NotifyStateChanged(bool raiseEvent)
    {
        OnPropertyChanged(nameof(Compatibility));
        OnPropertyChanged(nameof(HasClips));
        OnPropertyChanged(nameof(IsEmpty));
        OnPropertyChanged(nameof(CanMerge));
        OnPropertyChanged(nameof(ClipCount));
        OnPropertyChanged(nameof(WillUseLossless));
        OnPropertyChanged(nameof(HeaderSummaryText));
        OnPropertyChanged(nameof(CompatibilityBannerKind));
        OnPropertyChanged(nameof(CompatibilityBannerTitle));
        OnPropertyChanged(nameof(CompatibilityBannerDetail));
        if (raiseEvent)
            StateChanged?.Invoke(this, EventArgs.Empty);
    }

    private void OnPropertyChanged([CallerMemberName] string? propertyName = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
}
