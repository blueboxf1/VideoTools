using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text;
using VideoTools.Core;
using VideoTools.Models;

namespace VideoTools.ViewModels;

public enum QueueJobType
{
    Convert,
    LosslessCut,
    Merge,
    Split
}

public enum QueueItemStatus
{
    Pending,
    Running,
    Completed,
    Failed,
    Cancelled
}

public sealed class QueueItem : INotifyPropertyChanged
{
    private const int MaxJobLogChars = 160_000;

    private readonly object _logSync = new();
    private readonly StringBuilder _logBuilder = new();

    private QueueItemStatus _status = QueueItemStatus.Pending;
    private double _progressPercent;
    private string _telemetryText = "Bekliyor";
    private string? _errorDetails;
    private bool _isSelected;
    private string _activityLogText = string.Empty;

    private DateTime? _startTime;
    private DateTime? _endTime;
    private TimeSpan _encodeDuration;
    private TimeSpan _pausedDuration;
    private double _averageSpeed;
    private double _averageFps;
    private double _sourceDurationSeconds;
    private double _outputDurationSeconds;
    private long _sourceSizeBytes;
    private long _outputSizeBytes;
    private IReadOnlyList<string> _producedOutputFiles = [];

    public Guid Id { get; } = Guid.NewGuid();
    public QueueJobType JobType { get; init; }
    public string Title { get; init; } = string.Empty;
    public string InputFilePath { get; init; } = string.Empty;
    public string OutputPath { get; init; } = string.Empty;
    public string OutputDisplayName { get; init; } = string.Empty;
    public string SummaryText { get; init; } = string.Empty;
    public string ModeBadgeText { get; init; } = string.Empty;
    public string ModeBadgeKind { get; init; } = "Gpu"; // "Lossless", "Gpu", "Cpu"
    public double DurationSeconds { get; set; }

    // Execution payloads
    public EncodePreset? Preset { get; init; }
    public HardwareAcceleratorInfo? Hardware { get; init; }
    public CutSegment? TrimSegment { get; init; }
    public IReadOnlyList<CutSegment>? CutSegments { get; init; }
    public bool MergeSegments { get; init; }
    public VideoCutOptions? CutOptions { get; init; }
    public IReadOnlyList<MergeClipSource>? MergeClips { get; init; }
    public MergeOptions? MergeOptions { get; init; }
    public SplitOptions? SplitOptions { get; init; }
    public MediaInfo? MediaInfoSnapshot { get; init; }
    public VideoTransformOptions? VideoTransform { get; init; }
    public AudioStreamOptions? AudioOptions { get; init; }
    public ChapterOptions? ChapterOptions { get; init; }
    public int SourceWidth { get; set; }
    public int SourceHeight { get; set; }
    public double SourceFps { get; set; }

    public bool IsSelected
    {
        get => _isSelected;
        set
        {
            if (_isSelected == value) return;
            _isSelected = value;
            OnPropertyChanged();
        }
    }

    public QueueItemStatus Status
    {
        get => _status;
        set
        {
            if (_status == value) return;
            _status = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(StatusText));
            OnPropertyChanged(nameof(StatusKey));
            OnPropertyChanged(nameof(CanRemove));
            OnPropertyChanged(nameof(CanRetry));
            OnPropertyChanged(nameof(EndTimeText));
            OnPropertyChanged(nameof(HasOutputLocation));
        }
    }

    public string StatusKey => _status.ToString();

    public string StatusText => _status switch
    {
        QueueItemStatus.Pending => "Bekliyor",
        QueueItemStatus.Running => "İşleniyor",
        QueueItemStatus.Completed => "Tamamlandı",
        QueueItemStatus.Failed => "Hata",
        QueueItemStatus.Cancelled => "İptal Edildi",
        _ => "Bekliyor"
    };

    public bool CanRemove => _status != QueueItemStatus.Running;
    public bool CanRetry => _status is QueueItemStatus.Failed or QueueItemStatus.Cancelled;

    public double ProgressPercent
    {
        get => _progressPercent;
        set
        {
            double clamped = Math.Clamp(value, 0, 100);
            if (Math.Abs(_progressPercent - clamped) < 0.05) return;
            _progressPercent = clamped;
            OnPropertyChanged();
        }
    }

    public string TelemetryText
    {
        get => _telemetryText;
        set
        {
            if (_telemetryText == value) return;
            _telemetryText = value;
            OnPropertyChanged();
        }
    }

    public string? ErrorDetails
    {
        get => _errorDetails;
        set
        {
            if (_errorDetails == value) return;
            _errorDetails = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(HasError));
        }
    }

    public bool HasError => !string.IsNullOrWhiteSpace(_errorDetails);

    // ─── Summary Inspector Properties ───

    public string JobTypeText => JobType switch
    {
        QueueJobType.Convert => "Format Dönüştürme",
        QueueJobType.LosslessCut => CutOptions?.Mode switch
        {
            CutAccuracyMode.SmartCut => "Akıllı Hızlı Kesim",
            CutAccuracyMode.KeyframeCopy => "Kayıpsız Kesim",
            _ => "Tam Kare Kesim"
        },
        QueueJobType.Merge => "Video Birleştirme",
        QueueJobType.Split => "Otomatik Bölme",
        _ => "İşlem"
    };

    public string PresetNameText => JobType switch
    {
        QueueJobType.Convert => Preset is not null
            ? $"{Preset.Name} ({Preset.ContainerDisplayName})"
            : "Özel Dönüştürme",
        QueueJobType.LosslessCut => CutOptions?.Mode switch
        {
            CutAccuracyMode.SmartCut => "Akıllı Hızlı (İlk GOP Yeniden Kodla)",
            CutAccuracyMode.KeyframeCopy => "Stream Copy (Keyframe Hizalı)",
            _ => CutOptions?.Hardware is { IsHardwareAccelerated: true } hw
                ? $"Tam Kare ({hw.ShortBadge})"
                : "Tam Kare (CPU)"
        },
        QueueJobType.Merge => MergeOptions is not null && ModeBadgeKind != "Lossless"
            ? $"Ölçekle • {MergeOptions.ReencodePreset.Name}"
            : "Stream Copy Concat",
        QueueJobType.Split => SplitOptions?.BuildSummaryText() ?? "Otomatik Bölme",
        _ => "--"
    };

    public string SourceInfoText
    {
        get
        {
            if (JobType == QueueJobType.Merge && MergeClips is { Count: > 0 })
                return $"{MergeClips.Count} video klibi ({Path.GetFileName(MergeClips[0].FilePath)} + {MergeClips.Count - 1})";

            if (string.IsNullOrWhiteSpace(InputFilePath))
                return "--";

            return Path.GetFileName(InputFilePath);
        }
    }

    public string VideoDetailText
    {
        get
        {
            if (JobType == QueueJobType.Convert && Preset is not null)
            {
                ResolvedEncoderInfo resolved = Preset.ResolveEncoder(Hardware);
                VideoEncoderDescriptor desc = VideoEncoderCatalog.GetDescriptor(resolved.EncoderId);

                var parts = new List<string> { $"{desc.DisplayName} ({resolved.VideoEncoder})" };

                if (desc.SupportsRateControl)
                {
                    string rateText = Preset.RateControl switch
                    {
                        RateControlMode.ConstantQuality => $"{desc.QualityLabel} {Preset.QualityValue}",
                        RateControlMode.AverageBitrate => $"{Preset.AverageBitrateKbps} kbps",
                        RateControlMode.TargetFileSize => $"Hedef {Preset.TargetSizeMb:0.#} MB",
                        _ => $"{desc.QualityLabel} {Preset.QualityValue}"
                    };
                    if (Preset.ShouldUseTwoPass(Hardware))
                        rateText += Preset.TurboFirstPass ? " • 2-Pass Turbo" : " • 2-Pass";
                    parts.Add(rateText);
                }

                if (desc.SupportsPresets)
                {
                    int idx = Preset.ResolvePresetIndex(desc);
                    parts.Add($"Preset: {desc.Presets[idx]}");
                }

                string fpsStr = Preset.TargetFps > 0.1 ? $"{Preset.TargetFps:0.###} fps" : "Kaynak FPS";
                string fpsMode = Preset.FpsMode switch
                {
                    FrameRateMode.Cfr => "CFR",
                    FrameRateMode.Vfr => "VFR",
                    _ => "Oto"
                };
                parts.Add($"{fpsStr} ({fpsMode})");

                if (TrimSegment is not null)
                    parts.Add($"Aralık {FormatClock(TrimSegment.StartSeconds)}–{FormatClock(TrimSegment.EndSeconds)}");

                return string.Join(" • ", parts);
            }

            if (JobType == QueueJobType.LosslessCut)
            {
                int count = CutSegments?.Count ?? 0;
                string segDesc = count <= 1
                    ? "1 segment"
                    : MergeSegments
                        ? $"{count} segment (Tek dosya)"
                        : $"{count} segment (Ayrı dosyalar)";
                string dirLabel = CutOptions?.RemoveSelectedMode == true ? " • Çıkarma Modu" : string.Empty;
                string modeDesc = CutOptions?.Mode switch
                {
                    CutAccuracyMode.SmartCut => "Akıllı Hızlı Kesim",
                    CutAccuracyMode.KeyframeCopy => "Kayıpsız Stream Copy (-c copy)",
                    _ => "Tam Kare Hassas Kesim"
                };
                return $"{modeDesc}{dirLabel} • {segDesc}";
            }

            if (JobType == QueueJobType.Merge)
                return SummaryText;

            if (JobType == QueueJobType.Split)
                return $"Kayıpsız Stream Copy • {SplitOptions?.BuildSummaryText() ?? "Otomatik böl"}";

            return SummaryText;
        }
    }

    public string DimensionsDetailText
    {
        get
        {
            if (JobType == QueueJobType.Convert && Preset is not null)
            {
                if (SourceWidth > 0 && SourceHeight > 0)
                {
                    VideoTransformOptions vt = VideoTransform ?? new VideoTransformOptions();
                    ComputedDimensions dims = vt.ComputeDimensions(
                        SourceWidth,
                        SourceHeight,
                        Preset.TargetWidth,
                        Preset.TargetHeight,
                        Preset.OptimalSize,
                        Preset.AllowUpscaling);

                    var notes = new List<string>();
                    if (vt.HasCrop) notes.Add($"Kırp {dims.CroppedWidth}×{dims.CroppedHeight}");
                    if (vt.HasBorders) notes.Add($"Dolgu {vt.BorderColorHex}");
                    int rot = VideoTransformOptions.NormalizeRotation(vt.RotationDegrees);
                    if (rot != 0) notes.Add($"{rot}°");
                    if (vt.FlipHorizontal) notes.Add("Yatay Çevir");
                    if (vt.FlipVertical) notes.Add("Dikey Çevir");

                    string suffix = notes.Count > 0 ? $" ({string.Join(", ", notes)})" : string.Empty;
                    return $"{SourceWidth}×{SourceHeight} → {dims.FinalWidth}×{dims.FinalHeight}{suffix}";
                }

                string limit = Preset.TargetWidth > 0 && Preset.TargetHeight > 0
                    ? $"Limit {Preset.TargetWidth}×{Preset.TargetHeight}"
                    : Preset.TargetHeight > 0
                        ? $"Limit {Preset.TargetHeight}p"
                        : "Kaynak çözünürlük";

                if (VideoTransform?.HasAnyTransform == true)
                    return $"{limit} • {VideoTransform.BuildSummaryText()}";

                return limit;
            }

            if (JobType == QueueJobType.Merge && MergeOptions is not null && ModeBadgeKind != "Lossless")
            {
                return MergeOptions.TargetWidth > 0 && MergeOptions.TargetHeight > 0
                    ? $"{MergeOptions.TargetWidth}×{MergeOptions.TargetHeight} ({(MergeOptions.ScaleMode == MergeScaleMode.CropFill ? "Kırp/Doldur" : "Sığdır")})"
                    : "Otomatik ölçekleme";
            }

            return SourceWidth > 0 && SourceHeight > 0
                ? $"{SourceWidth}×{SourceHeight} (Değişiklik yok)"
                : "Kaynak boyut (Değişiklik yok)";
        }
    }

    public string AudioDetailText
    {
        get
        {
            if (JobType == QueueJobType.Convert && Preset is not null)
            {
                if (AudioOptions?.RemoveAllAudio == true || Preset.GetEffectiveAudioMode() == AudioEncodeMode.Mute)
                    return "Sessiz (Ses kaldırıldı)";

                if (AudioOptions?.TrackConfigs is { Count: > 0 } tracks)
                {
                    string preview = string.Join(", ", tracks.Take(2).Select(t => t.SummaryDisplay));
                    if (tracks.Count > 2)
                        preview += $" +{tracks.Count - 2}";
                    return $"{tracks.Count} parça • {preview}";
                }

                return Preset.GetEffectiveAudioMode() switch
                {
                    AudioEncodeMode.Copy => "Kayıpsız Kopya (Passthru)",
                    AudioEncodeMode.Aac192 => "AAC 192 kbps",
                    AudioEncodeMode.Aac128 => "AAC 128 kbps",
                    AudioEncodeMode.Opus128 => "Opus 128 kbps",
                    AudioEncodeMode.Mute => "Sessiz",
                    _ => "Otomatik ses kuralları"
                };
            }

            if (JobType == QueueJobType.LosslessCut && AudioOptions is not null)
                return AudioOptions.BuildSummaryTag();

            return "Kaynak ses akışları (Kopya)";
        }
    }

    public string ChaptersAndMetaDetailText
    {
        get
        {
            if (JobType == QueueJobType.Convert && Preset is not null)
            {
                string meta = Preset.PassthruMetadata ? "Metaveri Koru" : "Metaveri Temizle";
                string chap = ChapterOptions is null
                    ? "Kaynak bölümler"
                    : ChapterOptions.BuildSummaryText();
                return $"{meta} • {chap}";
            }

            return "Kaynak metaveri ve bölümler korunur";
        }
    }

    public IReadOnlyList<string> ProducedOutputFiles
    {
        get => _producedOutputFiles;
        set
        {
            _producedOutputFiles = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(HasOutputLocation));
            OnPropertyChanged(nameof(OpenOutputTargetPath));
        }
    }

    public string OpenOutputTargetPath
    {
        get
        {
            string? firstExisting = _producedOutputFiles.FirstOrDefault(File.Exists);
            if (!string.IsNullOrEmpty(firstExisting))
                return firstExisting;

            return OutputPath;
        }
    }

    public bool HasOutputLocation
    {
        get
        {
            if (_producedOutputFiles.Any(File.Exists))
                return true;

            if (string.IsNullOrWhiteSpace(OutputPath))
                return false;

            return File.Exists(OutputPath) || Directory.Exists(OutputPath);
        }
    }

    // ─── Statistics Properties ───

    public DateTime? StartTime
    {
        get => _startTime;
        set
        {
            if (_startTime == value) return;
            _startTime = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(StartTimeText));
        }
    }

    public DateTime? EndTime
    {
        get => _endTime;
        set
        {
            if (_endTime == value) return;
            _endTime = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(EndTimeText));
        }
    }

    public TimeSpan EncodeDuration
    {
        get => _encodeDuration;
        set
        {
            if (_encodeDuration == value) return;
            _encodeDuration = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(EncodeDurationText));
        }
    }

    public TimeSpan PausedDuration
    {
        get => _pausedDuration;
        set
        {
            if (_pausedDuration == value) return;
            _pausedDuration = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(PausedDurationText));
            OnPropertyChanged(nameof(HasPausedDuration));
        }
    }

    public double AverageSpeed
    {
        get => _averageSpeed;
        set
        {
            if (Math.Abs(_averageSpeed - value) < 0.005) return;
            _averageSpeed = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(AverageSpeedText));
        }
    }

    public double AverageFps
    {
        get => _averageFps;
        set
        {
            if (Math.Abs(_averageFps - value) < 0.05) return;
            _averageFps = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(AverageSpeedText));
        }
    }

    public double SourceDurationSeconds
    {
        get => _sourceDurationSeconds;
        set
        {
            if (Math.Abs(_sourceDurationSeconds - value) < 0.01) return;
            _sourceDurationSeconds = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(SourceDurationText));
        }
    }

    public double OutputDurationSeconds
    {
        get => _outputDurationSeconds;
        set
        {
            if (Math.Abs(_outputDurationSeconds - value) < 0.01) return;
            _outputDurationSeconds = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(OutputDurationText));
        }
    }

    public long SourceSizeBytes
    {
        get => _sourceSizeBytes;
        set
        {
            if (_sourceSizeBytes == value) return;
            _sourceSizeBytes = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(SourceSizeText));
            OnPropertyChanged(nameof(SizeChangeText));
            OnPropertyChanged(nameof(SizeChangeState));
        }
    }

    public long OutputSizeBytes
    {
        get => _outputSizeBytes;
        set
        {
            if (_outputSizeBytes == value) return;
            _outputSizeBytes = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(OutputSizeText));
            OnPropertyChanged(nameof(SizeChangeText));
            OnPropertyChanged(nameof(SizeChangeState));
        }
    }

    public string StartTimeText => _startTime.HasValue
        ? _startTime.Value.ToString("HH:mm:ss  (dd.MM.yyyy)", CultureInfo.InvariantCulture)
        : "--";

    public string EndTimeText
    {
        get
        {
            if (_endTime.HasValue)
                return _endTime.Value.ToString("HH:mm:ss  (dd.MM.yyyy)", CultureInfo.InvariantCulture);

            return _status == QueueItemStatus.Running ? "Devam ediyor..." : "--";
        }
    }

    public string EncodeDurationText => _startTime.HasValue || _encodeDuration > TimeSpan.Zero
        ? FormatElapsed(_encodeDuration)
        : "--";

    public string PausedDurationText => _startTime.HasValue || _pausedDuration > TimeSpan.Zero
        ? FormatElapsed(_pausedDuration)
        : "00:00:00";

    public bool HasPausedDuration => _pausedDuration >= TimeSpan.FromSeconds(1);

    public string AverageSpeedText
    {
        get
        {
            if (_averageSpeed <= 0.005 && _averageFps <= 0.05)
                return "--";

            string speedPart = _averageSpeed > 0.005 ? $"{_averageSpeed:0.00}x" : "--";
            if (_averageFps > 0.5)
                return $"{speedPart}  ({_averageFps:0.0} fps)";

            return speedPart;
        }
    }

    public string SourceDurationText => _sourceDurationSeconds > 0.01
        ? FormatClock(_sourceDurationSeconds)
        : DurationSeconds > 0.01
            ? FormatClock(DurationSeconds)
            : "--";

    public string OutputDurationText => _outputDurationSeconds > 0.01
        ? FormatClock(_outputDurationSeconds)
        : "--";

    public string SourceSizeText => _sourceSizeBytes > 0 ? FormatFileSize(_sourceSizeBytes) : "--";

    public string OutputSizeText
    {
        get
        {
            if (_outputSizeBytes <= 0)
                return "--";

            string baseSize = FormatFileSize(_outputSizeBytes);
            if (_producedOutputFiles.Count > 1)
                return $"{baseSize} ({_producedOutputFiles.Count} dosya)";

            return baseSize;
        }
    }

    public string SizeChangeText
    {
        get
        {
            if (_sourceSizeBytes <= 0 || _outputSizeBytes <= 0)
                return "--";

            long diff = _outputSizeBytes - _sourceSizeBytes;
            double pct = (double)diff / _sourceSizeBytes * 100.0;
            string sign = diff <= 0 ? "" : "+";
            string deltaLabel = diff < 0
                ? $"{FormatFileSize(-diff)} daha küçük"
                : diff > 0
                    ? $"{FormatFileSize(diff)} daha büyük"
                    : "Aynı boyut";

            return $"{sign}{pct:0.0}% ({deltaLabel})";
        }
    }

    public string SizeChangeState
    {
        get
        {
            if (_sourceSizeBytes <= 0 || _outputSizeBytes <= 0)
                return "Neutral";
            return _outputSizeBytes <= _sourceSizeBytes ? "Smaller" : "Larger";
        }
    }

    // ─── Activity Log ───

    public string ActivityLogText
    {
        get => _activityLogText;
        private set
        {
            if (_activityLogText == value) return;
            _activityLogText = value;
            OnPropertyChanged();
        }
    }

    public string AppendLog(string level, string message)
    {
        string timestamp = DateTime.Now.ToString("HH:mm:ss", CultureInfo.InvariantCulture);
        string line = $"[{timestamp}] [{level}] {message}";

        string snapshot;
        lock (_logSync)
        {
            if (_logBuilder.Length > MaxJobLogChars)
            {
                int trimLen = _logBuilder.Length - (MaxJobLogChars * 3 / 4);
                _logBuilder.Remove(0, trimLen);
                _logBuilder.Insert(0, "... (eski günlük satırları kırpıldı) ...\n");
            }

            if (_logBuilder.Length > 0)
                _logBuilder.AppendLine();
            _logBuilder.Append(line);
            snapshot = _logBuilder.ToString();
        }

        ActivityLogText = snapshot;
        return line;
    }

    public void ClearLog()
    {
        lock (_logSync)
            _logBuilder.Clear();

        ActivityLogText = string.Empty;
    }

    public void ResetStatsForRun()
    {
        StartTime = DateTime.Now;
        EndTime = null;
        EncodeDuration = TimeSpan.Zero;
        PausedDuration = TimeSpan.Zero;
        AverageSpeed = 0;
        AverageFps = 0;
        OutputDurationSeconds = 0;
        OutputSizeBytes = 0;
        ProducedOutputFiles = [];
        NotifySummaryPropertiesChanged();
    }

    public void NotifySummaryPropertiesChanged()
    {
        OnPropertyChanged(nameof(SourceInfoText));
        OnPropertyChanged(nameof(VideoDetailText));
        OnPropertyChanged(nameof(DimensionsDetailText));
        OnPropertyChanged(nameof(AudioDetailText));
        OnPropertyChanged(nameof(ChaptersAndMetaDetailText));
        OnPropertyChanged(nameof(SourceDurationText));
        OnPropertyChanged(nameof(HasOutputLocation));
    }

    public static string FormatElapsed(TimeSpan ts)
    {
        if (ts < TimeSpan.Zero)
            ts = TimeSpan.Zero;
        return $"{(int)ts.TotalHours:00}:{ts.Minutes:00}:{ts.Seconds:00}";
    }

    public static string FormatClock(double seconds)
    {
        if (seconds < 0 || double.IsNaN(seconds) || double.IsInfinity(seconds))
            return "00:00:00";

        TimeSpan ts = TimeSpan.FromSeconds(seconds);
        return $"{(int)ts.TotalHours:00}:{ts.Minutes:00}:{ts.Seconds:00}.{ts.Milliseconds / 100:0}";
    }

    public static string FormatFileSize(long bytes)
    {
        if (bytes < 0) bytes = 0;
        double value = bytes;
        string[] units = ["B", "KB", "MB", "GB", "TB"];
        int unitIdx = 0;
        while (value >= 1024.0 && unitIdx < units.Length - 1)
        {
            value /= 1024.0;
            unitIdx++;
        }

        return unitIdx == 0
            ? $"{value:0} {units[unitIdx]}"
            : $"{value:0.00} {units[unitIdx]}";
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    private void OnPropertyChanged([CallerMemberName] string? propertyName = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
}

public sealed record QueueTelemetryUpdate(
    string StatusText,
    string TelemetryText,
    double ProgressPercent,
    bool IsRunning,
    bool HasWarning);

public sealed class QueueViewModel : INotifyPropertyChanged
{
    private const int MaxGlobalLogChars = 250_000;

    private readonly SynchronizationContext? _uiSyncContext;
    private readonly ProcessPauseController _pauseController = new();
    private readonly object _globalLogSync = new();
    private readonly StringBuilder _globalLogBuilder = new();

    private CancellationTokenSource? _queueCts;
    private CancellationTokenSource? _whenDoneCts;
    private bool _isRunning;
    private bool _isPaused;
    private QueueWhenDoneAction _whenDoneAction = QueueWhenDoneAction.DoNothing;
    private bool _isWhenDoneCountdownActive;
    private bool _systemShutdownDispatched;
    private string _whenDoneCountdownText = string.Empty;
    private QueueItem? _activeItem;
    private QueueItem? _selectedItem;
    private double _overallProgressPercent;
    private string _activeStatusText = "Kuyruk hazır";
    private string _activeTelemetryText = "0%  •  0.0x  •  0 fps  •  Kalan: --:--";
    private string _globalLogText = string.Empty;

    private readonly Stopwatch _activeEncodeWatch = new();
    private readonly Stopwatch _activePauseWatch = new();

    public ObservableCollection<QueueItem> Items { get; } = [];

    public event PropertyChangedEventHandler? PropertyChanged;
    public event EventHandler<QueueTelemetryUpdate>? TelemetryUpdated;
    public event EventHandler? LogUpdated;
    public event EventHandler? QuitApplicationRequested;

    public QueueViewModel()
    {
        _uiSyncContext = SynchronizationContext.Current;
        Items.CollectionChanged += Items_CollectionChanged;
        AppendGlobalLog("INFO", "VideoTools Studio kuyruk oturumu başlatıldı.");
    }

    public bool IsRunning
    {
        get => _isRunning;
        private set
        {
            if (_isRunning == value) return;
            _isRunning = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(StartStopButtonText));
            NotifyCountersChanged();
        }
    }

    public bool IsPaused
    {
        get => _isPaused;
        private set
        {
            if (_isPaused == value) return;
            _isPaused = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(PauseResumeButtonText));
        }
    }

    public string StartStopButtonText => IsRunning ? "Kuyruğu Durdur" : "Kuyruğu Başlat";
    public string PauseResumeButtonText => IsPaused ? "Devam Et" : "Duraklat";

    public IReadOnlyList<QueueWhenDoneOption> WhenDoneOptions => WhenDoneService.Options;

    public QueueWhenDoneAction WhenDoneAction
    {
        get => _whenDoneAction;
        set
        {
            if (_whenDoneAction == value) return;
            _whenDoneAction = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(SelectedWhenDoneOption));
            OnPropertyChanged(nameof(WhenDoneDescription));
            AppendGlobalLog("INFO", $"İşlem bitince eylemi ayarlandı: {WhenDoneService.GetOption(value).Label}");
        }
    }

    public QueueWhenDoneOption SelectedWhenDoneOption
    {
        get => WhenDoneService.GetOption(_whenDoneAction);
        set
        {
            if (value is null) return;
            WhenDoneAction = value.Action;
        }
    }

    public string WhenDoneDescription => WhenDoneService.GetOption(_whenDoneAction).Description;

    public bool IsWhenDoneCountdownActive
    {
        get => _isWhenDoneCountdownActive;
        private set
        {
            if (_isWhenDoneCountdownActive == value) return;
            _isWhenDoneCountdownActive = value;
            OnPropertyChanged();
        }
    }

    public string WhenDoneCountdownText
    {
        get => _whenDoneCountdownText;
        private set
        {
            if (_whenDoneCountdownText == value) return;
            _whenDoneCountdownText = value;
            OnPropertyChanged();
        }
    }

    public QueueItem? ActiveItem
    {
        get => _activeItem;
        private set
        {
            if (_activeItem == value) return;
            _activeItem = value;
            OnPropertyChanged();
        }
    }

    public QueueItem? SelectedItem
    {
        get => _selectedItem;
        set
        {
            if (ReferenceEquals(_selectedItem, value)) return;

            if (_selectedItem is not null)
                _selectedItem.IsSelected = false;

            _selectedItem = value;

            if (_selectedItem is not null)
                _selectedItem.IsSelected = true;

            OnPropertyChanged();
            OnPropertyChanged(nameof(HasSelectedItem));
            OnPropertyChanged(nameof(HasNoSelectedItem));
        }
    }

    public bool HasSelectedItem => _selectedItem is not null;
    public bool HasNoSelectedItem => _selectedItem is null;

    public double OverallProgressPercent
    {
        get => _overallProgressPercent;
        private set
        {
            if (Math.Abs(_overallProgressPercent - value) < 0.05) return;
            _overallProgressPercent = value;
            OnPropertyChanged();
        }
    }

    public string ActiveStatusText
    {
        get => _activeStatusText;
        private set
        {
            if (_activeStatusText == value) return;
            _activeStatusText = value;
            OnPropertyChanged();
        }
    }

    public string ActiveTelemetryText
    {
        get => _activeTelemetryText;
        private set
        {
            if (_activeTelemetryText == value) return;
            _activeTelemetryText = value;
            OnPropertyChanged();
        }
    }

    public string GlobalLogText
    {
        get => _globalLogText;
        private set
        {
            if (_globalLogText == value) return;
            _globalLogText = value;
            OnPropertyChanged();
        }
    }

    public int TotalCount => Items.Count;
    public int PendingCount => Items.Count(i => i.Status == QueueItemStatus.Pending);
    public int CompletedCount => Items.Count(i => i.Status == QueueItemStatus.Completed);
    public int ActiveOrPendingCount => Items.Count(i => i.Status is QueueItemStatus.Pending or QueueItemStatus.Running);
    public bool HasItems => Items.Count > 0;
    public bool IsEmpty => Items.Count == 0;
    public bool ShowRailBadge => ActiveOrPendingCount > 0;
    public string RailBadgeText => ActiveOrPendingCount > 99 ? "99+" : ActiveOrPendingCount.ToString();
    public bool CanStartQueue => !IsRunning && PendingCount > 0;

    public string QueueSummaryText => Items.Count == 0
        ? "Kuyrukta bekleyen işlem yok"
        : $"{TotalCount} iş • {PendingCount} bekliyor • {CompletedCount} tamamlandı";

    public string SessionStatsSummaryText
    {
        get
        {
            var completed = Items.Where(i => i.Status == QueueItemStatus.Completed).ToList();
            if (completed.Count == 0)
                return "Tamamlanan iş yok";

            TimeSpan totalEncode = TimeSpan.FromTicks(completed.Sum(i => i.EncodeDuration.Ticks));
            long totalOutBytes = completed.Sum(i => i.OutputSizeBytes);
            string sizeStr = totalOutBytes > 0 ? $" • {QueueItem.FormatFileSize(totalOutBytes)}" : string.Empty;
            return $"{completed.Count} iş bitti • {QueueItem.FormatElapsed(totalEncode)}{sizeStr}";
        }
    }

    public QueueItem EnqueueConvert(
        string inputFilePath,
        string outputFilePath,
        EncodePreset preset,
        HardwareAcceleratorInfo? hardware,
        double durationSeconds,
        CutSegment? trimSegment = null,
        VideoTransformOptions? videoTransform = null,
        AudioStreamOptions? audioOptions = null,
        int sourceWidth = 0,
        int sourceHeight = 0,
        ChapterOptions? chapterOptions = null)
    {
        EncodePreset cloned = preset.Clone();
        VideoTransformOptions? clonedTransform = videoTransform?.HasAnyTransform == true ? videoTransform.Clone() : null;
        AudioStreamOptions? clonedAudio = audioOptions?.HasCustomizations == true ? audioOptions.Clone() : null;
        ChapterOptions? clonedChapters = chapterOptions is not null ? chapterOptions.Clone() : null;
        ResolvedEncoderInfo resolved = cloned.ResolveEncoder(hardware);

        string badgeText = resolved.IsHardwareAccelerated
            ? $"GPU ({resolved.ShortBadge})"
            : "CPU Kodlama";

        string badgeKind = resolved.IsHardwareAccelerated ? "Gpu" : "Cpu";
        string trimTag = trimSegment is not null ? " • Segment" : string.Empty;
        long srcBytes = TryGetFileSize(inputFilePath);

        var item = new QueueItem
        {
            JobType = QueueJobType.Convert,
            Title = Path.GetFileName(inputFilePath),
            InputFilePath = inputFilePath,
            OutputPath = outputFilePath,
            OutputDisplayName = Path.GetFileName(outputFilePath),
            SummaryText = cloned.BuildSummaryText(hardware, clonedTransform, clonedAudio, clonedChapters) + trimTag,
            ModeBadgeText = badgeText,
            ModeBadgeKind = badgeKind,
            DurationSeconds = trimSegment?.DurationSeconds ?? durationSeconds,
            SourceDurationSeconds = durationSeconds,
            SourceSizeBytes = srcBytes,
            Preset = cloned,
            Hardware = hardware,
            TrimSegment = trimSegment,
            VideoTransform = clonedTransform,
            AudioOptions = clonedAudio,
            ChapterOptions = clonedChapters,
            SourceWidth = sourceWidth,
            SourceHeight = sourceHeight
        };

        AddItemAndLog(item);
        return item;
    }

    public QueueItem EnqueueLosslessCut(
        string inputFilePath,
        string outputPathOrDir,
        IReadOnlyList<CutSegment> segments,
        bool mergeSegments,
        double totalDurationSeconds,
        AudioStreamOptions? audioOptions = null,
        VideoCutOptions? cutOptions = null)
    {
        AudioStreamOptions? clonedAudio = audioOptions is { RemoveAllAudio: true } or { HasExplicitTrackSelection: true }
            ? audioOptions.Clone()
            : null;
        VideoCutOptions effectiveCutOptions = cutOptions?.Clone() ?? new VideoCutOptions
        {
            Mode = CutAccuracyMode.FrameAccurate,
            AudioOptions = clonedAudio
        };
        if (effectiveCutOptions.AudioOptions is null && clonedAudio is not null)
            effectiveCutOptions.AudioOptions = clonedAudio;

        string audioTag = clonedAudio is not null ? $" • {clonedAudio.BuildSummaryTag()}" : string.Empty;
        string dirTag = effectiveCutOptions.RemoveSelectedMode ? " • Çıkarıldı" : string.Empty;

        (string badgeText, string badgeKind) = effectiveCutOptions.Mode switch
        {
            CutAccuracyMode.SmartCut => ("Akıllı Hızlı", "Lossless"),
            CutAccuracyMode.KeyframeCopy => ("Kayıpsız Kopya", "Lossless"),
            _ => effectiveCutOptions.Hardware is { IsHardwareAccelerated: true } hw
                ? ($"Tam Kare ({hw.ShortBadge})", "Gpu")
                : ("Tam Kare (CPU)", "Cpu")
        };

        string modeDesc = segments.Count == 1
            ? $"1 segment • {badgeText}{dirTag}{audioTag}"
            : mergeSegments
                ? $"{segments.Count} segment • Tek dosya ({badgeText}){dirTag}{audioTag}"
                : $"{segments.Count} segment • Ayrı dosyalar ({badgeText}){dirTag}{audioTag}";

        var item = new QueueItem
        {
            JobType = QueueJobType.LosslessCut,
            Title = Path.GetFileName(inputFilePath),
            InputFilePath = inputFilePath,
            OutputPath = outputPathOrDir,
            OutputDisplayName = mergeSegments || segments.Count == 1
                ? Path.GetFileName(outputPathOrDir)
                : Path.GetFileName(outputPathOrDir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)) + "\\",
            SummaryText = modeDesc,
            ModeBadgeText = badgeText,
            ModeBadgeKind = badgeKind,
            DurationSeconds = totalDurationSeconds,
            SourceDurationSeconds = totalDurationSeconds,
            SourceSizeBytes = TryGetFileSize(inputFilePath),
            CutSegments = segments.ToList(),
            MergeSegments = mergeSegments,
            CutOptions = effectiveCutOptions,
            AudioOptions = clonedAudio
        };

        AddItemAndLog(item);
        return item;
    }

    public QueueItem EnqueueMerge(
        IReadOnlyList<MergeClipSource> clips,
        string outputFilePath,
        MergeOptions options,
        HardwareAcceleratorInfo? hardware,
        MergeCompatibilityReport compatibility)
    {
        MergeOptions clonedOptions = options.Clone();
        bool useLossless = MergeService.ShouldUseLosslessConcat(clonedOptions.Mode, compatibility);

        string badgeText;
        string badgeKind;
        string summaryText;

        if (useLossless)
        {
            badgeText = "Kayıpsız Concat";
            badgeKind = "Lossless";
            summaryText = $"{clips.Count} klip • Stream Copy (-c copy)";
        }
        else
        {
            ResolvedEncoderInfo resolved = clonedOptions.ReencodePreset.ResolveEncoder(hardware);
            badgeText = resolved.IsHardwareAccelerated
                ? $"GPU ({resolved.ShortBadge})"
                : "CPU Ölçekle";
            badgeKind = resolved.IsHardwareAccelerated ? "Gpu" : "Cpu";

            int w = clonedOptions.TargetWidth > 0 ? clonedOptions.TargetWidth : compatibility.RecommendedWidth;
            int h = clonedOptions.TargetHeight > 0 ? clonedOptions.TargetHeight : compatibility.RecommendedHeight;
            summaryText = $"{clips.Count} klip • {w}×{h} • {clonedOptions.ReencodePreset.CodecDisplayName}";
        }

        long totalSrcBytes = compatibility.TotalSizeBytes > 0
            ? compatibility.TotalSizeBytes
            : clips.Sum(c => TryGetFileSize(c.FilePath));

        var item = new QueueItem
        {
            JobType = QueueJobType.Merge,
            Title = $"Birleştir ({clips.Count} klip)",
            InputFilePath = clips.FirstOrDefault()?.FilePath ?? string.Empty,
            OutputPath = outputFilePath,
            OutputDisplayName = Path.GetFileName(outputFilePath),
            SummaryText = summaryText,
            ModeBadgeText = badgeText,
            ModeBadgeKind = badgeKind,
            DurationSeconds = compatibility.TotalDurationSeconds,
            SourceDurationSeconds = compatibility.TotalDurationSeconds,
            SourceSizeBytes = totalSrcBytes,
            Hardware = hardware,
            MergeClips = clips.ToList(),
            MergeOptions = clonedOptions
        };

        AddItemAndLog(item);
        return item;
    }

    public QueueItem EnqueueSplit(
        string inputFilePath,
        string outputDirectory,
        SplitOptions options,
        MediaInfo? mediaInfo,
        double durationSeconds)
    {
        SplitOptions cloned = options.Clone();
        string folderLabel = Path.GetFileName(outputDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)) + "\\";

        var item = new QueueItem
        {
            JobType = QueueJobType.Split,
            Title = Path.GetFileName(inputFilePath),
            InputFilePath = inputFilePath,
            OutputPath = outputDirectory,
            OutputDisplayName = folderLabel,
            SummaryText = cloned.BuildSummaryText(),
            ModeBadgeText = "Kayıpsız Böl",
            ModeBadgeKind = "Lossless",
            DurationSeconds = durationSeconds,
            SourceDurationSeconds = mediaInfo?.DurationSeconds ?? durationSeconds,
            SourceSizeBytes = mediaInfo?.FileSizeBytes > 0 ? mediaInfo.FileSizeBytes : TryGetFileSize(inputFilePath),
            SourceWidth = mediaInfo?.Width ?? 0,
            SourceHeight = mediaInfo?.Height ?? 0,
            SplitOptions = cloned,
            MediaInfoSnapshot = mediaInfo
        };

        AddItemAndLog(item);
        return item;
    }

    private void AddItemAndLog(QueueItem item)
    {
        Items.Add(item);
        LogForItem(item, "INFO", $"Kuyruğa eklendi ({item.JobTypeText}) • {item.SummaryText} → {item.OutputDisplayName}");
        if (SelectedItem is null)
            SelectedItem = item;
    }

    public void RemoveItem(QueueItem item)
    {
        if (item.Status == QueueItemStatus.Running)
            return;

        int idx = Items.IndexOf(item);
        Items.Remove(item);
        AppendGlobalLog("INFO", $"Kuyruktan kaldırıldı: {item.Title}");

        if (ReferenceEquals(SelectedItem, item))
        {
            SelectedItem = Items.Count == 0
                ? null
                : Items[Math.Clamp(idx, 0, Items.Count - 1)];
        }
    }

    public void MoveItemUp(QueueItem item)
    {
        int idx = Items.IndexOf(item);
        if (idx <= 0 || item.Status == QueueItemStatus.Running)
            return;

        Items.Move(idx, idx - 1);
    }

    public void MoveItemDown(QueueItem item)
    {
        int idx = Items.IndexOf(item);
        if (idx < 0 || idx >= Items.Count - 1 || item.Status == QueueItemStatus.Running)
            return;

        Items.Move(idx, idx + 1);
    }

    public void RetryItem(QueueItem item)
    {
        if (!item.CanRetry)
            return;

        item.Status = QueueItemStatus.Pending;
        item.ProgressPercent = 0;
        item.TelemetryText = "Bekliyor";
        item.ErrorDetails = null;
        LogForItem(item, "INFO", "İş tekrar kuyruğa alındı.");
        NotifyCountersChanged();
    }

    public void ClearCompleted()
    {
        int removed = 0;
        for (int i = Items.Count - 1; i >= 0; i--)
        {
            if (Items[i].Status is QueueItemStatus.Completed or QueueItemStatus.Cancelled or QueueItemStatus.Failed)
            {
                if (ReferenceEquals(SelectedItem, Items[i]))
                    SelectedItem = null;
                Items.RemoveAt(i);
                removed++;
            }
        }

        if (SelectedItem is null && Items.Count > 0)
            SelectedItem = Items[0];

        if (removed > 0)
            AppendGlobalLog("INFO", $"{removed} tamamlanan/hatalı iş listeden temizlendi.");
    }

    public void ClearAll()
    {
        int removed = 0;
        for (int i = Items.Count - 1; i >= 0; i--)
        {
            if (Items[i].Status != QueueItemStatus.Running)
            {
                if (ReferenceEquals(SelectedItem, Items[i]))
                    SelectedItem = null;
                Items.RemoveAt(i);
                removed++;
            }
        }

        if (SelectedItem is null && Items.Count > 0)
            SelectedItem = Items[0];

        if (removed > 0)
            AppendGlobalLog("INFO", $"Kuyruktan {removed} iş temizlendi.");
    }

    public void ClearSelectedJobLog()
    {
        if (SelectedItem is null)
            return;

        SelectedItem.ClearLog();
        LogUpdated?.Invoke(this, EventArgs.Empty);
    }

    public void ClearGlobalLog()
    {
        lock (_globalLogSync)
            _globalLogBuilder.Clear();

        GlobalLogText = string.Empty;
        LogUpdated?.Invoke(this, EventArgs.Empty);
    }

    public void TogglePause()
    {
        if (!IsRunning)
            return;

        if (IsPaused)
            Resume();
        else
            Pause();
    }

    public void Pause()
    {
        if (!IsRunning || IsPaused)
            return;

        IsPaused = true;
        _pauseController.Pause();

        if (_activeEncodeWatch.IsRunning)
            _activeEncodeWatch.Stop();
        if (!_activePauseWatch.IsRunning)
            _activePauseWatch.Start();

        if (ActiveItem is not null)
        {
            LogForItem(ActiveItem, "WARN", "Kodlama duraklatıldı.");
            ActiveItem.TelemetryText = $"Duraklatıldı ({ActiveItem.ProgressPercent:0.#}%)";
            UpdateLiveStatus($"Duraklatıldı • {ActiveItem.Title}", ActiveItem.TelemetryText, OverallProgressPercent, true, true);
        }
        else
        {
            AppendGlobalLog("WARN", "Kuyruk duraklatıldı.");
        }
    }

    public void Resume()
    {
        if (!IsPaused)
            return;

        IsPaused = false;
        if (_activePauseWatch.IsRunning)
            _activePauseWatch.Stop();
        if (ActiveItem is not null && !_activeEncodeWatch.IsRunning)
            _activeEncodeWatch.Start();

        _pauseController.Resume();

        if (ActiveItem is not null)
        {
            ActiveItem.PausedDuration = _activePauseWatch.Elapsed;
            LogForItem(ActiveItem, "INFO", $"Kodlama devam ettirildi (Toplam duraklatma: {QueueItem.FormatElapsed(ActiveItem.PausedDuration)}).");
            UpdateLiveStatus($"Kuyruk işleniyor • {ActiveItem.Title}", ActiveItem.TelemetryText, OverallProgressPercent, true, false);
        }
        else
        {
            AppendGlobalLog("INFO", "Kuyruk devam ettirildi.");
        }
    }

    public void RefreshActiveJobTimers()
    {
        QueueItem? active = ActiveItem;
        if (active is null || !IsRunning)
            return;

        active.EncodeDuration = _activeEncodeWatch.Elapsed;
        active.PausedDuration = _activePauseWatch.Elapsed;
    }

    public async Task StartAsync()
    {
        if (IsRunning || PendingCount == 0)
            return;

        IsRunning = true;
        IsPaused = false;
        _pauseController.Resume();
        CancelPendingWhenDone(silent: true);
        _queueCts = new CancellationTokenSource();
        CancellationToken ct = _queueCts.Token;

        int completedThisRun = 0;
        int failedThisRun = 0;
        bool wasCancelled = false;

        AppendGlobalLog("INFO", $"Kuyruk başlatıldı • {PendingCount} bekleyen iş.");

        try
        {
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                await _pauseController.WaitIfPausedAsync(ct);

                QueueItem? next = Items.FirstOrDefault(i => i.Status == QueueItemStatus.Pending);
                if (next is null)
                    break;

                ActiveItem = next;
                if (SelectedItem is null)
                    SelectedItem = next;

                next.Status = QueueItemStatus.Running;
                next.ProgressPercent = 0;
                next.ErrorDetails = null;
                next.TelemetryText = "Hazırlanıyor...";
                next.ResetStatsForRun();

                _activeEncodeWatch.Reset();
                _activePauseWatch.Reset();
                if (IsPaused)
                    _activePauseWatch.Start();
                else
                    _activeEncodeWatch.Start();

                LogForItem(next, "INFO", $"İş başlatıldı: {next.Title} ({next.JobTypeText})");
                NotifyCountersChanged();

                UpdateLiveStatus($"Kuyruk işleniyor • {next.Title}", next.TelemetryText, CalculateOverallProgress(), true, false);

                var speedSamples = new List<double>();
                var fpsSamples = new List<double>();
                double lastOutTimeSeconds = 0;
                int lastMilestoneLogged = 0;

                void OnJobProgress(FFmpegProgressInfo p)
                {
                    if (p.Speed > 0.01) speedSamples.Add(p.Speed);
                    if (p.Fps > 0.1) fpsSamples.Add(p.Fps);
                    if (p.OutTime.TotalSeconds > lastOutTimeSeconds)
                        lastOutTimeSeconds = p.OutTime.TotalSeconds;

                    if (p.TotalSizeBytes > 0)
                        next.OutputSizeBytes = p.TotalSizeBytes;

                    if (speedSamples.Count > 0)
                        next.AverageSpeed = speedSamples.Average();
                    if (fpsSamples.Count > 0)
                        next.AverageFps = fpsSamples.Average();

                    next.EncodeDuration = _activeEncodeWatch.Elapsed;
                    next.PausedDuration = _activePauseWatch.Elapsed;

                    int milestone = (int)(p.Percentage / 25.0) * 25;
                    if (milestone >= 25 && milestone <= 75 && milestone > lastMilestoneLogged)
                    {
                        lastMilestoneLogged = milestone;
                        LogForItem(next, "INFO", $"İlerleme %{milestone} • {p.FormatTelemetryLine()}");
                    }
                }

                try
                {
                    using IDisposable scope = FFmpegRunner.BeginScope(
                        (lvl, msg) => LogForItemThreadSafe(next, lvl, msg),
                        _pauseController);

                    bool ok = next.JobType switch
                    {
                        QueueJobType.Convert => await ExecuteConvertJobAsync(next, OnJobProgress, ct),
                        QueueJobType.Merge => await ExecuteMergeJobAsync(next, OnJobProgress, ct),
                        QueueJobType.Split => await ExecuteSplitJobAsync(next, OnJobProgress, ct),
                        _ => await ExecuteLosslessCutJobAsync(next, ct)
                    };

                    _activeEncodeWatch.Stop();
                    _activePauseWatch.Stop();
                    next.EncodeDuration = _activeEncodeWatch.Elapsed;
                    next.PausedDuration = _activePauseWatch.Elapsed;
                    next.EndTime = DateTime.Now;

                    if (ok)
                    {
                        await FinalizeCompletedStatsAsync(next, lastOutTimeSeconds, speedSamples, fpsSamples, ct);

                        next.ProgressPercent = 100;
                        next.Status = QueueItemStatus.Completed;
                        next.TelemetryText = "100%  •  Tamamlandı";
                        completedThisRun++;

                        LogForItem(
                            next,
                            "OK",
                            $"Tamamlandı • Süre: {next.EncodeDurationText} • Ort. Hız: {next.AverageSpeedText} • Çıktı: {next.OutputSizeText}");
                    }
                    else
                    {
                        next.Status = QueueItemStatus.Failed;
                        next.TelemetryText = "Hata oluştu";
                        failedThisRun++;

                        LogForItem(next, "ERR", $"İş başarısız: {next.ErrorDetails ?? "Bilinmeyen FFmpeg hatası"}");
                    }
                }
                catch (OperationCanceledException)
                {
                    _activeEncodeWatch.Stop();
                    _activePauseWatch.Stop();
                    next.EncodeDuration = _activeEncodeWatch.Elapsed;
                    next.PausedDuration = _activePauseWatch.Elapsed;
                    next.EndTime = DateTime.Now;
                    next.Status = QueueItemStatus.Cancelled;
                    next.TelemetryText = "İptal edildi";
                    wasCancelled = true;
                    LogForItem(next, "WARN", "İş kullanıcı tarafından iptal edildi.");
                    throw;
                }
                finally
                {
                    NotifyCountersChanged();
                    OverallProgressPercent = CalculateOverallProgress();
                }
            }
        }
        catch (OperationCanceledException)
        {
            wasCancelled = true;
        }
        finally
        {
            _activeEncodeWatch.Stop();
            _activePauseWatch.Stop();
            _pauseController.Resume();
            IsPaused = false;
            ActiveItem = null;
            IsRunning = false;
            _queueCts?.Dispose();
            _queueCts = null;
            NotifyCountersChanged();
        }

        if (wasCancelled)
        {
            AppendGlobalLog("WARN", "Kuyruk kullanıcı tarafından durduruldu.");
            UpdateLiveStatus("Kuyruk kullanıcı tarafından durduruldu.", "İptal edildi", OverallProgressPercent, false, true);
            return;
        }

        string doneSummary = failedThisRun > 0
            ? $"Kuyruk tamamlandı • {completedThisRun} başarılı, {failedThisRun} hatalı"
            : $"Kuyruk tamamlandı • {completedThisRun} işlem başarıyla bitti";

        AppendGlobalLog(failedThisRun > 0 ? "WARN" : "OK", doneSummary);
        UpdateLiveStatus(doneSummary, "100%  •  Kuyruk tamamlandı", 100, false, failedThisRun > 0);

        if (WhenDoneAction != QueueWhenDoneAction.DoNothing && completedThisRun > 0)
        {
            _ = RunWhenDoneCountdownAsync(WhenDoneAction);
        }
    }

    public void Stop()
    {
        CancelPendingWhenDone(silent: true);
        if (!IsRunning)
            return;

        _pauseController.EnsureResumedForTermination();
        _pauseController.Resume();
        IsPaused = false;
        _queueCts?.Cancel();
    }

    public void CancelPendingWhenDone(bool silent = false)
    {
        bool hadActive = IsWhenDoneCountdownActive || _systemShutdownDispatched;

        if (_whenDoneCts is not null)
        {
            try { _whenDoneCts.Cancel(); } catch { }
            _whenDoneCts.Dispose();
            _whenDoneCts = null;
        }

        if (_systemShutdownDispatched)
        {
            WhenDoneService.TryAbortSystemShutdown();
            _systemShutdownDispatched = false;
        }

        IsWhenDoneCountdownActive = false;
        WhenDoneCountdownText = string.Empty;

        if (hadActive && !silent)
        {
            AppendGlobalLog("INFO", "Planlanan 'İşlem Bitince' eylemi kullanıcı tarafından iptal edildi.");
            UpdateLiveStatus("Planlanan sistem eylemi iptal edildi.", ActiveTelemetryText, OverallProgressPercent, false, false);
        }
    }

    private async Task RunWhenDoneCountdownAsync(QueueWhenDoneAction action)
    {
        QueueWhenDoneOption option = WhenDoneService.GetOption(action);
        if (option.Action == QueueWhenDoneAction.DoNothing)
            return;

        CancelPendingWhenDone(silent: true);
        var cts = new CancellationTokenSource();
        _whenDoneCts = cts;
        CancellationToken ct = cts.Token;

        IsWhenDoneCountdownActive = true;
        AppendGlobalLog("WARN", $"İşlem bitince eylemi zamanlandı: {option.Label} ({option.CountdownSeconds} sn geri sayım).");

        try
        {
            for (int remaining = option.CountdownSeconds; remaining > 0; remaining--)
            {
                ct.ThrowIfCancellationRequested();
                WhenDoneCountdownText = $"{option.Label} • {remaining} sn içinde {option.CountdownVerb}";
                UpdateLiveStatus(
                    $"Kuyruk tamamlandı • {remaining} sn içinde {option.CountdownVerb}.",
                    $"{option.Label} ({remaining}s)",
                    100,
                    false,
                    true);

                await Task.Delay(1000, ct);
            }

            ct.ThrowIfCancellationRequested();
            WhenDoneCountdownText = $"{option.Label} uygulanıyor...";
            AppendGlobalLog("WARN", $"İşlem bitince eylemi çalıştırılıyor: {option.Label}");

            WhenDoneExecutionResult result = WhenDoneService.Execute(
                action,
                () => QuitApplicationRequested?.Invoke(this, EventArgs.Empty));

            _systemShutdownDispatched = result.DispatchedSystemShutdown;

            if (result.Success)
            {
                AppendGlobalLog("OK", result.Message);
                UpdateLiveStatus($"İşlem bitince: {result.Message}", option.Label, 100, false, false);
                if (!result.DispatchedSystemShutdown)
                {
                    IsWhenDoneCountdownActive = false;
                    WhenDoneCountdownText = string.Empty;
                }
                else
                {
                    WhenDoneCountdownText = "Bilgisayar kapatılıyor (İptal etmek için tıklayın)";
                }
            }
            else
            {
                IsWhenDoneCountdownActive = false;
                WhenDoneCountdownText = string.Empty;
                AppendGlobalLog("ERR", $"İşlem bitince eylemi başarısız ({option.Label}): {result.Message}");
                UpdateLiveStatus($"Eylem başlatılamadı ({option.Label}): {result.Message}", "Uyarı", 100, false, true);
            }
        }
        catch (OperationCanceledException)
        {
            // Cancelled cleanly by user or new queue run
        }
        finally
        {
            if (ReferenceEquals(_whenDoneCts, cts))
            {
                _whenDoneCts = null;
                cts.Dispose();
            }
        }
    }

    private async Task FinalizeCompletedStatsAsync(
        QueueItem item,
        double lastOutTimeSeconds,
        List<double> speedSamples,
        List<double> fpsSamples,
        CancellationToken ct)
    {
        // Measure exact output file sizes from disk
        long totalOutputBytes = 0;
        foreach (string file in item.ProducedOutputFiles)
            totalOutputBytes += TryGetFileSize(file);

        if (totalOutputBytes == 0 && File.Exists(item.OutputPath))
            totalOutputBytes = TryGetFileSize(item.OutputPath);

        if (totalOutputBytes > 0)
            item.OutputSizeBytes = totalOutputBytes;

        // Measure exact output duration via FFprobe (fast metadata-only probe)
        double measuredDuration = 0;
        if (item.ProducedOutputFiles.Count is >= 1 and <= 12)
        {
            foreach (string outFile in item.ProducedOutputFiles)
            {
                if (!File.Exists(outFile))
                    continue;
                MediaInfo? outProbe = await FFprobeService.ProbeMediaAsync(outFile, ct);
                if (outProbe is { DurationSeconds: > 0 })
                    measuredDuration += outProbe.DurationSeconds;
            }
        }
        else if (File.Exists(item.OutputPath))
        {
            MediaInfo? outProbe = await FFprobeService.ProbeMediaAsync(item.OutputPath, ct);
            if (outProbe is { DurationSeconds: > 0 })
                measuredDuration = outProbe.DurationSeconds;
        }

        if (measuredDuration > 0.01)
            item.OutputDurationSeconds = measuredDuration;
        else if (lastOutTimeSeconds > 0.01)
            item.OutputDurationSeconds = lastOutTimeSeconds;
        else if (item.DurationSeconds > 0.01)
            item.OutputDurationSeconds = item.DurationSeconds;

        // Finalize average speed & FPS
        if (item.OutputDurationSeconds > 0.05 && item.EncodeDuration.TotalSeconds > 0.05)
        {
            item.AverageSpeed = item.OutputDurationSeconds / item.EncodeDuration.TotalSeconds;
        }
        else if (speedSamples.Count > 0)
        {
            item.AverageSpeed = speedSamples.Average();
        }

        if (fpsSamples.Count > 0)
            item.AverageFps = fpsSamples.Average();

        item.NotifySummaryPropertiesChanged();
    }

    private async Task<bool> ExecuteConvertJobAsync(
        QueueItem item,
        Action<FFmpegProgressInfo> onProgressSample,
        CancellationToken ct)
    {
        if (item.Preset is null)
        {
            item.ErrorDetails = "Dönüştürme profili eksik.";
            return false;
        }

        double duration = item.DurationSeconds;
        int sourceWidth = item.SourceWidth;
        int sourceHeight = item.SourceHeight;
        double sourceFps = item.SourceFps;
        AudioStreamOptions? effectiveAudioOptions = item.AudioOptions;

        if (duration <= 0.1 || sourceWidth <= 0 || sourceHeight <= 0 || sourceFps <= 0.1 || effectiveAudioOptions is null || item.SourceDurationSeconds <= 0.1)
        {
            MediaInfo? probe = await FFprobeService.ProbeMediaAsync(item.InputFilePath, ct);
            if (probe is not null)
            {
                if (probe.DurationSeconds > 0)
                    item.SourceDurationSeconds = probe.DurationSeconds;
                if (probe.FileSizeBytes > 0 && item.SourceSizeBytes <= 0)
                    item.SourceSizeBytes = probe.FileSizeBytes;

                if (duration <= 0.1 && probe.DurationSeconds > 0)
                {
                    duration = item.TrimSegment?.DurationSeconds ?? probe.DurationSeconds;
                    item.DurationSeconds = duration;
                }

                if (sourceWidth <= 0 && probe.Width > 0)
                {
                    sourceWidth = probe.Width;
                    item.SourceWidth = probe.Width;
                }

                if (sourceHeight <= 0 && probe.Height > 0)
                {
                    sourceHeight = probe.Height;
                    item.SourceHeight = probe.Height;
                }

                if (sourceFps <= 0.1 && probe.Fps > 0.1)
                {
                    sourceFps = probe.Fps;
                    item.SourceFps = probe.Fps;
                }

                if (effectiveAudioOptions is null &&
                    item.Preset.GetEffectiveAudioMode() != AudioEncodeMode.Mute &&
                    probe.AudioStreams.Count > 0)
                {
                    AudioCodecId defCodec = AudioCodecCatalog.FromLegacyAudioMode(item.Preset.GetEffectiveAudioMode(), out int defBr);
                    AudioAutoSelectionRules rules = item.Preset.AudioRules ?? new AudioAutoSelectionRules();
                    List<AudioTrackEncodeConfig> autoTracks = rules.BuildTracksForStreams(
                        probe.AudioStreams,
                        item.Preset.Container,
                        defCodec,
                        defBr);
                    if (autoTracks.Count > 0)
                    {
                        effectiveAudioOptions = new AudioStreamOptions
                        {
                            TrackConfigs = autoTracks
                        };
                    }
                }

                item.NotifySummaryPropertiesChanged();
            }
        }

        string? outDir = Path.GetDirectoryName(item.OutputPath);
        if (!string.IsNullOrEmpty(outDir))
            Directory.CreateDirectory(outDir);

        string? tempChapterFile = ChapterService.WriteTempFfmetadataFile(item.ChapterOptions, duration, item.TrimSegment);

        var progress = new Progress<FFmpegProgressInfo>(p =>
        {
            item.ProgressPercent = p.Percentage;
            item.TelemetryText = p.FormatTelemetryLine();
            onProgressSample(p);
            double overall = CalculateOverallProgress();
            UpdateLiveStatus($"Dönüştürülüyor • {item.Title}", item.TelemetryText, overall, true, false);
        });

        try
        {
            FFmpegRunResult result;
            if (item.Preset.ShouldUseTwoPass(item.Hardware))
            {
                result = await FFmpegRunner.RunTwoPassAsync(
                    passPrefix => item.Preset.BuildTwoPassFfmpegArguments(
                        item.InputFilePath,
                        item.OutputPath,
                        passPrefix,
                        item.Hardware,
                        duration,
                        item.TrimSegment,
                        item.VideoTransform,
                        effectiveAudioOptions,
                        sourceWidth,
                        sourceHeight,
                        item.ChapterOptions,
                        tempChapterFile,
                        sourceFps),
                    duration,
                    progress,
                    ct);
            }
            else
            {
                string args = item.Preset.BuildFfmpegArguments(
                    item.InputFilePath,
                    item.OutputPath,
                    item.Hardware,
                    duration,
                    item.TrimSegment,
                    item.VideoTransform,
                    effectiveAudioOptions,
                    sourceWidth,
                    sourceHeight,
                    item.ChapterOptions,
                    tempChapterFile,
                    sourceFps);

                result = await FFmpegRunner.RunAsync(args, duration, progress, ct);
            }

            if (!result.Success)
            {
                item.ErrorDetails = string.IsNullOrWhiteSpace(result.ErrorOutput)
                    ? $"FFmpeg çıkış kodu: {result.ExitCode}"
                    : result.ErrorOutput;
                return false;
            }

            item.ProducedOutputFiles = [item.OutputPath];
            return true;
        }
        finally
        {
            ChapterService.TryDeleteTempFile(tempChapterFile);
        }
    }

    private async Task<bool> ExecuteLosslessCutJobAsync(QueueItem item, CancellationToken ct)
    {
        if (item.CutSegments is null || item.CutSegments.Count == 0)
        {
            item.ErrorDetails = "Kesim segmenti bulunamadı.";
            return false;
        }

        if (item.SourceDurationSeconds <= 0.1 && File.Exists(item.InputFilePath))
        {
            MediaInfo? probe = await FFprobeService.ProbeMediaAsync(item.InputFilePath, ct);
            if (probe is not null)
            {
                item.SourceDurationSeconds = probe.DurationSeconds;
                item.SourceSizeBytes = probe.FileSizeBytes;
                item.SourceWidth = probe.Width;
                item.SourceHeight = probe.Height;
                item.NotifySummaryPropertiesChanged();
            }
        }

        var progress = new Progress<LosslessCutProgress>(p =>
        {
            double pct = p.Percent ?? (p.TotalSteps > 0 ? 100.0 * p.CurrentStep / p.TotalSteps : 0);
            item.ProgressPercent = Math.Min(99, pct);
            item.TelemetryText = !string.IsNullOrWhiteSpace(p.Telemetry)
                ? p.Telemetry
                : $"{pct:0}%  •  {item.ModeBadgeText}  •  Adım {p.CurrentStep}/{p.TotalSteps}";
            item.EncodeDuration = _activeEncodeWatch.Elapsed;
            item.PausedDuration = _activePauseWatch.Elapsed;
            double overall = CalculateOverallProgress();
            UpdateLiveStatus(p.StatusMessage, item.TelemetryText, overall, true, false);
        });

        LosslessCutResult result;
        if (item.CutSegments.Count == 1)
        {
            result = await LosslessCutService.CutSingleSegmentAsync(
                item.InputFilePath, item.OutputPath, item.CutSegments[0], progress, ct, item.AudioOptions, item.CutOptions);
        }
        else if (item.MergeSegments)
        {
            result = await LosslessCutService.CutAndMergeSegmentsAsync(
                item.InputFilePath, item.OutputPath, item.CutSegments, progress, ct, item.AudioOptions, item.CutOptions);
        }
        else
        {
            result = await LosslessCutService.CutMultipleSegmentsSeparateAsync(
                item.InputFilePath, item.OutputPath, item.CutSegments, progress, ct, item.AudioOptions, item.CutOptions);
        }

        if (!result.Success)
        {
            item.ErrorDetails = result.ErrorDetails ?? result.Message;
            return false;
        }

        item.ProducedOutputFiles = result.OutputFiles;
        return true;
    }

    private async Task<bool> ExecuteMergeJobAsync(
        QueueItem item,
        Action<FFmpegProgressInfo> onProgressSample,
        CancellationToken ct)
    {
        if (item.MergeClips is null || item.MergeClips.Count < 2 || item.MergeOptions is null)
        {
            item.ErrorDetails = "Birleştirilecek klipler eksik.";
            return false;
        }

        var progress = new Progress<FFmpegProgressInfo>(p =>
        {
            item.ProgressPercent = p.Percentage;
            item.TelemetryText = p.FormatTelemetryLine();
            onProgressSample(p);
            double overall = CalculateOverallProgress();
            UpdateLiveStatus($"Birleştiriliyor • {item.Title}", item.TelemetryText, overall, true, false);
        });

        MergeResult result = await MergeService.MergeAsync(
            item.MergeClips,
            item.OutputPath,
            item.MergeOptions,
            item.Hardware,
            progress,
            ct);

        if (!result.Success)
        {
            item.ErrorDetails = result.ErrorDetails ?? result.Message;
            return false;
        }

        item.ProducedOutputFiles = [result.OutputFilePath];
        return true;
    }

    private async Task<bool> ExecuteSplitJobAsync(
        QueueItem item,
        Action<FFmpegProgressInfo> onProgressSample,
        CancellationToken ct)
    {
        if (item.SplitOptions is null)
        {
            item.ErrorDetails = "Bölme ayarları eksik.";
            return false;
        }

        var progress = new Progress<FFmpegProgressInfo>(p =>
        {
            item.ProgressPercent = p.Percentage;
            item.TelemetryText = p.FormatTelemetryLine();
            onProgressSample(p);
            double overall = CalculateOverallProgress();
            UpdateLiveStatus($"Bölünüyor • {item.Title}", item.TelemetryText, overall, true, false);
        });

        SplitResult result = await SplitService.SplitAsync(
            item.InputFilePath,
            item.OutputPath,
            item.SplitOptions,
            item.MediaInfoSnapshot,
            progress,
            ct);

        if (!result.Success)
        {
            item.ErrorDetails = result.ErrorDetails ?? result.Message;
            return false;
        }

        item.ProducedOutputFiles = result.OutputFiles;
        return true;
    }

    private void LogForItemThreadSafe(QueueItem item, string level, string message)
    {
        if (_uiSyncContext is not null && SynchronizationContext.Current != _uiSyncContext)
        {
            _uiSyncContext.Post(_ => LogForItem(item, level, message), null);
            return;
        }

        LogForItem(item, level, message);
    }

    private void LogForItem(QueueItem item, string level, string message)
    {
        string formatted = item.AppendLog(level, message);
        AppendGlobalRawLine($"[{item.Title}] {formatted}");
    }

    private void AppendGlobalLog(string level, string message)
    {
        string timestamp = DateTime.Now.ToString("HH:mm:ss", CultureInfo.InvariantCulture);
        AppendGlobalRawLine($"[{timestamp}] [{level}] {message}");
    }

    private void AppendGlobalRawLine(string line)
    {
        string snapshot;
        lock (_globalLogSync)
        {
            if (_globalLogBuilder.Length > MaxGlobalLogChars)
            {
                int trimLen = _globalLogBuilder.Length - (MaxGlobalLogChars * 3 / 4);
                _globalLogBuilder.Remove(0, trimLen);
                _globalLogBuilder.Insert(0, "... (eski günlük satırları kırpıldı) ...\n");
            }

            if (_globalLogBuilder.Length > 0)
                _globalLogBuilder.AppendLine();
            _globalLogBuilder.Append(line);
            snapshot = _globalLogBuilder.ToString();
        }

        GlobalLogText = snapshot;
        LogUpdated?.Invoke(this, EventArgs.Empty);
    }

    private static long TryGetFileSize(string? filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
            return 0;

        try
        {
            return new FileInfo(filePath).Length;
        }
        catch
        {
            return 0;
        }
    }

    private double CalculateOverallProgress()
    {
        if (Items.Count == 0)
            return 0;

        double sum = 0;
        foreach (QueueItem item in Items)
        {
            sum += item.Status == QueueItemStatus.Completed ? 100.0 : item.ProgressPercent;
        }

        return Math.Clamp(sum / Items.Count, 0, 100);
    }

    private void UpdateLiveStatus(string status, string telemetry, double overallPct, bool isRunning, bool hasWarning)
    {
        ActiveStatusText = status;
        ActiveTelemetryText = telemetry;
        OverallProgressPercent = overallPct;
        TelemetryUpdated?.Invoke(this, new QueueTelemetryUpdate(status, telemetry, overallPct, isRunning, hasWarning));
    }

    private void Items_CollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        NotifyCountersChanged();
        OverallProgressPercent = CalculateOverallProgress();
    }

    private void NotifyCountersChanged()
    {
        OnPropertyChanged(nameof(TotalCount));
        OnPropertyChanged(nameof(PendingCount));
        OnPropertyChanged(nameof(CompletedCount));
        OnPropertyChanged(nameof(ActiveOrPendingCount));
        OnPropertyChanged(nameof(HasItems));
        OnPropertyChanged(nameof(IsEmpty));
        OnPropertyChanged(nameof(ShowRailBadge));
        OnPropertyChanged(nameof(RailBadgeText));
        OnPropertyChanged(nameof(CanStartQueue));
        OnPropertyChanged(nameof(QueueSummaryText));
        OnPropertyChanged(nameof(SessionStatsSummaryText));
    }

    public static string GenerateUniqueOutputPath(string inputFilePath, string suffix, string extension)
    {
        string dir = Path.GetDirectoryName(inputFilePath)
            ?? Environment.GetFolderPath(Environment.SpecialFolder.MyVideos);
        string baseName = Path.GetFileNameWithoutExtension(inputFilePath);
        if (!extension.StartsWith('.'))
            extension = "." + extension;

        string candidate = Path.Combine(dir, $"{baseName}{suffix}{extension}");
        int counter = 2;
        while (File.Exists(candidate))
        {
            candidate = Path.Combine(dir, $"{baseName}{suffix}_{counter}{extension}");
            counter++;
        }

        return candidate;
    }

    private void OnPropertyChanged([CallerMemberName] string? propertyName = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
}
