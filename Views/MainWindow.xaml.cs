using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;
using VideoTools.Controls;
using VideoTools.Core;
using VideoTools.Models;
using VideoTools.ViewModels;
using Wpf.Ui.Controls;

namespace VideoTools.Views;

public partial class MainWindow : FluentWindow
{
    private static readonly HashSet<string> SupportedVideoExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mp4", ".mkv", ".mov", ".webm", ".avi", ".m4v", ".ts", ".m2ts", ".flv", ".wmv", ".mpg", ".mpeg"
    };

    private sealed record SegmentListItem(
        TimelineSegment Segment,
        string IndexLabel,
        string RangeText,
        string DurationText);

    private sealed class AudioTrackListItem : INotifyPropertyChanged
    {
        private bool _isSelected = true;

        public int RelativeIndex { get; init; }
        public int StreamIndex { get; init; }
        public string CodecName { get; init; } = string.Empty;
        public string PrimaryLabel { get; init; } = string.Empty;
        public string DetailLabel { get; init; } = string.Empty;

        public bool IsSelected
        {
            get => _isSelected;
            set
            {
                if (_isSelected == value) return;
                _isSelected = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsSelected)));
            }
        }

        public event PropertyChangedEventHandler? PropertyChanged;
    }

    private readonly MpvHost _mpvHost;
    private readonly QueueViewModel _queueViewModel = new();
    private readonly DispatcherTimer _queueStatsTimer;
    private readonly MergeViewModel _mergeViewModel = new();
    private readonly PresetManagerService _presetManager = new();
    private readonly CancellationTokenSource _startupCts = new();
    private readonly EncodePreset _currentPreset = EncodePreset.BuiltInPresets[0].Clone();
    private readonly MergeOptions _mergeOptions = new();
    private readonly SplitOptions _splitOptions = new();
    private readonly VideoTransformOptions _videoTransform = new();
    private readonly AudioStreamOptions _audioOptions = new();
    private readonly ChapterOptions _chapterOptions = new();
    private readonly ObservableCollection<AudioTrackListItem> _audioTrackItems = [];
    private readonly ObservableCollection<AudioTrackEncodeConfig> _convertAudioTracks = [];
    private readonly ObservableCollection<ChapterMarker> _chapterItems = [];
    private readonly ObservableCollection<SourceTitleItem> _sourceTitles = [];

    private CancellationTokenSource? _mediaProbeCts;
    private CancellationTokenSource? _exportCts;
    private HardwareDetectionResult? _hardwareResult;
    private MediaInfo? _currentMediaInfo;
    private string _activePresetId = EncodePreset.BuiltInPresets[0].Id;

    private string _activeModule = "CutSplit";
    private bool _isAutoSplitSubMode;
    private CutAccuracyMode _cutAccuracyMode = CutAccuracyMode.FrameAccurate;
    private bool _isRemoveSegmentMode;
    private bool _hasInitializedDefaultSegmentForCurrentFile;
    private bool _isUpdatingTimecodeInputs;
    private bool _isPreviewingSegment;
    private double _previewSegmentEndSeconds;
    private string? _lastExportedOutputPath;
    private bool _lastExportedIsFolder;
    private bool _isDraggingSeekSlider;
    private bool _isUpdatingSeekSlider;
    private bool _isUpdatingSegmentList;
    private bool _isUpdatingConvertUi;
    private bool _isUpdatingMergeUi;
    private bool _isUpdatingAudioUi;
    private bool _isUpdatingTrackEditor;
    private bool _isUpdatingAudioRulesUi;
    private bool _isUpdatingChaptersUi;
    private bool _isUpdatingVisualUi;
    private bool _isUpdatingTitleSelector;
    private bool _isExporting;
    private bool _isDetectingAutoCrop;

    public MainWindow()
    {
        InitializeComponent();

        _mpvHost = new MpvHost();
        _mpvHost.MediaLoaded += MpvHost_MediaLoaded;
        _mpvHost.PlaybackStateChanged += MpvHost_PlaybackStateChanged;
        _mpvHost.PositionChanged += MpvHost_PositionChanged;
        MpvViewportHost.Child = _mpvHost;

        QueueWorkspacePanel.DataContext = _queueViewModel;
        QueueInspectorCard.DataContext = _queueViewModel;
        QueueControlsCard.DataContext = _queueViewModel;
        _queueViewModel.PropertyChanged += QueueViewModel_PropertyChanged;
        _queueViewModel.TelemetryUpdated += QueueViewModel_TelemetryUpdated;
        _queueViewModel.LogUpdated += QueueViewModel_LogUpdated;
        _queueViewModel.QuitApplicationRequested += (_, _) => Dispatcher.Invoke(() => Application.Current.Shutdown());

        _queueStatsTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(500)
        };
        _queueStatsTimer.Tick += (_, _) => _queueViewModel.RefreshActiveJobTimers();

        MergeWorkspacePanel.DataContext = _mergeViewModel;
        _mergeViewModel.StateChanged += MergeViewModel_StateChanged;
        _mergeOptions.ReencodePreset.QualityValue = 22;
        AudioTracksItemsControl.ItemsSource = _audioTrackItems;
        AudioTrackConfigsListBox.ItemsSource = _convertAudioTracks;
        ChaptersItemsControl.ItemsSource = _chapterItems;
        AudioRuleFallbackEncoderComboBox.ItemsSource = AudioCodecCatalog.FallbackEncoders;
        TitleSelectorComboBox.ItemsSource = _sourceTitles;
        _presetManager.PresetsChanged += PresetManager_PresetsChanged;

        InitializeConvertControls();
    }

    private async void Window_Loaded(object sender, RoutedEventArgs e)
    {
        if (!string.IsNullOrEmpty(_mpvHost.InitializationError))
        {
            MpvErrorText.Text = _mpvHost.InitializationError;
            MpvErrorText.Visibility = Visibility.Visible;
        }

        UpdateSmartModeBadge();
        RefreshConvertPreviewUi();
        RefreshVisualToolsUi();
        RefreshAudioStreamUi();
        RefreshConvertAudioTabUi();
        RefreshChaptersTabUi();
        RefreshMergeUi();
        RefreshSplitEstimateUi();
        RefreshActionBarButtons();
        await DetectHardwareAsync();
    }

    private void Window_Closed(object? sender, EventArgs e)
    {
        _queueStatsTimer.Stop();
        _queueViewModel.Stop();
        _mediaProbeCts?.Cancel();
        _mediaProbeCts?.Dispose();
        _exportCts?.Cancel();
        _exportCts?.Dispose();
        _startupCts.Cancel();
        _startupCts.Dispose();
        _mpvHost.Dispose();
    }

    private async Task DetectHardwareAsync()
    {
        try
        {
            _hardwareResult = await HardwareDetector.DetectAsync(_startupCts.Token);
            ApplyHardwareDetectionUi(_hardwareResult);
        }
        catch (OperationCanceledException)
        {
            // Window closed during detection
        }
    }

    private void ApplyHardwareDetectionUi(HardwareDetectionResult result)
    {
        HardwareAcceleratorInfo rec = result.Recommended;

        RailHardwareText.Text = rec.ShortBadge;
        RailHardwareIcon.Foreground = rec.IsHardwareAccelerated
            ? (Brush)FindResource("StudioGpuBrush")
            : (Brush)FindResource("StudioTextSecondaryBrush");

        HardwareCardShortText.Text = rec.ShortBadge;
        HardwareCardTitleText.Text = rec.DisplayName;

        if (result.FfmpegPath is null)
        {
            HardwareCardDetailText.Text = "bin_tools/ffmpeg.exe bulunamadı";
            StatusBarText.Text = "Uyarı • bin_tools/ffmpeg.exe bulunamadı";
            StatusDot.Fill = (Brush)FindResource("StudioWarningBrush");
        }
        else if (rec.IsHardwareAccelerated)
        {
            string availableNames = string.Join(", ", result.AvailableAccelerators.Select(a => a.ShortBadge));
            HardwareCardDetailText.Text = $"1 karelik test başarılı • Kullanılabilir: {availableNames}";
            StatusBarText.Text = $"Hazır • {rec.DisplayName} algılandı";
            StatusDot.Fill = (Brush)FindResource("StudioLosslessBrush");
        }
        else
        {
            HardwareCardDetailText.Text = "Donanım kodlayıcı bulunamadı, CPU yedek modu aktif";
            StatusBarText.Text = "Hazır • CPU yazılım kodlama modu";
            StatusDot.Fill = (Brush)FindResource("StudioLosslessBrush");
        }

        SetCodecPillState(CodecH264Pill, rec.SupportsH264, rec.IsHardwareAccelerated);
        SetCodecPillState(CodecHevcPill, rec.SupportsHevc, rec.IsHardwareAccelerated);
        SetCodecPillState(CodecAv1Pill, rec.SupportsAv1, rec.IsHardwareAccelerated);

        RefreshVideoEncoderList();
        RefreshConvertPreviewUi();
        RefreshMergeUi();
        RefreshCutModeInfoUi();
        UpdateSmartModeBadge();
    }

    private void SetCodecPillState(Border pill, bool supported, bool isGpu)
    {
        var label = pill.Child as System.Windows.Controls.TextBlock;
        if (!supported)
        {
            pill.Background = (Brush)FindResource("StudioBgBrush");
            pill.BorderBrush = (Brush)FindResource("StudioBorderBrush");
            if (label is not null)
                label.Foreground = (Brush)FindResource("StudioTextMutedBrush");
            return;
        }

        if (isGpu)
        {
            pill.Background = (Brush)FindResource("StudioGpuBgBrush");
            pill.BorderBrush = (Brush)FindResource("StudioGpuBrush");
            if (label is not null)
                label.Foreground = (Brush)FindResource("StudioGpuBrush");
        }
        else
        {
            pill.Background = (Brush)FindResource("StudioSurfaceHoverBrush");
            pill.BorderBrush = (Brush)FindResource("StudioBorderBrush");
            if (label is not null)
                label.Foreground = (Brush)FindResource("StudioTextPrimaryBrush");
        }
    }

    private void ModuleNav_Checked(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded || sender is not RadioButton rb || rb.Tag is not string moduleKey)
            return;

        _activeModule = moduleKey;

        bool isCutSplit = moduleKey == "CutSplit";
        bool isMerge = moduleKey == "Merge";
        bool isConvert = moduleKey == "Convert";
        bool isQueue = moduleKey == "Queue";

        EditorCenterArea.Visibility = (isQueue || isMerge) ? Visibility.Collapsed : Visibility.Visible;
        MergeWorkspacePanel.Visibility = isMerge ? Visibility.Visible : Visibility.Collapsed;
        QueueWorkspacePanel.Visibility = isQueue ? Visibility.Visible : Visibility.Collapsed;

        CutSplitSubModeCard.Visibility = isCutSplit ? Visibility.Visible : Visibility.Collapsed;
        LosslessCutCard.Visibility = (isCutSplit && !_isAutoSplitSubMode) ? Visibility.Visible : Visibility.Collapsed;
        AutoSplitCard.Visibility = (isCutSplit && _isAutoSplitSubMode) ? Visibility.Visible : Visibility.Collapsed;
        MergeSettingsCard.Visibility = isMerge ? Visibility.Visible : Visibility.Collapsed;
        ConvertSettingsCard.Visibility = isConvert ? Visibility.Visible : Visibility.Collapsed;
        AudioStreamCard.Visibility = (isCutSplit && !_isAutoSplitSubMode) ? Visibility.Visible : Visibility.Collapsed;
        ConvertAudioExtrasPanel.Visibility = Visibility.Collapsed;
        SourceMediaAnalysisCard.Visibility = isQueue ? Visibility.Collapsed : Visibility.Visible;
        QueueInspectorCard.Visibility = isQueue ? Visibility.Visible : Visibility.Collapsed;
        QueueControlsCard.Visibility = isQueue ? Visibility.Visible : Visibility.Collapsed;

        switch (moduleKey)
        {
            case "CutSplit":
                RightPanelModuleTitle.Text = "Kes & Böl Ayarları";
                RightPanelModuleSubtitle.Text = _isAutoSplitSubMode
                    ? "Videoyu süreye, hedef dosya boyutuna (MB) veya eşit parçalara kayıpsız olarak otomatik bölün."
                    : "Tam Kare hassas kesim, Akıllı Hızlı (Bandicut modu) veya keyframe hizalı Kayıpsız Kopya.";
                RefreshCutModeInfoUi();
                RefreshSplitEstimateUi();
                break;

            case "Merge":
                RightPanelModuleTitle.Text = "Birleştirme Ayarları";
                RightPanelModuleSubtitle.Text = "Aynı formattaki klipleri kayıpsız concat ile veya farklı formatları GPU ölçekleyerek birleştirin.";
                MergeAddActiveVideoButton.Visibility = _mpvHost.IsMediaLoaded ? Visibility.Visible : Visibility.Collapsed;
                RefreshMergeUi();
                break;

            case "Convert":
                RightPanelModuleTitle.Text = "Format Dönüştürme";
                RightPanelModuleSubtitle.Text = "Özet, Boyutlar, Video, çoklu Ses parçaları/kuralları ve Bölüm işaretçileri.";
                RefreshConvertPreviewUi();
                RefreshVisualToolsUi();
                RefreshAudioStreamUi();
                RefreshConvertAudioTabUi();
                RefreshChaptersTabUi();
                break;

            case "Queue":
                RightPanelModuleTitle.Text = "Toplu İşlem Kuyruğu";
                RightPanelModuleSubtitle.Text = "İş özeti, kodlama istatistikleri ve canlı etkinlik günlüğünü takip edin.";
                RefreshQueueLogTextBox(scrollToEnd: true);
                break;
        }

        UpdateSmartModeBadge();
        RefreshActionBarButtons();
    }

    private void UpdateSmartModeBadge()
    {
        if (_activeModule == "Merge")
        {
            bool willReencode = _mergeOptions.Mode == MergeMode.ForceReencode ||
                                (_mergeOptions.Mode == MergeMode.Auto &&
                                 _mergeViewModel.CanMerge &&
                                 _mergeViewModel.Compatibility.AllClipsProbed &&
                                 !_mergeViewModel.Compatibility.CanLosslessConcat);

            if (!willReencode)
            {
                SmartModeBadge.Background = (Brush)FindResource("StudioLosslessBgBrush");
                SmartModeBadge.BorderBrush = (Brush)FindResource("StudioLosslessBrush");
                SmartModeDot.Fill = (Brush)FindResource("StudioLosslessBrush");
                SmartModeText.Foreground = (Brush)FindResource("StudioLosslessBrush");
                SmartModeText.Text = "Kayıpsız Concat";
                return;
            }

            HardwareAcceleratorInfo? mergeHw = _hardwareResult?.Recommended;
            ResolvedEncoderInfo mergeResolved = _mergeOptions.ReencodePreset.ResolveEncoder(mergeHw);

            if (mergeResolved.IsHardwareAccelerated)
            {
                SmartModeBadge.Background = (Brush)FindResource("StudioGpuBgBrush");
                SmartModeBadge.BorderBrush = (Brush)FindResource("StudioGpuBrush");
                SmartModeDot.Fill = (Brush)FindResource("StudioGpuBrush");
                SmartModeText.Foreground = (Brush)FindResource("StudioGpuBrush");
                SmartModeText.Text = $"GPU Ölçekle ({mergeResolved.ShortBadge})";
            }
            else
            {
                SmartModeBadge.Background = (Brush)FindResource("StudioAccentBgBrush");
                SmartModeBadge.BorderBrush = (Brush)FindResource("StudioAccentBrush");
                SmartModeDot.Fill = (Brush)FindResource("StudioAccentBrush");
                SmartModeText.Foreground = (Brush)FindResource("StudioAccentBrush");
                SmartModeText.Text = "CPU Ölçekle";
            }

            return;
        }

        if (_activeModule == "CutSplit")
        {
            if (_isAutoSplitSubMode)
            {
                SmartModeBadge.Background = (Brush)FindResource("StudioLosslessBgBrush");
                SmartModeBadge.BorderBrush = (Brush)FindResource("StudioLosslessBrush");
                SmartModeDot.Fill = (Brush)FindResource("StudioLosslessBrush");
                SmartModeText.Foreground = (Brush)FindResource("StudioLosslessBrush");
                SmartModeText.Text = "Kayıpsız Bölme";
                return;
            }

            switch (_cutAccuracyMode)
            {
                case CutAccuracyMode.SmartCut:
                    SmartModeBadge.Background = (Brush)FindResource("StudioLosslessBgBrush");
                    SmartModeBadge.BorderBrush = (Brush)FindResource("StudioLosslessBrush");
                    SmartModeDot.Fill = (Brush)FindResource("StudioLosslessBrush");
                    SmartModeText.Foreground = (Brush)FindResource("StudioLosslessBrush");
                    SmartModeText.Text = "Akıllı Hızlı";
                    return;

                case CutAccuracyMode.KeyframeCopy:
                    SmartModeBadge.Background = (Brush)FindResource("StudioLosslessBgBrush");
                    SmartModeBadge.BorderBrush = (Brush)FindResource("StudioLosslessBrush");
                    SmartModeDot.Fill = (Brush)FindResource("StudioLosslessBrush");
                    SmartModeText.Foreground = (Brush)FindResource("StudioLosslessBrush");
                    SmartModeText.Text = "Kayıpsız Kopya";
                    return;

                default:
                    HardwareAcceleratorInfo? cutHw = _hardwareResult?.Recommended;
                    if (cutHw is { IsHardwareAccelerated: true })
                    {
                        SmartModeBadge.Background = (Brush)FindResource("StudioGpuBgBrush");
                        SmartModeBadge.BorderBrush = (Brush)FindResource("StudioGpuBrush");
                        SmartModeDot.Fill = (Brush)FindResource("StudioGpuBrush");
                        SmartModeText.Foreground = (Brush)FindResource("StudioGpuBrush");
                        SmartModeText.Text = $"Tam Kare ({cutHw.ShortBadge})";
                    }
                    else
                    {
                        SmartModeBadge.Background = (Brush)FindResource("StudioAccentBgBrush");
                        SmartModeBadge.BorderBrush = (Brush)FindResource("StudioAccentBrush");
                        SmartModeDot.Fill = (Brush)FindResource("StudioAccentBrush");
                        SmartModeText.Foreground = (Brush)FindResource("StudioAccentBrush");
                        SmartModeText.Text = "Tam Kare (CPU)";
                    }
                    return;
            }
        }

        bool isReencodeMode = _activeModule == "Convert";

        if (!isReencodeMode)
        {
            SmartModeBadge.Background = (Brush)FindResource("StudioLosslessBgBrush");
            SmartModeBadge.BorderBrush = (Brush)FindResource("StudioLosslessBrush");
            SmartModeDot.Fill = (Brush)FindResource("StudioLosslessBrush");
            SmartModeText.Foreground = (Brush)FindResource("StudioLosslessBrush");
            SmartModeText.Text = "Kayıpsız Kopya";
            return;
        }

        HardwareAcceleratorInfo? hw = _hardwareResult?.Recommended;
        ResolvedEncoderInfo resolved = _currentPreset.ResolveEncoder(hw);

        if (resolved.IsHardwareAccelerated)
        {
            SmartModeBadge.Background = (Brush)FindResource("StudioGpuBgBrush");
            SmartModeBadge.BorderBrush = (Brush)FindResource("StudioGpuBrush");
            SmartModeDot.Fill = (Brush)FindResource("StudioGpuBrush");
            SmartModeText.Foreground = (Brush)FindResource("StudioGpuBrush");
            SmartModeText.Text = $"GPU Hızlandırma ({resolved.ShortBadge})";
        }
        else
        {
            SmartModeBadge.Background = (Brush)FindResource("StudioAccentBgBrush");
            SmartModeBadge.BorderBrush = (Brush)FindResource("StudioAccentBrush");
            SmartModeDot.Fill = (Brush)FindResource("StudioAccentBrush");
            SmartModeText.Foreground = (Brush)FindResource("StudioAccentBrush");
            SmartModeText.Text = "CPU Kodlama";
        }
    }

    private void OpenFile_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = "Video Dosyası / Çoklu Dosya Seç",
            Multiselect = true,
            Filter = "Video Dosyaları|*.mp4;*.mkv;*.mov;*.webm;*.avi;*.m4v;*.ts;*.m2ts;*.flv;*.wmv;*.mpg;*.mpeg|Tüm Dosyalar|*.*"
        };

        if (dialog.ShowDialog(this) == true && dialog.FileNames.Length > 0)
        {
            LoadSourceFiles(dialog.FileNames);
        }
    }

    private void OpenFolder_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog
        {
            Title = "Video Klasörü Seç (Çoklu Kaynak)"
        };

        if (dialog.ShowDialog(this) != true || string.IsNullOrWhiteSpace(dialog.FolderName))
            return;

        List<string> videos = EnumerateVideoFilesInFolder(dialog.FolderName);
        if (videos.Count == 0)
        {
            StatusDot.Fill = (Brush)FindResource("StudioWarningBrush");
            StatusBarText.Text = $"Uyarı • Seçilen klasörde desteklenen video dosyası bulunamadı: {Path.GetFileName(dialog.FolderName)}";
            return;
        }

        LoadSourceFiles(videos, Path.GetFileName(dialog.FolderName));
    }

    private void OpenSourceMenuButton_Click(object sender, RoutedEventArgs e)
    {
        if (OpenSourceContextMenu is not null)
        {
            OpenSourceContextMenu.PlacementTarget = OpenSourceMenuButton;
            OpenSourceContextMenu.IsOpen = true;
        }
    }

    private void LoadSourceFiles(IEnumerable<string> filePaths, string? sourceFolderLabel = null)
    {
        List<string> validFiles = filePaths
            .Where(File.Exists)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (validFiles.Count == 0)
            return;

        _isUpdatingTitleSelector = true;
        _sourceTitles.Clear();
        for (int i = 0; i < validFiles.Count; i++)
        {
            _sourceTitles.Add(SourceTitleItem.FromPath(validFiles[i], i + 1));
        }

        TitleSelectorComboBox.SelectedIndex = 0;
        _isUpdatingTitleSelector = false;

        RefreshTitleSelectorUi();
        LoadVideoFile(validFiles[0], syncSourceCollection: false);

        if (validFiles.Count > 1)
        {
            string label = string.IsNullOrWhiteSpace(sourceFolderLabel)
                ? $"{validFiles.Count} video kaynağı yüklendi"
                : $"'{sourceFolderLabel}' klasöründen {validFiles.Count} video yüklendi";
            StatusBarText.Text = $"{label} • Üstteki Başlık listesinden hızlıca geçiş yapabilirsiniz.";
        }
    }

    private void TitleSelectorComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isUpdatingTitleSelector || TitleSelectorComboBox.SelectedItem is not SourceTitleItem item)
            return;

        RefreshTitleSelectorUi();
        if (!string.Equals(_mpvHost.CurrentFilePath, item.FilePath, StringComparison.OrdinalIgnoreCase))
        {
            LoadVideoFile(item.FilePath, syncSourceCollection: false);
        }
    }

    private void PrevTitle_Click(object sender, RoutedEventArgs e)
    {
        if (_sourceTitles.Count <= 1) return;
        int idx = TitleSelectorComboBox.SelectedIndex;
        if (idx > 0)
        {
            TitleSelectorComboBox.SelectedIndex = idx - 1;
        }
    }

    private void NextTitle_Click(object sender, RoutedEventArgs e)
    {
        if (_sourceTitles.Count <= 1) return;
        int idx = TitleSelectorComboBox.SelectedIndex;
        if (idx >= 0 && idx < _sourceTitles.Count - 1)
        {
            TitleSelectorComboBox.SelectedIndex = idx + 1;
        }
    }

    private void RefreshTitleSelectorUi()
    {
        if (!IsLoaded) return;

        int count = _sourceTitles.Count;
        int idx = TitleSelectorComboBox.SelectedIndex;

        TitleSelectorComboBox.IsEnabled = count > 0;
        PrevTitleButton.IsEnabled = count > 1 && idx > 0;
        NextTitleButton.IsEnabled = count > 1 && idx >= 0 && idx < count - 1;

        SourceCountBadge.Visibility = count > 1 ? Visibility.Visible : Visibility.Collapsed;
        if (count > 1 && idx >= 0)
        {
            SourceCountBadgeText.Text = $"{idx + 1} / {count}";
        }

        bool hasAnySource = count > 0 || _mpvHost.IsMediaLoaded;
        TopAddQueuePrimaryButton.IsEnabled = hasAnySource && !_isExporting;
        TopAddQueueMenuButton.IsEnabled = hasAnySource && !_isExporting;

        MenuAddCurrentItem.IsEnabled = _mpvHost.IsMediaLoaded;
        MenuAddAllItem.Header = count > 1 ? $"Tümünü Ekle ({count} başlık)" : "Tümünü Ekle";
        MenuAddAllItem.IsEnabled = hasAnySource;
        MenuAddSelectedItem.IsEnabled = hasAnySource;
    }

    private static List<string> EnumerateVideoFilesInFolder(string folderPath)
    {
        try
        {
            return Directory.EnumerateFiles(folderPath, "*.*", SearchOption.TopDirectoryOnly)
                .Where(f => SupportedVideoExtensions.Contains(Path.GetExtension(f)))
                .OrderBy(f => f, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }
        catch
        {
            return [];
        }
    }

    private void LoadVideoFile(string filePath, bool syncSourceCollection = true)
    {
        if (!File.Exists(filePath))
            return;

        if (!_mpvHost.IsMpvInitialized && !string.IsNullOrEmpty(_mpvHost.InitializationError))
        {
            MpvErrorText.Text = _mpvHost.InitializationError;
            MpvErrorText.Visibility = Visibility.Visible;
            StatusBarText.Text = $"Hata • {_mpvHost.InitializationError}";
            StatusDot.Fill = (Brush)FindResource("StudioWarningBrush");
            return;
        }

        if (syncSourceCollection)
        {
            SourceTitleItem? existing = _sourceTitles.FirstOrDefault(
                s => string.Equals(s.FilePath, filePath, StringComparison.OrdinalIgnoreCase));

            _isUpdatingTitleSelector = true;
            if (existing is null)
            {
                _sourceTitles.Clear();
                var single = SourceTitleItem.FromPath(filePath, 1);
                _sourceTitles.Add(single);
                TitleSelectorComboBox.SelectedItem = single;
            }
            else
            {
                TitleSelectorComboBox.SelectedItem = existing;
            }
            _isUpdatingTitleSelector = false;
        }

        _mediaProbeCts?.Cancel();
        _mediaProbeCts?.Dispose();
        _mediaProbeCts = new CancellationTokenSource();

        _currentMediaInfo = null;
        _hasInitializedDefaultSegmentForCurrentFile = false;
        CancelSegmentPreview(pausePlayback: false);
        ResetVisualAndAudioState();
        Timeline.Reset();
        RefreshSegmentUi();

        EmptyStateOverlay.Visibility = Visibility.Collapsed;
        MpvViewportHost.Visibility = Visibility.Visible;

        _mpvHost.LoadFile(filePath, startPaused: false);

        string fileName = Path.GetFileName(filePath);
        ActiveFileNameText.Text = fileName;
        ActiveFilePill.Visibility = Visibility.Visible;
        MediaInfoFileText.Text = fileName;
        MediaInfoResolutionText.Text = "Analiz ediliyor...";
        MediaInfoCodecFpsText.Text = "--";
        MediaInfoStreamsText.Text = "--";
        MediaInfoKeyframesText.Text = "Taranıyor...";
        StatusBarText.Text = $"Yüklendi • {fileName} (medya analiz ediliyor...)";

        SetPlaybackControlsEnabled(true);
        RefreshTitleSelectorUi();
        MergeAddActiveVideoButton.Visibility = Visibility.Visible;
        _ = AnalyzeLoadedMediaAsync(filePath, _mediaProbeCts.Token);
    }

    private async Task AnalyzeLoadedMediaAsync(string filePath, CancellationToken ct)
    {
        try
        {
            MediaInfo? info = await FFprobeService.ProbeMediaAsync(filePath, ct);
            if (ct.IsCancellationRequested || info is null)
                return;

            _currentMediaInfo = info;

            SourceTitleItem? matchingTitle = _sourceTitles.FirstOrDefault(
                s => string.Equals(s.FilePath, filePath, StringComparison.OrdinalIgnoreCase));
            if (matchingTitle is not null)
            {
                matchingTitle.CachedMediaInfo = info;
            }

            MediaInfoResolutionText.Text = info.ResolutionText;
            MediaInfoCodecFpsText.Text = $"{info.VideoCodec.ToUpperInvariant()} • {(info.Fps > 0 ? $"{info.Fps:0.##} fps" : "--")}";
            MediaInfoDurationText.Text = $"{FormatTimecode(info.DurationSeconds)} • {info.BitRateText}";
            MediaInfoStreamsText.Text = $"{info.AudioStreams.Count} Ses / {info.SubtitleStreams.Count} Altyazı";

            if (info.DurationSeconds > 0)
            {
                double prevDur = Timeline.Duration;
                if (!_hasInitializedDefaultSegmentForCurrentFile)
                {
                    Timeline.InitializeFullVideoSegment(info.DurationSeconds);
                    _hasInitializedDefaultSegmentForCurrentFile = true;
                    if (_isRemoveSegmentMode)
                        Timeline.ShrinkFullSegmentForRemoveMode(_mpvHost.Position);
                }
                else
                {
                    Timeline.UpdateFullSegmentEndIfUntouched(prevDur, info.DurationSeconds);
                }

                TotalDurationText.Text = FormatTimecode(info.DurationSeconds);
                if (!_isDraggingSeekSlider)
                {
                    _isUpdatingSeekSlider = true;
                    SeekSlider.Maximum = info.DurationSeconds;
                    _isUpdatingSeekSlider = false;
                }
            }

            PopulateAudioTracksFromMedia(info);
            PopulateChaptersFromMedia(info);
            RefreshConvertPreviewUi();
            RefreshVisualToolsUi();
            RefreshSplitEstimateUi();
            RefreshCutModeInfoUi();

            Task<IReadOnlyList<double>> keyframesTask = FFprobeService.ProbeKeyframesAsync(filePath, ct, info.FormatStartTime);
            Task<float[]> waveformTask = info.AudioStreams.Count > 0
                ? FFprobeService.ExtractWaveformPeaksAsync(filePath, 700, ct)
                : Task.FromResult(Array.Empty<float>());

            IReadOnlyList<double> keyframes = await keyframesTask;
            if (!ct.IsCancellationRequested)
            {
                _currentMediaInfo = _currentMediaInfo with { Keyframes = keyframes };
                Timeline.SetKeyframes(keyframes);
                MediaInfoKeyframesText.Text = $"{keyframes.Count} nokta";
                RefreshCutModeInfoUi();
            }

            float[] peaks = await waveformTask;
            if (!ct.IsCancellationRequested && peaks.Length > 0)
            {
                Timeline.SetWaveformPeaks(peaks);
            }

            if (!ct.IsCancellationRequested)
            {
                StatusBarText.Text = $"Hazır • {Path.GetFileName(filePath)} ({info.ResolutionText}, {keyframes.Count} keyframe)";
            }
        }
        catch (OperationCanceledException)
        {
            // Superseded by another file load or stop
        }
        catch
        {
            if (!ct.IsCancellationRequested)
                MediaInfoKeyframesText.Text = "Alınamadı";
        }
    }

    private void SetPlaybackControlsEnabled(bool enabled)
    {
        PrevKeyframeButton.IsEnabled = enabled;
        PlayPauseButton.IsEnabled = enabled;
        StepBackButton.IsEnabled = enabled;
        StepForwardButton.IsEnabled = enabled;
        NextKeyframeButton.IsEnabled = enabled;
        StopButton.IsEnabled = enabled;
        SeekSlider.IsEnabled = enabled;
        PlaybackSpeedComboBox.IsEnabled = enabled;
        MarkInButton.IsEnabled = enabled;
        MarkOutButton.IsEnabled = enabled;
        SegmentStartTextBox.IsEnabled = enabled && Timeline.SelectedSegment is not null;
        SegmentEndTextBox.IsEnabled = enabled && Timeline.SelectedSegment is not null;
        PreviewSegmentButton.IsEnabled = enabled && Timeline.SelectedSegment is not null;
        SplitSegmentButton.IsEnabled = enabled;
        ResetSelectionButton.IsEnabled = enabled;
        QuickCropButton.IsEnabled = enabled;
        OpenCropOverlayButton.IsEnabled = enabled;
        AutoCropButton.IsEnabled = enabled && !_isDetectingAutoCrop;
        AddSegmentButton.IsEnabled = enabled;
        DeleteSegmentButton.IsEnabled = enabled && Timeline.SelectedSegment is not null;
        ZoomInButton.IsEnabled = enabled;
        ZoomOutButton.IsEnabled = enabled;
        ZoomResetButton.IsEnabled = enabled;
        RefreshAudioStreamUi();
        RefreshActionBarButtons();
    }

    private void MpvHost_MediaLoaded(object? sender, string filePath)
    {
        Dispatcher.Invoke(() =>
        {
            PlayPauseIcon.Symbol = SymbolRegular.Pause24;
        });
    }

    private void MpvHost_PlaybackStateChanged(object? sender, bool isPaused)
    {
        Dispatcher.Invoke(() =>
        {
            PlayPauseIcon.Symbol = isPaused ? SymbolRegular.Play24 : SymbolRegular.Pause24;
            if (isPaused && _isPreviewingSegment)
                CancelSegmentPreview(pausePlayback: false);
        });
    }

    private void MpvHost_PositionChanged(object? sender, MpvPositionChangedEventArgs e)
    {
        if (!_mpvHost.IsMediaLoaded)
            return;

        double duration = e.DurationSeconds > 0
            ? e.DurationSeconds
            : (_currentMediaInfo?.DurationSeconds ?? 0);

        if (duration > 0)
        {
            TotalDurationText.Text = FormatTimecode(duration);
            if (!_hasInitializedDefaultSegmentForCurrentFile)
            {
                Timeline.InitializeFullVideoSegment(duration);
                _hasInitializedDefaultSegmentForCurrentFile = true;
                if (_isRemoveSegmentMode)
                    Timeline.ShrinkFullSegmentForRemoveMode(e.PositionSeconds);
            }
            else if (Timeline.Duration <= 0 || Math.Abs(Timeline.Duration - duration) > 0.5)
            {
                Timeline.UpdateFullSegmentEndIfUntouched(Timeline.Duration, duration);
            }

            if (!_isDraggingSeekSlider)
            {
                _isUpdatingSeekSlider = true;
                SeekSlider.Maximum = duration;
                SeekSlider.Value = Math.Clamp(e.PositionSeconds, 0, duration);
                _isUpdatingSeekSlider = false;
            }
        }

        if (!_isDraggingSeekSlider)
        {
            CurrentTimeText.Text = FormatTimecode(e.PositionSeconds);
            Timeline.CurrentPosition = e.PositionSeconds;
        }

        if (_isPreviewingSegment && e.PositionSeconds >= _previewSegmentEndSeconds - 0.02)
        {
            double endPos = _previewSegmentEndSeconds;
            CancelSegmentPreview(pausePlayback: true);
            _mpvHost.SeekAbsolute(endPos);
            CurrentTimeText.Text = FormatTimecode(endPos);
            Timeline.CurrentPosition = endPos;
        }
    }

    private void Viewport_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (_mpvHost.IsMediaLoaded)
            _mpvHost.TogglePlayPause();
    }

    private void PlayPause_Click(object sender, RoutedEventArgs e) => _mpvHost.TogglePlayPause();

    private void StepBack_Click(object sender, RoutedEventArgs e)
    {
        CancelSegmentPreview(pausePlayback: false);
        _mpvHost.StepBackward();
    }

    private void StepForward_Click(object sender, RoutedEventArgs e)
    {
        CancelSegmentPreview(pausePlayback: false);
        _mpvHost.StepForward();
    }

    private void PrevKeyframe_Click(object sender, RoutedEventArgs e) => JumpToPreviousKeyframe();

    private void NextKeyframe_Click(object sender, RoutedEventArgs e) => JumpToNextKeyframe();

    private void JumpToPreviousKeyframe()
    {
        if (!_mpvHost.IsMediaLoaded) return;
        double? prevKf = Timeline.FindPreviousKeyframe(_mpvHost.Position);
        if (!prevKf.HasValue) return;

        CancelSegmentPreview(pausePlayback: false);
        _mpvHost.SeekAbsolute(prevKf.Value);
        Timeline.CurrentPosition = prevKf.Value;
        CurrentTimeText.Text = FormatTimecode(prevKf.Value);
    }

    private void JumpToNextKeyframe()
    {
        if (!_mpvHost.IsMediaLoaded) return;
        double? nextKf = Timeline.FindNextKeyframe(_mpvHost.Position);
        if (!nextKf.HasValue) return;

        CancelSegmentPreview(pausePlayback: false);
        _mpvHost.SeekAbsolute(nextKf.Value);
        Timeline.CurrentPosition = nextKf.Value;
        CurrentTimeText.Text = FormatTimecode(nextKf.Value);
    }

    private void PlaybackSpeedComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!IsLoaded || PlaybackSpeedComboBox.SelectedItem is not ComboBoxItem { Tag: string tag })
            return;

        if (double.TryParse(tag, NumberStyles.Float, CultureInfo.InvariantCulture, out double speed))
        {
            _mpvHost.SetSpeed(speed);
        }
    }

    private void Stop_Click(object sender, RoutedEventArgs e)
    {
        if (!_mpvHost.IsMediaLoaded)
            return;

        CancelSegmentPreview(pausePlayback: false);
        _mpvHost.StopPlayback();
        CurrentTimeText.Text = "00:00:00.000";

        _isUpdatingSeekSlider = true;
        SeekSlider.Value = 0;
        _isUpdatingSeekSlider = false;

        Timeline.CurrentPosition = 0;
    }

    private void SeekSlider_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        CancelSegmentPreview(pausePlayback: false);
        _isDraggingSeekSlider = true;
    }

    private void SeekSlider_PreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (_isDraggingSeekSlider)
        {
            _isDraggingSeekSlider = false;
            _mpvHost.SeekAbsolute(SeekSlider.Value);
            Timeline.CurrentPosition = SeekSlider.Value;
        }
    }

    private void SeekSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_isUpdatingSeekSlider || !_mpvHost.IsMediaLoaded)
            return;

        if (_isDraggingSeekSlider)
        {
            CurrentTimeText.Text = FormatTimecode(e.NewValue);
            Timeline.CurrentPosition = e.NewValue;
            _mpvHost.SeekAbsolute(e.NewValue);
        }
    }

    private void Timeline_SeekRequested(object? sender, double seconds)
    {
        if (!_mpvHost.IsMediaLoaded) return;

        CancelSegmentPreview(pausePlayback: false);
        _mpvHost.SeekAbsolute(seconds);
        CurrentTimeText.Text = FormatTimecode(seconds);

        if (!_isDraggingSeekSlider && SeekSlider.Maximum > 0)
        {
            _isUpdatingSeekSlider = true;
            SeekSlider.Value = Math.Clamp(seconds, 0, SeekSlider.Maximum);
            _isUpdatingSeekSlider = false;
        }
    }

    private void Timeline_SegmentsChanged(object? sender, EventArgs e) => RefreshSegmentUi();

    private void Timeline_SelectedSegmentChanged(object? sender, TimelineSegment? segment) => RefreshSegmentUi();

    private void Timeline_ZoomChanged(object? sender, double zoom)
    {
        ZoomLevelText.Text = $"{zoom:0.0}x";
    }

    private void MarkIn_Click(object sender, RoutedEventArgs e)
    {
        if (!_mpvHost.IsMediaLoaded) return;
        Timeline.SetInPoint(_mpvHost.Position);
    }

    private void MarkOut_Click(object sender, RoutedEventArgs e)
    {
        if (!_mpvHost.IsMediaLoaded) return;
        Timeline.SetOutPoint(_mpvHost.Position);
    }

    private void AddSegment_Click(object sender, RoutedEventArgs e)
    {
        if (!_mpvHost.IsMediaLoaded) return;
        Timeline.AddSegmentAtPlayhead();
    }

    private void SplitSegment_Click(object sender, RoutedEventArgs e)
    {
        if (!_mpvHost.IsMediaLoaded) return;
        Timeline.SplitAtPlayhead();
    }

    private void ResetSelection_Click(object sender, RoutedEventArgs e)
    {
        if (!_mpvHost.IsMediaLoaded) return;
        CancelSegmentPreview(pausePlayback: false);
        Timeline.ResetToFullVideo();
        if (_isRemoveSegmentMode)
            Timeline.ShrinkFullSegmentForRemoveMode(_mpvHost.Position);
    }

    private void PreviewSegment_Click(object sender, RoutedEventArgs e) => ToggleSegmentPreview();

    private void ToggleSegmentPreview()
    {
        if (!_mpvHost.IsMediaLoaded)
            return;

        if (_isPreviewingSegment)
        {
            CancelSegmentPreview(pausePlayback: true);
            return;
        }

        TimelineSegment? seg = Timeline.SelectedSegment;
        if (seg is null || seg.DurationSeconds < 0.05)
            return;

        StartSegmentPreview(seg);
    }

    private void StartSegmentPreview(TimelineSegment seg)
    {
        _isPreviewingSegment = true;
        _previewSegmentEndSeconds = seg.EndSeconds;
        PreviewSegmentIcon.Symbol = SymbolRegular.Pause24;
        PreviewSegmentButtonText.Text = "Durdur";

        _mpvHost.SeekAbsolute(seg.StartSeconds);
        Timeline.CurrentPosition = seg.StartSeconds;
        CurrentTimeText.Text = FormatTimecode(seg.StartSeconds);
        _mpvHost.Play();
    }

    private void CancelSegmentPreview(bool pausePlayback)
    {
        if (!_isPreviewingSegment && !pausePlayback)
            return;

        _isPreviewingSegment = false;
        PreviewSegmentIcon.Symbol = SymbolRegular.Play24;
        PreviewSegmentButtonText.Text = "Önizle";

        if (pausePlayback && _mpvHost.IsMediaLoaded)
            _mpvHost.Pause();
    }

    private void DeleteSegment_Click(object sender, RoutedEventArgs e)
    {
        Timeline.RemoveSelectedSegment();
    }

    private void PlaySegmentItem_Click(object sender, RoutedEventArgs e)
    {
        if (!_mpvHost.IsMediaLoaded || sender is not FrameworkElement { Tag: TimelineSegment seg })
            return;

        Timeline.SelectSegment(seg);
        StartSegmentPreview(seg);
    }

    private void SplitSegmentItem_Click(object sender, RoutedEventArgs e)
    {
        if (!_mpvHost.IsMediaLoaded || sender is not FrameworkElement { Tag: TimelineSegment seg })
            return;

        double playhead = _mpvHost.Position;
        double splitPoint = (playhead > seg.StartSeconds + 0.1 && playhead < seg.EndSeconds - 0.1)
            ? playhead
            : (seg.StartSeconds + seg.EndSeconds) * 0.5;

        Timeline.SplitSegment(seg, splitPoint);
    }

    private void RemoveSegmentItem_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: TimelineSegment seg })
            return;

        Timeline.RemoveSegment(seg);
    }

    private void SegmentTimeBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            CommitSegmentTimeInputs(sender as System.Windows.Controls.TextBox);
            Keyboard.ClearFocus();
            e.Handled = true;
        }
        else if (e.Key == Key.Escape)
        {
            RefreshSegmentUi();
            Keyboard.ClearFocus();
            e.Handled = true;
        }
    }

    private void SegmentTimeBox_LostFocus(object sender, RoutedEventArgs e)
    {
        CommitSegmentTimeInputs(sender as System.Windows.Controls.TextBox);
    }

    private void CommitSegmentTimeInputs(System.Windows.Controls.TextBox? sourceBox)
    {
        if (_isUpdatingTimecodeInputs || !_mpvHost.IsMediaLoaded || Timeline.SelectedSegment is null)
            return;

        TimelineSegment seg = Timeline.SelectedSegment;
        bool parsedStart = TryParseTimecode(SegmentStartTextBox.Text, out double newStart);
        bool parsedEnd = TryParseTimecode(SegmentEndTextBox.Text, out double newEnd);

        if (!parsedStart || !parsedEnd)
        {
            RefreshSegmentUi();
            return;
        }

        double maxDur = Timeline.Duration > 0 ? Timeline.Duration : (_currentMediaInfo?.DurationSeconds ?? 0);
        if (maxDur > 0)
        {
            newStart = Math.Clamp(newStart, 0, maxDur);
            newEnd = Math.Clamp(newEnd, 0, maxDur);
        }

        if (newEnd <= newStart + 0.05)
        {
            if (ReferenceEquals(sourceBox, SegmentStartTextBox))
                newEnd = Math.Min(maxDur > 0 ? maxDur : newStart + 1.0, newStart + 0.5);
            else
                newStart = Math.Max(0, newEnd - 0.5);
        }

        Timeline.UpdateSegmentRange(seg, newStart, newEnd);

        double seekTarget = ReferenceEquals(sourceBox, SegmentEndTextBox) ? seg.EndSeconds : seg.StartSeconds;
        _mpvHost.SeekAbsolute(seekTarget);
        Timeline.CurrentPosition = seekTarget;
        CurrentTimeText.Text = FormatTimecode(seekTarget);
    }

    public static bool TryParseTimecode(string? text, out double seconds)
    {
        seconds = 0;
        if (string.IsNullOrWhiteSpace(text))
            return false;

        string cleaned = text.Trim().Replace(',', '.');
        if (cleaned.StartsWith('-'))
            return false;

        string[] parts = cleaned.Split(':');
        if (parts.Length == 1)
        {
            if (double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out double s) &&
                !double.IsNaN(s) && !double.IsInfinity(s) && s >= 0)
            {
                seconds = s;
                return true;
            }
            return false;
        }

        if (parts.Length == 2)
        {
            if (int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out int min) && min >= 0 &&
                double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out double sec) && sec >= 0 && sec < 60)
            {
                seconds = min * 60.0 + sec;
                return true;
            }
            return false;
        }

        if (parts.Length == 3)
        {
            if (int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out int hr) && hr >= 0 &&
                int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out int min) && min >= 0 && min < 60 &&
                double.TryParse(parts[2], NumberStyles.Float, CultureInfo.InvariantCulture, out double sec) && sec >= 0 && sec < 60)
            {
                seconds = hr * 3600.0 + min * 60.0 + sec;
                return true;
            }
            return false;
        }

        return false;
    }

    private void CutAccuracyMode_Changed(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded) return;

        if (CutModeSmartRadio.IsChecked == true)
            _cutAccuracyMode = CutAccuracyMode.SmartCut;
        else if (CutModeKeyframeRadio.IsChecked == true)
            _cutAccuracyMode = CutAccuracyMode.KeyframeCopy;
        else
            _cutAccuracyMode = CutAccuracyMode.FrameAccurate;

        SnapKeyframeCheckBox.IsChecked = _cutAccuracyMode == CutAccuracyMode.KeyframeCopy;
        Timeline.SnapToKeyframes = SnapKeyframeCheckBox.IsChecked == true;

        RefreshCutModeInfoUi();
        UpdateSmartModeBadge();
    }

    private void CutDirection_Changed(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded) return;

        _isRemoveSegmentMode = CutRemoveSegmentsRadio.IsChecked == true;
        Timeline.IsRemoveMode = _isRemoveSegmentMode;

        if (_isRemoveSegmentMode && _mpvHost.IsMediaLoaded)
        {
            Timeline.ShrinkFullSegmentForRemoveMode(_mpvHost.Position);
        }

        TimelineHintText.Text = _isRemoveSegmentMode
            ? "Kırmızı taranmış alanlar videodan ÇIKARILIR • Kalan bölümler birleştirilir • Tutamaçları sürükleyin"
            : "Parlak alanlar korunur • Tutamaçları sürükleyin veya S / E tuşlarını kullanın • Tekerlek ile yakınlaştırın";

        RefreshSegmentUi();
    }

    private void SnapKeyframe_Changed(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded) return;
        Timeline.SnapToKeyframes = SnapKeyframeCheckBox.IsChecked == true;
    }

    private void ZoomIn_Click(object sender, RoutedEventArgs e) => Timeline.ZoomIn();

    private void ZoomOut_Click(object sender, RoutedEventArgs e) => Timeline.ZoomOut();

    private void ZoomReset_Click(object sender, RoutedEventArgs e) => Timeline.ResetZoom();

    private void SegmentsListBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isUpdatingSegmentList) return;

        if (SegmentsListBox.SelectedItem is SegmentListItem item)
        {
            Timeline.SelectSegment(item.Segment);
            if (_mpvHost.IsMediaLoaded)
            {
                CancelSegmentPreview(pausePlayback: false);
                _mpvHost.SeekAbsolute(item.Segment.StartSeconds);
                Timeline.CurrentPosition = item.Segment.StartSeconds;
                CurrentTimeText.Text = FormatTimecode(item.Segment.StartSeconds);
            }
        }
    }

    private void RefreshSegmentUi()
    {
        TimelineSegment? selected = Timeline.SelectedSegment;
        bool hasMedia = _mpvHost.IsMediaLoaded;

        _isUpdatingTimecodeInputs = true;
        if (selected is not null)
        {
            if (!SegmentStartTextBox.IsKeyboardFocused)
                SegmentStartTextBox.Text = FormatTimecode(selected.StartSeconds);
            if (!SegmentEndTextBox.IsKeyboardFocused)
                SegmentEndTextBox.Text = FormatTimecode(selected.EndSeconds);
            SelectionDurationText.Text = FormatCompactTime(selected.DurationSeconds);
        }
        else
        {
            SegmentStartTextBox.Text = "00:00:00.000";
            SegmentEndTextBox.Text = "00:00:00.000";
            SelectionDurationText.Text = "00:00.0";
        }
        _isUpdatingTimecodeInputs = false;

        SegmentStartTextBox.IsEnabled = hasMedia && selected is not null;
        SegmentEndTextBox.IsEnabled = hasMedia && selected is not null;
        PreviewSegmentButton.IsEnabled = hasMedia && selected is not null;
        SplitSegmentButton.IsEnabled = hasMedia;
        ResetSelectionButton.IsEnabled = hasMedia;
        DeleteSegmentButton.IsEnabled = hasMedia && selected is not null;
        ConvertSelectedSegmentCheckBox.IsEnabled = hasMedia && selected is not null;
        if (selected is null)
            ConvertSelectedSegmentCheckBox.IsChecked = false;

        SegmentCountText.Text = _isRemoveSegmentMode
            ? $"{Timeline.Segments.Count} çıkarılacak"
            : $"{Timeline.Segments.Count} segment";

        double totalDur = Timeline.Duration > 0 ? Timeline.Duration : (_currentMediaInfo?.DurationSeconds ?? 0);
        List<CutSegment> raw = Timeline.Segments
            .Where(s => s.DurationSeconds > 0.05)
            .Select(s => new CutSegment(s.StartSeconds, s.EndSeconds))
            .ToList();
        List<CutSegment> effective = LosslessCutService.ResolveEffectiveSegments(raw, totalDur, _isRemoveSegmentMode);
        double outDur = effective.Sum(s => s.DurationSeconds);

        if (totalDur <= 0)
        {
            EffectiveCutSummaryText.Text = "Çıktı: video yüklendiğinde hesaplanır";
        }
        else if (effective.Count == 0)
        {
            EffectiveCutSummaryText.Text = _isRemoveSegmentMode
                ? "Uyarı: Tüm video çıkarılıyor (çıktı boş!)"
                : "Uyarı: Geçerli kesim segmenti seçilmedi";
        }
        else
        {
            string prefix = _isRemoveSegmentMode ? "Kalan çıktı" : "Çıktı";
            EffectiveCutSummaryText.Text = $"{prefix}: {effective.Count} parça • Toplam {FormatCompactTime(outDur)} ({FormatTimecode(outDur)})";
        }

        RefreshConvertPreviewUi();
        RefreshCutModeInfoUi();

        _isUpdatingSegmentList = true;
        var items = new List<SegmentListItem>(Timeline.Segments.Count);
        SegmentListItem? selectedItem = null;

        for (int i = 0; i < Timeline.Segments.Count; i++)
        {
            TimelineSegment seg = Timeline.Segments[i];
            string label = _isRemoveSegmentMode ? $"✕{i + 1}" : $"#{i + 1}";
            var listItem = new SegmentListItem(
                seg,
                label,
                $"{FormatCompactTime(seg.StartSeconds)} → {FormatCompactTime(seg.EndSeconds)}",
                $"{seg.DurationSeconds:0.0}s");
            items.Add(listItem);

            if (seg == selected)
                selectedItem = listItem;
        }

        SegmentsListBox.ItemsSource = items;
        SegmentsListBox.SelectedItem = selectedItem;
        _isUpdatingSegmentList = false;
    }

    private void RefreshCutModeInfoUi()
    {
        if (CutModeInfoBorder is null || CutModeInfoText is null)
            return;

        switch (_cutAccuracyMode)
        {
            case CutAccuracyMode.SmartCut:
                CutModeInfoBorder.Background = (Brush)FindResource("StudioLosslessBgBrush");
                CutModeInfoBorder.BorderBrush = (Brush)FindResource("StudioLosslessBrush");
                CutModeInfoText.Foreground = (Brush)FindResource("StudioTextPrimaryBrush");
                CutModeInfoText.Text = "Bandicut Yüksek Hızlı gibi: yalnızca ilk GOP yeniden kodlanır, kalan kısım kayıpsız kopyalanır (uyumsuzsa Tam Kare'ye geçer).";
                break;

            case CutAccuracyMode.KeyframeCopy:
            {
                double totalDur = Timeline.Duration > 0 ? Timeline.Duration : (_currentMediaInfo?.DurationSeconds ?? 0);
                List<CutSegment> raw = Timeline.Segments.Select(s => new CutSegment(s.StartSeconds, s.EndSeconds)).ToList();
                List<CutSegment> effective = LosslessCutService.ResolveEffectiveSegments(raw, totalDur, _isRemoveSegmentMode);
                IReadOnlyList<double> keyframes = _currentMediaInfo?.Keyframes ?? [];

                double maxOffset = 0;
                foreach (CutSegment seg in effective)
                {
                    double off = LosslessCutService.EvaluateKeyframeStartOffset(keyframes, seg.StartSeconds);
                    if (off > maxOffset) maxOffset = off;
                }

                if (maxOffset > 0.05)
                {
                    CutModeInfoBorder.Background = (Brush)FindResource("StudioWarningBgBrush");
                    CutModeInfoBorder.BorderBrush = (Brush)FindResource("StudioWarningBrush");
                    CutModeInfoText.Foreground = (Brush)FindResource("StudioWarningBrush");
                    CutModeInfoText.Text = $"Uyarı: Başlangıç noktası keyframe üzerinde değil; Kayıpsız Kopya ~{maxOffset:0.0} sn geriden başlayabilir. Tam kesim için Tam Kare veya Akıllı Hızlı seçin.";
                }
                else
                {
                    CutModeInfoBorder.Background = (Brush)FindResource("StudioLosslessBgBrush");
                    CutModeInfoBorder.BorderBrush = (Brush)FindResource("StudioLosslessBrush");
                    CutModeInfoText.Foreground = (Brush)FindResource("StudioTextPrimaryBrush");
                    CutModeInfoText.Text = "En hızlı mod (-c copy): yeniden kodlama yok. Başlangıç noktası en yakın önceki keyframe ile hizalı.";
                }
                break;
            }

            default:
            {
                HardwareAcceleratorInfo? hw = _hardwareResult?.Recommended;
                bool isGpu = hw is { IsHardwareAccelerated: true };
                CutModeInfoBorder.Background = (Brush)FindResource(isGpu ? "StudioGpuBgBrush" : "StudioAccentBgBrush");
                CutModeInfoBorder.BorderBrush = (Brush)FindResource(isGpu ? "StudioGpuBrush" : "StudioAccentBrush");
                CutModeInfoText.Foreground = (Brush)FindResource("StudioTextPrimaryBrush");
                CutModeInfoText.Text = isGpu
                    ? $"Seçtiğiniz başlangıç ve bitiş karesinden birebir kesilir ({hw!.ShortBadge} hızlandırmalı); 2-3 sn fazlalık kalmaz."
                    : "Seçtiğiniz başlangıç ve bitiş karesinden birebir kesilir (CPU); 2-3 sn fazlalık kalmaz.";
                break;
            }
        }
    }

    private void SetLastExportedOutput(string path, bool isFolder)
    {
        _lastExportedOutputPath = path;
        _lastExportedIsFolder = isFolder;
        OpenLastOutputFolderButton.Visibility = Visibility.Visible;
        PlayLastOutputButton.Visibility = isFolder ? Visibility.Collapsed : Visibility.Visible;
    }

    private void OpenLastOutputFolder_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(_lastExportedOutputPath))
            return;

        try
        {
            if (_lastExportedIsFolder && Directory.Exists(_lastExportedOutputPath))
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = "explorer.exe",
                    Arguments = $"\"{_lastExportedOutputPath}\"",
                    UseShellExecute = true
                });
            }
            else if (File.Exists(_lastExportedOutputPath))
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = "explorer.exe",
                    Arguments = $"/select,\"{_lastExportedOutputPath}\"",
                    UseShellExecute = true
                });
            }
        }
        catch
        {
            // Ignore shell launch failures
        }
    }

    private void PlayLastOutput_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(_lastExportedOutputPath) || !File.Exists(_lastExportedOutputPath))
            return;

        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = _lastExportedOutputPath,
                UseShellExecute = true
            });
        }
        catch
        {
            // Ignore shell launch failures
        }
    }

    private void Mute_Click(object sender, RoutedEventArgs e)
    {
        bool nextMuted = !_mpvHost.GetIsMuted();
        _mpvHost.SetMuted(nextMuted);
        UpdateVolumeIcon(nextMuted ? 0 : VolumeSlider.Value);
    }

    private void VolumeSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!IsLoaded) return;
        _mpvHost.SetVolume(e.NewValue);
        if (e.NewValue > 0 && _mpvHost.GetIsMuted())
        {
            _mpvHost.SetMuted(false);
        }

        UpdateVolumeIcon(e.NewValue);
    }

    private void UpdateVolumeIcon(double volume)
    {
        if (volume <= 0.1)
            VolumeIcon.Symbol = SymbolRegular.SpeakerMute24;
        else if (volume < 50)
            VolumeIcon.Symbol = SymbolRegular.Speaker124;
        else
            VolumeIcon.Symbol = SymbolRegular.Speaker224;
    }

    private void InitializeConvertControls()
    {
        EncodePreset defaultPreset = _presetManager.GetDefaultPreset();
        _activePresetId = defaultPreset.Id;
        _currentPreset.CopySettingsFrom(defaultPreset);

        RefreshVideoEncoderList();
        RefreshPresetSelectors(_activePresetId);
        RefreshConvertPreviewUi();
    }

    private void ConvertTab_Checked(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded || sender is not RadioButton { Tag: string tabKey })
            return;

        ConvertSummaryTabPanel.Visibility = tabKey == "Summary" ? Visibility.Visible : Visibility.Collapsed;
        ConvertDimensionsTabPanel.Visibility = tabKey == "Dimensions" ? Visibility.Visible : Visibility.Collapsed;
        ConvertVideoTabPanel.Visibility = tabKey == "Video" ? Visibility.Visible : Visibility.Collapsed;
        ConvertAudioTabPanel.Visibility = tabKey == "Audio" ? Visibility.Visible : Visibility.Collapsed;
        ConvertChaptersTabPanel.Visibility = tabKey == "Chapters" ? Visibility.Visible : Visibility.Collapsed;
    }

    private void RefreshVideoEncoderList()
    {
        IReadOnlyList<VideoEncoderDescriptor> encoders = VideoEncoderCatalog.GetAvailableEncoders(_hardwareResult, _currentPreset.Container);
        VideoEncoderId targetId = _currentPreset.ResolveEffectiveEncoderId(_hardwareResult?.Recommended);

        bool prevUpdating = _isUpdatingConvertUi;
        _isUpdatingConvertUi = true;

        VideoEncoderComboBox.ItemsSource = encoders;
        VideoEncoderDescriptor? match = encoders.FirstOrDefault(e => e.Id == targetId)
                                        ?? encoders.FirstOrDefault();

        if (match is not null)
        {
            VideoEncoderComboBox.SelectedItem = match;
            PopulateEncoderSpecificControls(match);
        }

        _isUpdatingConvertUi = prevUpdating;
    }

    private void PopulateEncoderSpecificControls(VideoEncoderDescriptor desc)
    {
        VideoRateControlSection.Visibility = desc.SupportsRateControl ? Visibility.Visible : Visibility.Collapsed;

        // Quality slider bounds per encoder
        QualitySlider.Minimum = desc.QualityMin;
        QualitySlider.Maximum = desc.QualityMax;
        int clampedQ = Math.Clamp(_currentPreset.QualityValue, desc.QualityMin, desc.QualityMax);
        QualitySlider.Value = clampedQ;
        QualityMinLabel.Text = $"Yüksek Kalite ({desc.QualityMin})";
        QualityMaxLabel.Text = $"Küçük Boyut ({desc.QualityMax})";

        // Encoder preset slider
        if (desc.SupportsPresets)
        {
            EncoderPresetPanel.Visibility = Visibility.Visible;
            EncoderPresetSlider.Minimum = 0;
            EncoderPresetSlider.Maximum = desc.Presets.Count - 1;
            int idx = _currentPreset.ResolvePresetIndex(desc);
            EncoderPresetSlider.Value = idx;
            EncoderPresetValueText.Text = desc.Presets[idx];
        }
        else
        {
            EncoderPresetPanel.Visibility = Visibility.Collapsed;
        }

        // Tune ComboBox
        PopulateStringOptionComboBox(EncoderTuneComboBox, desc.Tunes, _currentPreset.EncoderTune, "Yok");
        EncoderTuneComboBox.IsEnabled = desc.SupportsTunes;

        // Profile ComboBox
        PopulateStringOptionComboBox(EncoderProfileComboBox, desc.Profiles, _currentPreset.EncoderProfile, "Otomatik");
        EncoderProfileComboBox.IsEnabled = desc.SupportsProfiles;

        // Level ComboBox
        PopulateStringOptionComboBox(EncoderLevelComboBox, desc.Levels, _currentPreset.EncoderLevel, "Otomatik");
        EncoderLevelComboBox.IsEnabled = desc.SupportsLevels;

        // Fast Decode
        FastDecodeCheckBox.IsEnabled = desc.SupportsFastDecode;
        if (!desc.SupportsFastDecode)
            FastDecodeCheckBox.IsChecked = false;
        else
            FastDecodeCheckBox.IsChecked = _currentPreset.FastDecode;
    }

    private static void PopulateStringOptionComboBox(
        ComboBox comboBox,
        IReadOnlyList<string> values,
        string? selectedValue,
        string emptyLabel)
    {
        comboBox.Items.Clear();

        if (values.Count == 0)
        {
            comboBox.Items.Add(new ComboBoxItem { Content = emptyLabel, Tag = string.Empty, IsSelected = true });
            return;
        }

        bool hasEmptyOption = values.Any(string.IsNullOrEmpty);
        if (!hasEmptyOption)
        {
            comboBox.Items.Add(new ComboBoxItem { Content = emptyLabel, Tag = string.Empty });
        }

        foreach (string val in values)
        {
            string label = string.IsNullOrEmpty(val) ? emptyLabel : val;
            comboBox.Items.Add(new ComboBoxItem { Content = label, Tag = val });
        }

        string target = selectedValue?.Trim() ?? string.Empty;
        foreach (object item in comboBox.Items)
        {
            if (item is ComboBoxItem cbi &&
                string.Equals(cbi.Tag?.ToString(), target, StringComparison.OrdinalIgnoreCase))
            {
                comboBox.SelectedItem = cbi;
                return;
            }
        }

        if (comboBox.Items.Count > 0)
            comboBox.SelectedIndex = 0;
    }

    private void PresetManager_PresetsChanged(object? sender, EventArgs e)
    {
        Dispatcher.Invoke(() => RefreshPresetSelectors(_activePresetId));
    }

    private void RefreshPresetSelectors(string? selectId = null)
    {
        IReadOnlyList<EncodePreset> allPresets = _presetManager.GetAllPresets();
        string targetId = selectId ?? _activePresetId;
        EncodePreset? match = allPresets.FirstOrDefault(p => string.Equals(p.Id, targetId, StringComparison.OrdinalIgnoreCase))
                              ?? allPresets.FirstOrDefault(p => p.IsDefault)
                              ?? allPresets.FirstOrDefault();

        _isUpdatingConvertUi = true;
        QuickPresetComboBox.ItemsSource = allPresets;
        TopPresetComboBox.ItemsSource = allPresets;

        if (match is not null)
        {
            _activePresetId = match.Id;
            QuickPresetComboBox.SelectedItem = match;
            TopPresetComboBox.SelectedItem = match;
            ApplyPresetToControls(_currentPreset);
        }

        _isUpdatingConvertUi = false;
    }

    private void ApplySelectedPresetFromPicker(EncodePreset selected)
    {
        _isUpdatingConvertUi = true;
        _activePresetId = selected.Id;
        _currentPreset.CopySettingsFrom(selected);
        ApplyPresetToControls(_currentPreset);

        SyncComboPresetSelection(QuickPresetComboBox, selected.Id);
        SyncComboPresetSelection(TopPresetComboBox, selected.Id);
        _isUpdatingConvertUi = false;

        RefreshConvertPreviewUi();
        StatusDot.Fill = (Brush)FindResource("StudioGpuBrush");
        StatusBarText.Text = $"Ön ayar uygulandı • [{selected.Category}] {selected.Name}";
    }

    private static void SyncComboPresetSelection(ComboBox comboBox, string presetId)
    {
        if (comboBox.ItemsSource is IEnumerable<EncodePreset> list)
        {
            EncodePreset? match = list.FirstOrDefault(p => string.Equals(p.Id, presetId, StringComparison.OrdinalIgnoreCase));
            if (match is not null)
                comboBox.SelectedItem = match;
        }
    }

    private void TopPresetComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isUpdatingConvertUi || TopPresetComboBox.SelectedItem is not EncodePreset selected)
            return;

        ApplySelectedPresetFromPicker(selected);
    }

    private void OpenPresetManager_Click(object sender, RoutedEventArgs e)
    {
        ReadControlsIntoPreset();

        var dialog = new PresetManagerWindow(
            _presetManager,
            _currentPreset,
            _hardwareResult?.Recommended,
            _activePresetId)
        {
            Owner = this
        };

        if (dialog.ShowDialog() == true && dialog.AppliedPreset is EncodePreset applied)
        {
            RefreshPresetSelectors(applied.Id);
            ApplySelectedPresetFromPicker(applied);
        }
        else
        {
            RefreshPresetSelectors(_activePresetId);
        }
    }

    private void ApplyPresetToControls(EncodePreset preset)
    {
        SelectComboItemByTag(ContainerComboBox, preset.Container.ToString());
        SelectComboItemByTag(AudioModeComboBox, preset.AudioMode.ToString());
        PassthruMetadataCheckBox.IsChecked = preset.PassthruMetadata;

        // Dimensions controls
        ApplyResolutionToControls(preset.TargetWidth, preset.TargetHeight);
        OptimalSizeCheckBox.IsChecked = preset.OptimalSize;
        AllowUpscalingCheckBox.IsChecked = preset.AllowUpscaling;

        // Video encoder & options
        RefreshVideoEncoderList();

        string fpsTag = preset.TargetFps > 0.1
            ? preset.TargetFps.ToString("0.###", CultureInfo.InvariantCulture)
            : "0";
        SelectComboItemByTag(TargetFpsComboBox, fpsTag);
        SelectComboItemByTag(FpsModeComboBox, preset.FpsMode.ToString());
        SelectComboItemByTag(ColorRangeComboBox, preset.ColorRange.ToString());

        RateControlCqRadio.IsChecked = preset.RateControl == RateControlMode.ConstantQuality;
        RateControlAbrRadio.IsChecked = preset.RateControl == RateControlMode.AverageBitrate;
        RateControlSizeRadio.IsChecked = preset.RateControl == RateControlMode.TargetFileSize;

        QualitySlider.Value = Math.Clamp(preset.QualityValue, QualitySlider.Minimum, QualitySlider.Maximum);
        AverageBitrateTextBox.Text = preset.AverageBitrateKbps.ToString(CultureInfo.InvariantCulture);
        TargetSizeTextBox.Text = preset.TargetSizeMb.ToString("0.#", CultureInfo.InvariantCulture);
        MultiPassCheckBox.IsChecked = preset.MultiPass;
        TurboFirstPassCheckBox.IsChecked = preset.TurboFirstPass;
        AdvancedVideoArgsTextBox.Text = preset.AdvancedVideoArgs ?? string.Empty;

        // Audio rules & chapters
        ApplyAudioRulesToControls(preset.AudioRules ?? new AudioAutoSelectionRules());
        RefreshTrackCodecListForContainer(preset.Container);

        bool isMutePreset = preset.GetEffectiveAudioMode() == AudioEncodeMode.Mute;
        _audioOptions.RemoveAllAudio = isMutePreset;
        _isUpdatingAudioUi = true;
        ConvertMuteAllAudioCheckBox.IsChecked = isMutePreset;
        RemoveAllAudioCheckBox.IsChecked = isMutePreset;
        _isUpdatingAudioUi = false;

        _isUpdatingChaptersUi = true;
        IncludeChaptersCheckBox.IsChecked = preset.IncludeChapters;
        _chapterOptions.IncludeChapters = preset.IncludeChapters;
        _isUpdatingChaptersUi = false;

        if (_currentMediaInfo is { AudioStreams.Count: > 0 })
        {
            ApplyAudioRulesToCurrentMedia(showStatusFeedback: false);
        }
        else if (isMutePreset)
        {
            _convertAudioTracks.Clear();
            SyncConvertAudioTracksIntoOptions();
            RefreshConvertAudioTabUi();
        }
    }

    private void ApplyResolutionToControls(int width, int height)
    {
        if (width <= 0 && height <= 0)
        {
            SelectComboItemByTag(ResolutionComboBox, "0x0");
            CustomResolutionPanel.Visibility = Visibility.Collapsed;
            return;
        }

        string? matchedPresetTag = (width, height) switch
        {
            (0 or 3840, 2160) => "3840x2160",
            (0 or 2560, 1440) => "2560x1440",
            (0 or 1920, 1080) => "1920x1080",
            (0 or 1280, 720) => "1280x720",
            (0 or 1024, 576) => "1024x576",
            (0 or 854, 480) => "854x480",
            _ => null
        };

        if (matchedPresetTag is not null)
        {
            SelectComboItemByTag(ResolutionComboBox, matchedPresetTag);
            CustomResolutionPanel.Visibility = Visibility.Collapsed;
        }
        else
        {
            SelectComboItemByTag(ResolutionComboBox, "Custom");
            CustomResolutionPanel.Visibility = Visibility.Visible;
            TargetWidthTextBox.Text = width.ToString(CultureInfo.InvariantCulture);
            TargetHeightTextBox.Text = height.ToString(CultureInfo.InvariantCulture);
        }
    }

    private static void SelectComboItemByTag(ComboBox comboBox, string tagValue)
    {
        foreach (object item in comboBox.Items)
        {
            if (item is ComboBoxItem cbi &&
                string.Equals(cbi.Tag?.ToString(), tagValue, StringComparison.OrdinalIgnoreCase))
            {
                comboBox.SelectedItem = cbi;
                return;
            }
        }
    }

    private void ReadControlsIntoPreset()
    {
        ContainerFormat prevContainer = _currentPreset.Container;
        AudioEncodeMode prevAudioMode = _currentPreset.AudioMode;

        if ((ContainerComboBox.SelectedItem as ComboBoxItem)?.Tag is string containerTag &&
            Enum.TryParse(containerTag, out ContainerFormat container))
        {
            _currentPreset.Container = container;
        }

        if ((AudioModeComboBox.SelectedItem as ComboBoxItem)?.Tag is string audioTag &&
            Enum.TryParse(audioTag, out AudioEncodeMode audioMode))
        {
            _currentPreset.AudioMode = audioMode;
        }

        _currentPreset.PassthruMetadata = PassthruMetadataCheckBox.IsChecked == true;

        // Dimensions: resolution limit, Optimal Size, Allow Upscaling
        if ((ResolutionComboBox.SelectedItem as ComboBoxItem)?.Tag is string resTag)
        {
            if (resTag == "Custom")
            {
                int w = int.TryParse(TargetWidthTextBox.Text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsedW) ? Math.Clamp(parsedW, 0, 15360) : 0;
                int h = int.TryParse(TargetHeightTextBox.Text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsedH) ? Math.Clamp(parsedH, 0, 8640) : 0;
                _currentPreset.TargetWidth = w;
                _currentPreset.TargetHeight = h;
            }
            else
            {
                string[] parts = resTag.Split('x');
                if (parts.Length == 2 &&
                    int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out int w) &&
                    int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out int h))
                {
                    _currentPreset.TargetWidth = w;
                    _currentPreset.TargetHeight = h;
                }
            }
        }

        _currentPreset.OptimalSize = OptimalSizeCheckBox.IsChecked == true;
        _currentPreset.AllowUpscaling = AllowUpscalingCheckBox.IsChecked == true;

        // Video encoder
        if (VideoEncoderComboBox.SelectedItem is VideoEncoderDescriptor selectedEnc)
        {
            _currentPreset.VideoEncoder = selectedEnc.Id;
            _currentPreset.VideoCodec = VideoEncoderCatalog.MapEncoderToLegacyCodec(selectedEnc.Id);
            _currentPreset.PreferHardware = selectedEnc.IsHardware;
        }

        // Container changed: refresh compatible encoder list & audio mode
        if (prevContainer != _currentPreset.Container)
        {
            if (_currentPreset.VideoEncoder != VideoEncoderId.Auto &&
                !VideoEncoderCatalog.IsEncoderCompatibleWithContainer(_currentPreset.VideoEncoder, _currentPreset.Container))
            {
                _currentPreset.VideoEncoder = VideoEncoderId.Auto;
            }

            RefreshVideoEncoderList();
            if (VideoEncoderComboBox.SelectedItem is VideoEncoderDescriptor refreshedEnc)
            {
                _currentPreset.VideoEncoder = refreshedEnc.Id;
                _currentPreset.VideoCodec = VideoEncoderCatalog.MapEncoderToLegacyCodec(refreshedEnc.Id);
                _currentPreset.PreferHardware = refreshedEnc.IsHardware;
            }
        }

        // FPS & Color range
        if ((TargetFpsComboBox.SelectedItem as ComboBoxItem)?.Tag is string fpsTag &&
            double.TryParse(fpsTag, NumberStyles.Float, CultureInfo.InvariantCulture, out double fps))
        {
            _currentPreset.TargetFps = fps;
        }

        if ((FpsModeComboBox.SelectedItem as ComboBoxItem)?.Tag is string fpsModeTag &&
            Enum.TryParse(fpsModeTag, out FrameRateMode fpsMode))
        {
            _currentPreset.FpsMode = fpsMode;
        }

        if ((ColorRangeComboBox.SelectedItem as ComboBoxItem)?.Tag is string colorRangeTag &&
            Enum.TryParse(colorRangeTag, out ColorRangeMode colorRange))
        {
            _currentPreset.ColorRange = colorRange;
        }

        // Rate control
        if (RateControlAbrRadio.IsChecked == true)
            _currentPreset.RateControl = RateControlMode.AverageBitrate;
        else if (RateControlSizeRadio.IsChecked == true)
            _currentPreset.RateControl = RateControlMode.TargetFileSize;
        else
            _currentPreset.RateControl = RateControlMode.ConstantQuality;

        _currentPreset.QualityValue = (int)Math.Round(QualitySlider.Value);

        if (int.TryParse(AverageBitrateTextBox.Text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int abrKbps) &&
            abrKbps > 0)
        {
            _currentPreset.AverageBitrateKbps = Math.Clamp(abrKbps, 100, 250000);
        }

        if (double.TryParse(TargetSizeTextBox.Text.Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out double mb) &&
            mb > 0)
        {
            _currentPreset.TargetSizeMb = Math.Clamp(mb, 1, 100000);
        }

        _currentPreset.MultiPass = MultiPassCheckBox.IsChecked == true;
        _currentPreset.TurboFirstPass = TurboFirstPassCheckBox.IsChecked == true;

        // Encoder preset, tune, profile, level, fast decode, extra args
        if (EncoderPresetPanel.Visibility == Visibility.Visible)
        {
            _currentPreset.EncoderPresetIndex = (int)Math.Round(EncoderPresetSlider.Value);
        }

        _currentPreset.EncoderTune = (EncoderTuneComboBox.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? string.Empty;
        _currentPreset.EncoderProfile = (EncoderProfileComboBox.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? string.Empty;
        _currentPreset.EncoderLevel = (EncoderLevelComboBox.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? string.Empty;
        _currentPreset.FastDecode = FastDecodeCheckBox.IsEnabled && FastDecodeCheckBox.IsChecked == true;
        _currentPreset.AdvancedVideoArgs = AdvancedVideoArgsTextBox.Text?.Trim() ?? string.Empty;

        // Keep container + audio valid automatically (e.g. WebM requires Opus)
        AudioEncodeMode effectiveAudio = _currentPreset.GetEffectiveAudioMode();
        if (effectiveAudio != _currentPreset.AudioMode)
        {
            _currentPreset.AudioMode = effectiveAudio;
            _isUpdatingConvertUi = true;
            SelectComboItemByTag(AudioModeComboBox, effectiveAudio.ToString());
            _isUpdatingConvertUi = false;
        }

        if (prevContainer != _currentPreset.Container)
        {
            RefreshTrackCodecListForContainer(_currentPreset.Container);
            EnsureConvertAudioTracksCompatibleWithContainer(_currentPreset.Container);
        }

        if (prevAudioMode != _currentPreset.AudioMode)
        {
            SyncQuickAudioModeChangeToConvertTracks(_currentPreset.AudioMode);
        }

        ReadAudioRulesFromControls();
        _currentPreset.IncludeChapters = IncludeChaptersCheckBox.IsChecked == true;
        _chapterOptions.IncludeChapters = _currentPreset.IncludeChapters;
    }

    private void RefreshConvertPreviewUi()
    {
        if (!IsLoaded) return;

        HardwareAcceleratorInfo? hw = _hardwareResult?.Recommended;
        ResolvedEncoderInfo resolved = _currentPreset.ResolveEncoder(hw);
        VideoEncoderDescriptor desc = VideoEncoderCatalog.GetDescriptor(resolved.EncoderId);

        // Custom resolution panel visibility
        bool isCustomRes = string.Equals((ResolutionComboBox.SelectedItem as ComboBoxItem)?.Tag?.ToString(), "Custom", StringComparison.OrdinalIgnoreCase);
        CustomResolutionPanel.Visibility = isCustomRes ? Visibility.Visible : Visibility.Collapsed;

        // Rate control panels
        bool isCq = _currentPreset.RateControl == RateControlMode.ConstantQuality;
        bool isAbr = _currentPreset.RateControl == RateControlMode.AverageBitrate;
        bool isTargetSize = _currentPreset.RateControl == RateControlMode.TargetFileSize;

        CqModePanel.Visibility = isCq ? Visibility.Visible : Visibility.Collapsed;
        AverageBitratePanel.Visibility = isAbr ? Visibility.Visible : Visibility.Collapsed;
        TargetSizePanel.Visibility = isTargetSize ? Visibility.Visible : Visibility.Collapsed;

        bool showMultiPass = desc.SupportsRateControl && desc.SupportsMultiPass && (isAbr || isTargetSize);
        MultiPassPanel.Visibility = showMultiPass ? Visibility.Visible : Visibility.Collapsed;
        TurboFirstPassCheckBox.IsEnabled = showMultiPass && MultiPassCheckBox.IsChecked == true && desc.SupportsTurboFirstPass;

        int q = Math.Clamp(_currentPreset.QualityValue, desc.QualityMin, desc.QualityMax);
        QualityValueText.Text = $"{desc.QualityLabel} {q}";
        QualityHintText.Text = q switch
        {
            <= 18 => "Çok yüksek kalite (büyük dosya)",
            <= 24 => "Dengeli kalite / boyut",
            <= 30 => "Yüksek sıkıştırma (web / paylaşım)",
            _ => "Maksimum sıkıştırma (küçük boyut)"
        };

        if (desc.SupportsPresets)
        {
            int idx = _currentPreset.ResolvePresetIndex(desc);
            EncoderPresetValueText.Text = desc.Presets[idx];
        }

        double duration = GetActiveConvertDurationSeconds();
        if (duration > 0.1)
        {
            int kbps = _currentPreset.ComputeTargetVideoBitrateKbps(duration, _audioOptions);
            EstimatedBitrateText.Text = $"Tahmini video bitrate: {kbps} kbps";
        }
        else
        {
            EstimatedBitrateText.Text = "Tahmini video bitrate: Video yüklendiğinde hesaplanır";
        }

        ResolvedEncoderText.Text = resolved.VideoEncoder;
        if (resolved.IsHardwareAccelerated)
        {
            ResolvedEncoderPill.Background = (Brush)FindResource("StudioGpuBgBrush");
            ResolvedEncoderPill.BorderBrush = (Brush)FindResource("StudioGpuBrush");
            ResolvedEncoderText.Foreground = (Brush)FindResource("StudioGpuBrush");
        }
        else
        {
            ResolvedEncoderPill.Background = (Brush)FindResource("StudioAccentBgBrush");
            ResolvedEncoderPill.BorderBrush = (Brush)FindResource("StudioAccentBrush");
            ResolvedEncoderText.Foreground = (Brush)FindResource("StudioAccentBrush");
        }

        UpdateSummaryAndDimensionsReadouts(resolved, desc);

        if (_activeModule == "Convert")
            UpdateSmartModeBadge();
    }

    private void UpdateSummaryAndDimensionsReadouts(ResolvedEncoderInfo resolved, VideoEncoderDescriptor desc)
    {
        // 1. Summary Container & Metadata
        string metaText = _currentPreset.PassthruMetadata ? "Metaveri Koru" : "Metaveri Temizle";
        SummaryContainerText.Text = $"{_currentPreset.ContainerDisplayName} ({_currentPreset.FileExtension}) • {metaText}";

        // 2. Summary Video
        string presetLabel = desc.SupportsPresets ? desc.Presets[_currentPreset.ResolvePresetIndex(desc)] : string.Empty;
        string rateDesc;
        if (!desc.SupportsRateControl)
        {
            rateDesc = string.IsNullOrEmpty(presetLabel) ? "Sabit Profil" : presetLabel;
        }
        else
        {
            rateDesc = _currentPreset.RateControl switch
            {
                RateControlMode.ConstantQuality => $"{desc.QualityLabel} {_currentPreset.QualityValue}",
                RateControlMode.AverageBitrate => $"{_currentPreset.AverageBitrateKbps} kbps",
                RateControlMode.TargetFileSize => $"{_currentPreset.TargetSizeMb:0.#} MB",
                _ => $"{desc.QualityLabel} {_currentPreset.QualityValue}"
            };
            if (_currentPreset.ShouldUseTwoPass(_hardwareResult?.Recommended))
                rateDesc += _currentPreset.TurboFirstPass ? " • 2-Pass Turbo" : " • 2-Pass";
            if (!string.IsNullOrEmpty(presetLabel))
                rateDesc += $" • {presetLabel}";
        }

        SummaryVideoText.Text = $"{desc.DisplayName} • {rateDesc}";

        // 3. Summary Dimensions + Live Dimensions Tab Readout
        int srcW = _currentMediaInfo?.Width ?? 0;
        int srcH = _currentMediaInfo?.Height ?? 0;
        if (srcW > 0 && srcH > 0)
        {
            ComputedDimensions dims = _videoTransform.ComputeDimensions(
                srcW,
                srcH,
                _currentPreset.TargetWidth,
                _currentPreset.TargetHeight,
                _currentPreset.OptimalSize,
                _currentPreset.AllowUpscaling);

            var dimNotes = new List<string>();
            if (_videoTransform.HasCrop) dimNotes.Add($"Kırp {dims.CroppedWidth}×{dims.CroppedHeight}");
            if (_videoTransform.HasBorders) dimNotes.Add($"Dolgu {_videoTransform.BorderColorHex}");
            if (VideoTransformOptions.NormalizeRotation(_videoTransform.RotationDegrees) != 0)
                dimNotes.Add($"{VideoTransformOptions.NormalizeRotation(_videoTransform.RotationDegrees)}°");
            if (_videoTransform.FlipHorizontal) dimNotes.Add("Yatay");
            if (_videoTransform.FlipVertical) dimNotes.Add("Dikey");

            string notesSuffix = dimNotes.Count > 0 ? $" ({string.Join(", ", dimNotes)})" : string.Empty;
            SummaryDimensionsText.Text = $"{srcW}×{srcH} → {dims.FinalWidth}×{dims.FinalHeight}{notesSuffix}";
            DimensionsOutputSummaryText.Text = $"Kaynak {srcW}×{srcH}  →  Çıktı {dims.FinalWidth}×{dims.FinalHeight}{notesSuffix}";
        }
        else
        {
            string limitDesc = _currentPreset.TargetWidth > 0 && _currentPreset.TargetHeight > 0
                ? $"Limit {_currentPreset.TargetWidth}×{_currentPreset.TargetHeight}"
                : _currentPreset.TargetHeight > 0
                    ? $"Limit {_currentPreset.TargetHeight}p"
                    : "Kaynak boyut";
            if (!_currentPreset.AllowUpscaling && (_currentPreset.TargetWidth > 0 || _currentPreset.TargetHeight > 0))
                limitDesc += " (Büyütme Yok)";

            SummaryDimensionsText.Text = _videoTransform.HasAnyTransform
                ? $"{limitDesc} • {_videoTransform.BuildSummaryText()}"
                : limitDesc;
            DimensionsOutputSummaryText.Text = $"Son Çıktı: {SummaryDimensionsText.Text}";
        }

        // 4. Summary FPS & Color Range
        string fpsStr = _currentPreset.TargetFps > 0.1
            ? $"{_currentPreset.TargetFps:0.###} fps"
            : "Kaynak FPS";
        string fpsModeStr = _currentPreset.FpsMode switch
        {
            FrameRateMode.Cfr => "CFR",
            FrameRateMode.Vfr => "VFR",
            _ => "Oto"
        };
        string colorStr = _currentPreset.ColorRange switch
        {
            ColorRangeMode.Limited => "Sınırlı (TV)",
            ColorRangeMode.Full => "Tam (PC)",
            _ => "Oto Renk"
        };
        SummaryFpsColorText.Text = $"{fpsStr} ({fpsModeStr}) • {colorStr}";

        // 5. Summary Audio
        if (_audioOptions.RemoveAllAudio)
        {
            SummaryAudioText.Text = "Sessiz (Tüm ses kaldırılır)";
        }
        else if (_audioOptions.HasMultiTrackConfigs)
        {
            SummaryAudioText.Text = _audioOptions.TrackConfigs.Count == 1
                ? _audioOptions.TrackConfigs[0].SummaryDisplay
                : $"{_audioOptions.TrackConfigs.Count} parça • {_audioOptions.TrackConfigs[0].SummaryDisplay}";
        }
        else
        {
            string audioBase = _currentPreset.GetEffectiveAudioMode() switch
            {
                AudioEncodeMode.Copy => "Kayıpsız Kopya",
                AudioEncodeMode.Aac192 => "AAC 192k",
                AudioEncodeMode.Aac128 => "AAC 128k",
                AudioEncodeMode.Opus128 => "Opus 128k",
                AudioEncodeMode.Mute => "Sessiz",
                _ => "AAC 192k"
            };
            string audioExtra = _audioOptions.HasCustomizations ? $" • {_audioOptions.BuildSummaryTag()}" : string.Empty;
            SummaryAudioText.Text = audioBase + audioExtra;
        }

        // 6. Summary Chapters
        SummaryChaptersText.Text = _chapterOptions.BuildSummaryText();
    }

    private double GetActiveConvertDurationSeconds()
    {
        if (ConvertSelectedSegmentCheckBox.IsChecked == true && Timeline.SelectedSegment is not null)
            return Timeline.SelectedSegment.DurationSeconds;

        if (_currentMediaInfo is not null && _currentMediaInfo.DurationSeconds > 0)
            return _currentMediaInfo.DurationSeconds;

        return _mpvHost.Duration;
    }

    private CutSegment? GetActiveConvertTrimSegment()
    {
        if (ConvertSelectedSegmentCheckBox.IsChecked == true &&
            Timeline.SelectedSegment is TimelineSegment seg &&
            seg.DurationSeconds > 0.05)
        {
            return new CutSegment(seg.StartSeconds, seg.EndSeconds);
        }

        return null;
    }

    private void QuickPresetComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isUpdatingConvertUi || QuickPresetComboBox.SelectedItem is not EncodePreset selected)
            return;

        ApplySelectedPresetFromPicker(selected);
    }

    private void VideoEncoderComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isUpdatingConvertUi || !IsLoaded)
            return;

        if (VideoEncoderComboBox.SelectedItem is VideoEncoderDescriptor desc)
        {
            _isUpdatingConvertUi = true;
            _currentPreset.VideoEncoder = desc.Id;
            _currentPreset.VideoCodec = VideoEncoderCatalog.MapEncoderToLegacyCodec(desc.Id);
            _currentPreset.PreferHardware = desc.IsHardware;
            _currentPreset.EncoderPresetIndex = desc.DefaultPresetIndex;
            _currentPreset.QualityValue = desc.QualityDefault;
            _currentPreset.EncoderTune = string.Empty;
            _currentPreset.EncoderProfile = string.Empty;
            _currentPreset.EncoderLevel = string.Empty;
            PopulateEncoderSpecificControls(desc);
            _isUpdatingConvertUi = false;

            ReadControlsIntoPreset();
            RefreshConvertPreviewUi();
        }
    }

    private void ConvertOption_Changed(object sender, RoutedEventArgs e)
    {
        if (_isUpdatingConvertUi || !IsLoaded)
            return;

        ReadControlsIntoPreset();
        RefreshConvertPreviewUi();
    }

    private void QualitySlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_isUpdatingConvertUi || !IsLoaded)
            return;

        ReadControlsIntoPreset();
        RefreshConvertPreviewUi();
    }

    private void EncoderPresetSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_isUpdatingConvertUi || !IsLoaded)
            return;

        ReadControlsIntoPreset();
        RefreshConvertPreviewUi();
    }

    private void AverageBitrateTextBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_isUpdatingConvertUi || !IsLoaded)
            return;

        ReadControlsIntoPreset();
        RefreshConvertPreviewUi();
    }

    private void AverageBitrateChip_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: string kbpsStr })
            AverageBitrateTextBox.Text = kbpsStr;
    }

    private void TargetSizeTextBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_isUpdatingConvertUi || !IsLoaded)
            return;

        ReadControlsIntoPreset();
        RefreshConvertPreviewUi();
    }

    private void TargetSizeChip_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: string sizeStr })
        {
            TargetSizeTextBox.Text = sizeStr;
        }
    }

    private void CustomResolutionTextBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_isUpdatingConvertUi || !IsLoaded)
            return;

        ReadControlsIntoPreset();
        RefreshConvertPreviewUi();
    }

    private void AdvancedVideoArgsTextBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_isUpdatingConvertUi || !IsLoaded)
            return;

        ReadControlsIntoPreset();
    }

    private void QueueViewModel_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        Dispatcher.Invoke(() =>
        {
            QueueRailBadge.Visibility = _queueViewModel.ShowRailBadge ? Visibility.Visible : Visibility.Collapsed;
            QueueRailBadgeText.Text = _queueViewModel.RailBadgeText;

            if (e.PropertyName == nameof(QueueViewModel.IsRunning))
            {
                if (_queueViewModel.IsRunning)
                    _queueStatsTimer.Start();
                else
                    _queueStatsTimer.Stop();
            }

            if (e.PropertyName is nameof(QueueViewModel.SelectedItem) or nameof(QueueViewModel.GlobalLogText))
                RefreshQueueLogTextBox(scrollToEnd: true);

            RefreshActionBarButtons();
        });
    }

    private void QueueViewModel_LogUpdated(object? sender, EventArgs e)
    {
        Dispatcher.BeginInvoke(() => RefreshQueueLogTextBox(scrollToEnd: true));
    }

    private void QueueViewModel_TelemetryUpdated(object? sender, QueueTelemetryUpdate update)
    {
        Dispatcher.Invoke(() =>
        {
            if (_isExporting)
                return;

            StatusBarText.Text = update.StatusText;
            TelemetryText.Text = update.TelemetryText;
            StatusProgressBar.Visibility = update.IsRunning ? Visibility.Visible : Visibility.Collapsed;
            StatusProgressBar.Value = update.ProgressPercent;

            if (update.IsRunning)
                StatusDot.Fill = (Brush)FindResource("StudioAccentBrush");
            else if (update.HasWarning)
                StatusDot.Fill = (Brush)FindResource("StudioWarningBrush");
            else
                StatusDot.Fill = (Brush)FindResource("StudioLosslessBrush");
        });
    }

    private void RefreshActionBarButtons()
    {
        if (!IsLoaded) return;

        RefreshTitleSelectorUi();

        if (_activeModule == "Queue")
        {
            AddToQueueButtonText.Text = "Dosya Ekle";
            AddToQueueButton.IsEnabled = true;

            ExportButtonText.Text = _queueViewModel.IsRunning ? "Kuyruğu Durdur" : "Kuyruğu Başlat";
            ExportButton.IsEnabled = _queueViewModel.IsRunning || _queueViewModel.CanStartQueue;
            return;
        }

        if (_activeModule == "Merge")
        {
            AddToQueueButtonText.Text = "Kuyruğa Ekle";
            AddToQueueButton.IsEnabled = _mergeViewModel.CanMerge && !_isExporting;

            ExportButtonText.Text = _isExporting ? "İptal Et" : "Dışa Aktar";
            ExportButton.IsEnabled = _isExporting || (_mergeViewModel.CanMerge && !_queueViewModel.IsRunning);
            return;
        }

        AddToQueueButtonText.Text = "Kuyruğa Ekle";
        AddToQueueButton.IsEnabled = _mpvHost.IsMediaLoaded && !_isExporting && _activeModule is "CutSplit" or "Convert";

        ExportButtonText.Text = _isExporting ? "İptal Et" : "Dışa Aktar";
        ExportButton.IsEnabled = _isExporting || (_mpvHost.IsMediaLoaded && !_queueViewModel.IsRunning && _activeModule is "CutSplit" or "Convert");
    }

    private void TopAddQueueMenuButton_Click(object sender, RoutedEventArgs e)
    {
        RefreshTitleSelectorUi();
        if (AddToQueueContextMenu is not null)
        {
            AddToQueueContextMenu.PlacementTarget = TopAddQueueMenuButton;
            AddToQueueContextMenu.IsOpen = true;
        }
    }

    private void TopQueueAddCurrent_Click(object sender, RoutedEventArgs e)
    {
        EnqueueCurrentSourceFromTopBar();
    }

    private void TopQueueAddAll_Click(object sender, RoutedEventArgs e)
    {
        EnqueueAllSourcesFromTopBar();
    }

    private void TopQueueAddSelected_Click(object sender, RoutedEventArgs e)
    {
        EnqueueSelectedSourcesFromTopBar();
    }

    private void EnqueueCurrentSourceFromTopBar()
    {
        if (_isExporting) return;

        if (!_mpvHost.IsMediaLoaded || string.IsNullOrEmpty(_mpvHost.CurrentFilePath))
        {
            StatusDot.Fill = (Brush)FindResource("StudioWarningBrush");
            StatusBarText.Text = "Uyarı • Sıraya eklemek için önce bir video kaynağı açın.";
            return;
        }

        if (_activeModule == "CutSplit")
        {
            AddToQueue_Click(this, new RoutedEventArgs());
            return;
        }

        ReadControlsIntoPreset();
        string inputFile = _mpvHost.CurrentFilePath;
        CutSegment? trim = GetActiveConvertTrimSegment();
        double duration = GetActiveConvertDurationSeconds();
        string outputPath = QueueViewModel.GenerateUniqueOutputPath(inputFile, "_converted", _currentPreset.FileExtension);

        _queueViewModel.EnqueueConvert(
            inputFile,
            outputPath,
            _currentPreset,
            _hardwareResult?.Recommended,
            duration,
            trim,
            _videoTransform,
            _audioOptions,
            _currentMediaInfo?.Width ?? 0,
            _currentMediaInfo?.Height ?? 0,
            _chapterOptions);

        StatusDot.Fill = (Brush)FindResource("StudioGpuBrush");
        StatusBarText.Text = $"Sıraya eklendi ({_currentPreset.Name}) • {Path.GetFileName(inputFile)} ({_queueViewModel.PendingCount} iş bekliyor)";
    }

    private void EnqueueAllSourcesFromTopBar()
    {
        if (_isExporting) return;

        List<SourceTitleItem> targets = GetBatchCandidateTitles();
        if (targets.Count == 0)
        {
            StatusDot.Fill = (Brush)FindResource("StudioWarningBrush");
            StatusBarText.Text = "Uyarı • Sıraya eklenecek kaynak başlık bulunamadı.";
            return;
        }

        EnqueueSourceTitleItems(targets);
    }

    private void EnqueueSelectedSourcesFromTopBar()
    {
        if (_isExporting) return;

        List<SourceTitleItem> candidates = GetBatchCandidateTitles();
        if (candidates.Count == 0)
        {
            StatusDot.Fill = (Brush)FindResource("StudioWarningBrush");
            StatusBarText.Text = "Uyarı • Seçilecek kaynak başlık bulunamadı.";
            return;
        }

        ReadControlsIntoPreset();
        string presetSummary = $"{_currentPreset.Name} ({_currentPreset.QuickSpecsLine})";

        var dialog = new BatchSelectTitlesWindow(candidates, presetSummary)
        {
            Owner = this
        };

        if (dialog.ShowDialog() == true && dialog.SelectedTitles.Count > 0)
        {
            EnqueueSourceTitleItems(dialog.SelectedTitles);
        }
    }

    private List<SourceTitleItem> GetBatchCandidateTitles()
    {
        if (_sourceTitles.Count > 0)
            return _sourceTitles.ToList();

        if (_mpvHost.IsMediaLoaded && !string.IsNullOrEmpty(_mpvHost.CurrentFilePath))
        {
            var single = SourceTitleItem.FromPath(_mpvHost.CurrentFilePath, 1);
            single.CachedMediaInfo = _currentMediaInfo;
            return [single];
        }

        return [];
    }

    private void EnqueueSourceTitleItems(IReadOnlyList<SourceTitleItem> items)
    {
        ReadControlsIntoPreset();
        int added = 0;

        foreach (SourceTitleItem item in items)
        {
            if (!File.Exists(item.FilePath))
                continue;

            bool isActiveFile = string.Equals(item.FilePath, _mpvHost.CurrentFilePath, StringComparison.OrdinalIgnoreCase);
            MediaInfo? info = item.CachedMediaInfo ?? (isActiveFile ? _currentMediaInfo : null);
            double duration = info?.DurationSeconds ?? 0;
            string outputPath = QueueViewModel.GenerateUniqueOutputPath(item.FilePath, "_converted", _currentPreset.FileExtension);

            _queueViewModel.EnqueueConvert(
                item.FilePath,
                outputPath,
                _currentPreset,
                _hardwareResult?.Recommended,
                duration,
                trimSegment: null,
                videoTransform: isActiveFile ? _videoTransform : null,
                audioOptions: isActiveFile ? _audioOptions : null,
                sourceWidth: info?.Width ?? 0,
                sourceHeight: info?.Height ?? 0,
                chapterOptions: isActiveFile ? _chapterOptions : new ChapterOptions { IncludeChapters = _currentPreset.IncludeChapters });
            added++;
        }

        if (added > 0)
        {
            StatusDot.Fill = (Brush)FindResource("StudioGpuBrush");
            StatusBarText.Text = $"{added} başlık '{_currentPreset.Name}' profiliyle sıraya eklendi ({_queueViewModel.PendingCount} iş bekliyor).";
        }
    }

    private void AddToQueue_Click(object sender, RoutedEventArgs e)
    {
        if (_activeModule == "Queue")
        {
            OpenBatchQueueFileDialog();
            return;
        }

        if (_activeModule == "Merge")
        {
            EnqueueMergeJob();
            return;
        }

        if (!_mpvHost.IsMediaLoaded || string.IsNullOrEmpty(_mpvHost.CurrentFilePath))
            return;

        string inputFile = _mpvHost.CurrentFilePath;

        if (_activeModule == "CutSplit")
        {
            if (_isAutoSplitSubMode)
            {
                EnqueueAutoSplitJob(inputFile);
                return;
            }

            List<CutSegment> rawSegments = Timeline.Segments
                .Where(s => s.DurationSeconds > 0.05)
                .Select(s => new CutSegment(s.StartSeconds, s.EndSeconds))
                .ToList();

            double sourceDuration = Timeline.Duration > 0 ? Timeline.Duration : (_currentMediaInfo?.DurationSeconds ?? 0);
            List<CutSegment> segments = LosslessCutService.ResolveEffectiveSegments(rawSegments, sourceDuration, _isRemoveSegmentMode);

            if (segments.Count == 0)
            {
                StatusBarText.Text = _isRemoveSegmentMode
                    ? "Uyarı • Seçili çıkarma alanları tüm videoyu kapsıyor; geriye çıktı kalmıyor."
                    : "Uyarı • Kuyruğa eklemek için en az bir segment (S / E veya + Segment) seçin.";
                StatusDot.Fill = (Brush)FindResource("StudioWarningBrush");
                return;
            }

            bool mergeIntoOne = segments.Count == 1 || MergeSegmentsRadio.IsChecked == true;
            string ext = Path.GetExtension(inputFile);
            if (string.IsNullOrWhiteSpace(ext)) ext = ".mp4";

            string outputTarget = mergeIntoOne
                ? QueueViewModel.GenerateUniqueOutputPath(inputFile, "_cut", ext)
                : Path.Combine(
                    Path.GetDirectoryName(inputFile) ?? Environment.GetFolderPath(Environment.SpecialFolder.MyVideos),
                    $"{Path.GetFileNameWithoutExtension(inputFile)}_parts");

            VideoCutOptions cutOptions = BuildCurrentCutOptions();
            double totalDur = segments.Sum(s => s.DurationSeconds);
            _queueViewModel.EnqueueLosslessCut(inputFile, outputTarget, segments, mergeIntoOne, totalDur, _audioOptions, cutOptions);

            StatusDot.Fill = (Brush)FindResource(_cutAccuracyMode == CutAccuracyMode.FrameAccurate ? "StudioGpuBrush" : "StudioLosslessBrush");
            string modeLabel = _cutAccuracyMode switch
            {
                CutAccuracyMode.SmartCut => "Akıllı Hızlı Kesim",
                CutAccuracyMode.KeyframeCopy => "Kayıpsız Kesim",
                _ => "Tam Kare Kesim"
            };
            StatusBarText.Text = $"Kuyruğa eklendi ({modeLabel}) • {Path.GetFileName(inputFile)} ({_queueViewModel.PendingCount} iş bekliyor)";
            return;
        }

        if (_activeModule == "Convert")
        {
            ReadControlsIntoPreset();
            CutSegment? trim = GetActiveConvertTrimSegment();
            double duration = GetActiveConvertDurationSeconds();
            string outputPath = QueueViewModel.GenerateUniqueOutputPath(inputFile, "_converted", _currentPreset.FileExtension);

            _queueViewModel.EnqueueConvert(
                inputFile,
                outputPath,
                _currentPreset,
                _hardwareResult?.Recommended,
                duration,
                trim,
                _videoTransform,
                _audioOptions,
                _currentMediaInfo?.Width ?? 0,
                _currentMediaInfo?.Height ?? 0,
                _chapterOptions);

            StatusDot.Fill = (Brush)FindResource("StudioGpuBrush");
            StatusBarText.Text = $"Kuyruğa eklendi ({_currentPreset.ContainerDisplayName}) • {Path.GetFileName(outputPath)} ({_queueViewModel.PendingCount} iş bekliyor)";
        }
    }

    private void OpenBatchQueueFileDialog()
    {
        var dialog = new OpenFileDialog
        {
            Title = "Kuyruğa Eklenecek Video Dosyalarını Seç",
            Multiselect = true,
            Filter = "Video Dosyaları|*.mp4;*.mkv;*.mov;*.webm;*.avi;*.m4v;*.ts;*.m2ts;*.flv;*.wmv;*.mpg;*.mpeg|Tüm Dosyalar|*.*"
        };

        if (dialog.ShowDialog(this) != true || dialog.FileNames.Length == 0)
            return;

        EnqueueBatchFiles(dialog.FileNames);
    }

    private void EnqueueBatchFiles(IEnumerable<string> filePaths)
    {
        ReadControlsIntoPreset();
        int added = 0;

        foreach (string file in filePaths)
        {
            if (!File.Exists(file))
                continue;

            string outputPath = QueueViewModel.GenerateUniqueOutputPath(file, "_converted", _currentPreset.FileExtension);
            double knownDuration = string.Equals(file, _currentMediaInfo?.FilePath, StringComparison.OrdinalIgnoreCase)
                ? _currentMediaInfo!.DurationSeconds
                : 0;

            _queueViewModel.EnqueueConvert(
                file,
                outputPath,
                _currentPreset,
                _hardwareResult?.Recommended,
                knownDuration);
            added++;
        }

        if (added > 0)
        {
            StatusDot.Fill = (Brush)FindResource("StudioGpuBrush");
            StatusBarText.Text = $"{added} dosya aktif dönüştürme profiliyle kuyruğa eklendi.";
        }
    }

    private void QueueAddFiles_Click(object sender, RoutedEventArgs e) => OpenBatchQueueFileDialog();

    private async void QueueStartStop_Click(object sender, RoutedEventArgs e)
    {
        if (_queueViewModel.IsRunning)
        {
            _queueViewModel.Stop();
            return;
        }

        if (_isExporting)
        {
            StatusBarText.Text = "Uyarı • Önce aktif tekil dışa aktarmanın bitmesini bekleyin.";
            StatusDot.Fill = (Brush)FindResource("StudioWarningBrush");
            return;
        }

        await _queueViewModel.StartAsync();
    }

    private void QueueItemRetry_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: QueueItem item })
            _queueViewModel.RetryItem(item);
    }

    private void QueueItemMoveUp_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: QueueItem item })
            _queueViewModel.MoveItemUp(item);
    }

    private void QueueItemMoveDown_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: QueueItem item })
            _queueViewModel.MoveItemDown(item);
    }

    private void QueueItemRemove_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: QueueItem item })
            _queueViewModel.RemoveItem(item);
    }

    private void QueueClearCompleted_Click(object sender, RoutedEventArgs e) => _queueViewModel.ClearCompleted();

    private void QueueClearAll_Click(object sender, RoutedEventArgs e) => _queueViewModel.ClearAll();

    private void CancelWhenDone_Click(object sender, RoutedEventArgs e) => _queueViewModel.CancelPendingWhenDone();

    private void QueuePauseResume_Click(object sender, RoutedEventArgs e) => _queueViewModel.TogglePause();

    private void QueueItemCard_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (sender is FrameworkElement { Tag: QueueItem item })
        {
            _queueViewModel.SelectedItem = item;
            RefreshQueueLogTextBox(scrollToEnd: true);
        }
    }

    private void QueueInspectorTab_Checked(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded || sender is not RadioButton rb || rb.Tag is not string tab)
            return;

        QueueSummaryTabPanel.Visibility = tab == "Summary" ? Visibility.Visible : Visibility.Collapsed;
        QueueStatsTabPanel.Visibility = tab == "Stats" ? Visibility.Visible : Visibility.Collapsed;
        QueueLogTabPanel.Visibility = tab == "Log" ? Visibility.Visible : Visibility.Collapsed;

        if (tab == "Log")
            RefreshQueueLogTextBox(scrollToEnd: true);
    }

    private void QueueSelectedOpenFolder_Click(object sender, RoutedEventArgs e)
    {
        QueueItem? item = _queueViewModel.SelectedItem;
        if (item is null)
            return;

        string target = item.OpenOutputTargetPath;
        try
        {
            if (File.Exists(target))
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = "explorer.exe",
                    Arguments = $"/select,\"{target}\"",
                    UseShellExecute = true
                });
            }
            else if (Directory.Exists(target))
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = "explorer.exe",
                    Arguments = $"\"{target}\"",
                    UseShellExecute = true
                });
            }
        }
        catch (Exception ex)
        {
            StatusBarText.Text = $"Uyarı • Klasör açılamadı: {ex.Message}";
            StatusDot.Fill = (Brush)FindResource("StudioWarningBrush");
        }
    }

    private void QueueSelectedRetry_Click(object sender, RoutedEventArgs e)
    {
        if (_queueViewModel.SelectedItem is { CanRetry: true } item)
            _queueViewModel.RetryItem(item);
    }

    private void QueueLogScope_Checked(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded)
            return;

        RefreshQueueLogTextBox(scrollToEnd: true);
    }

    private string GetActiveQueueLogText()
    {
        bool jobScope = QueueLogScopeJobRadio.IsChecked == true;
        if (jobScope)
        {
            if (_queueViewModel.SelectedItem is null)
                return "Seçili iş yok. Bir iş seçin veya 'Tüm Kuyruk' görünümüne geçin.";

            string jobLog = _queueViewModel.SelectedItem.ActivityLogText;
            return string.IsNullOrWhiteSpace(jobLog)
                ? "Bu iş için henüz günlük kaydı oluşmadı."
                : jobLog;
        }

        string globalLog = _queueViewModel.GlobalLogText;
        return string.IsNullOrWhiteSpace(globalLog)
            ? "Kuyruk günlüğü boş."
            : globalLog;
    }

    private void RefreshQueueLogTextBox(bool scrollToEnd)
    {
        if (!IsLoaded || QueueLogTextBox is null)
            return;

        string text = GetActiveQueueLogText();
        if (QueueLogTextBox.Text == text)
            return;

        QueueLogTextBox.Text = text;
        if (scrollToEnd)
        {
            QueueLogTextBox.CaretIndex = text.Length;
            QueueLogTextBox.ScrollToEnd();
        }
    }

    private void QueueLogCopy_Click(object sender, RoutedEventArgs e)
    {
        string text = GetActiveQueueLogText();
        try
        {
            Clipboard.SetText(text);
            StatusDot.Fill = (Brush)FindResource("StudioLosslessBrush");
            StatusBarText.Text = "Etkinlik günlüğü panoya kopyalandı.";
        }
        catch (Exception ex)
        {
            StatusDot.Fill = (Brush)FindResource("StudioWarningBrush");
            StatusBarText.Text = $"Uyarı • Panoya kopyalanamadı: {ex.Message}";
        }
    }

    private void QueueLogSave_Click(object sender, RoutedEventArgs e)
    {
        bool jobScope = QueueLogScopeJobRadio.IsChecked == true;
        string defaultName = jobScope && _queueViewModel.SelectedItem is not null
            ? $"{Path.GetFileNameWithoutExtension(_queueViewModel.SelectedItem.Title)}_log.txt"
            : $"VideoTools_Queue_{DateTime.Now:yyyyMMdd_HHmmss}.log";

        var dialog = new SaveFileDialog
        {
            Title = "Etkinlik Günlüğünü Kaydet",
            FileName = defaultName,
            Filter = "Günlük Dosyası (*.log)|*.log|Metin Dosyası (*.txt)|*.txt|Tüm Dosyalar|*.*"
        };

        if (dialog.ShowDialog(this) != true)
            return;

        try
        {
            File.WriteAllText(dialog.FileName, GetActiveQueueLogText(), Encoding.UTF8);
            StatusDot.Fill = (Brush)FindResource("StudioLosslessBrush");
            StatusBarText.Text = $"Etkinlik günlüğü kaydedildi • {Path.GetFileName(dialog.FileName)}";
        }
        catch (Exception ex)
        {
            StatusDot.Fill = (Brush)FindResource("StudioWarningBrush");
            StatusBarText.Text = $"Uyarı • Günlük kaydedilemedi: {ex.Message}";
        }
    }

    private void QueueLogClear_Click(object sender, RoutedEventArgs e)
    {
        if (QueueLogScopeJobRadio.IsChecked == true)
            _queueViewModel.ClearSelectedJobLog();
        else
            _queueViewModel.ClearGlobalLog();

        RefreshQueueLogTextBox(scrollToEnd: false);
    }

    private void MergeViewModel_StateChanged(object? sender, EventArgs e)
    {
        Dispatcher.Invoke(() =>
        {
            RefreshMergeUi();
            RefreshActionBarButtons();
        });
    }

    private async void MergeAddFiles_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = "Birleştirilecek Video Kliplerini Seç",
            Multiselect = true,
            Filter = "Video Dosyaları|*.mp4;*.mkv;*.mov;*.webm;*.avi;*.m4v;*.ts;*.m2ts;*.flv;*.wmv;*.mpg;*.mpeg|Tüm Dosyalar|*.*"
        };

        if (dialog.ShowDialog(this) != true || dialog.FileNames.Length == 0)
            return;

        await _mergeViewModel.AddFilesAsync(dialog.FileNames, _startupCts.Token);
        StatusDot.Fill = (Brush)FindResource("StudioLosslessBrush");
        StatusBarText.Text = $"{dialog.FileNames.Length} klip birleştirme listesine eklendi.";
    }

    private void MergeAddActiveVideo_Click(object sender, RoutedEventArgs e)
    {
        if (!_mpvHost.IsMediaLoaded || string.IsNullOrEmpty(_mpvHost.CurrentFilePath))
            return;

        _mergeViewModel.AddProbedFile(_mpvHost.CurrentFilePath, _currentMediaInfo);
        StatusDot.Fill = (Brush)FindResource("StudioLosslessBrush");
        StatusBarText.Text = $"Aktif video birleştirme listesine eklendi • {Path.GetFileName(_mpvHost.CurrentFilePath)}";
    }

    private void MergeClear_Click(object sender, RoutedEventArgs e) => _mergeViewModel.Clear();

    private void MergeClipPreview_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: MergeClipItem clip } && File.Exists(clip.FilePath))
        {
            LoadVideoFile(clip.FilePath);
            NavCutSplit.IsChecked = true;
        }
    }

    private void MergeClipMoveUp_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: MergeClipItem clip })
            _mergeViewModel.MoveUp(clip);
    }

    private void MergeClipMoveDown_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: MergeClipItem clip })
            _mergeViewModel.MoveDown(clip);
    }

    private void MergeClipRemove_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: MergeClipItem clip })
            _mergeViewModel.Remove(clip);
    }

    private void MergeOption_Changed(object sender, RoutedEventArgs e)
    {
        if (_isUpdatingMergeUi || !IsLoaded)
            return;

        ReadMergeControlsIntoOptions();
        RefreshMergeUi();
    }

    private void MergeQualitySlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_isUpdatingMergeUi || !IsLoaded)
            return;

        ReadMergeControlsIntoOptions();
        RefreshMergeUi();
    }

    private void ReadMergeControlsIntoOptions()
    {
        if (MergeModeLosslessRadio.IsChecked == true)
            _mergeOptions.Mode = MergeMode.ForceLossless;
        else if (MergeModeReencodeRadio.IsChecked == true)
            _mergeOptions.Mode = MergeMode.ForceReencode;
        else
            _mergeOptions.Mode = MergeMode.Auto;

        if ((MergeResolutionComboBox.SelectedItem as ComboBoxItem)?.Tag is string resTag)
        {
            string[] parts = resTag.Split('x');
            if (parts.Length == 2 &&
                int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out int w) &&
                int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out int h))
            {
                _mergeOptions.TargetWidth = w;
                _mergeOptions.TargetHeight = h;
            }
        }

        if ((MergeFpsComboBox.SelectedItem as ComboBoxItem)?.Tag is string fpsTag &&
            double.TryParse(fpsTag, NumberStyles.Float, CultureInfo.InvariantCulture, out double fps))
        {
            _mergeOptions.TargetFps = fps;
        }

        if ((MergeScaleModeComboBox.SelectedItem as ComboBoxItem)?.Tag is string scaleTag &&
            Enum.TryParse(scaleTag, out MergeScaleMode scaleMode))
        {
            _mergeOptions.ScaleMode = scaleMode;
        }

        EncodePreset preset = _mergeOptions.ReencodePreset;
        if ((MergeContainerComboBox.SelectedItem as ComboBoxItem)?.Tag is string containerTag &&
            Enum.TryParse(containerTag, out ContainerFormat container))
        {
            preset.Container = container;
        }

        if ((MergeCodecComboBox.SelectedItem as ComboBoxItem)?.Tag is string codecTag &&
            Enum.TryParse(codecTag, out VideoCodecChoice codec))
        {
            preset.VideoCodec = codec;
        }

        if ((MergeEncoderComboBox.SelectedItem as ComboBoxItem)?.Tag is string engineTag)
        {
            preset.PreferHardware = engineTag == "AutoGpu";
        }

        if ((MergeSpeedComboBox.SelectedItem as ComboBoxItem)?.Tag is string speedTag &&
            Enum.TryParse(speedTag, out EncodeSpeedTier speedTier))
        {
            preset.SpeedTier = speedTier;
        }

        preset.QualityValue = (int)Math.Round(MergeQualitySlider.Value);

        VideoCodecChoice effectiveCodec = preset.GetEffectiveCodecForContainer();
        if (effectiveCodec != preset.VideoCodec)
        {
            preset.VideoCodec = effectiveCodec;
            _isUpdatingMergeUi = true;
            SelectComboItemByTag(MergeCodecComboBox, effectiveCodec.ToString());
            _isUpdatingMergeUi = false;
        }
    }

    private void RefreshMergeUi()
    {
        if (!IsLoaded)
            return;

        HardwareAcceleratorInfo? hw = _hardwareResult?.Recommended;
        _mergeViewModel.UpdateExecutionContext(_mergeOptions.Mode, _mergeOptions.ReencodePreset, hw);

        MergeCompatibilityReport report = _mergeViewModel.Compatibility;
        bool showReencodeOptions = _mergeOptions.Mode == MergeMode.ForceReencode ||
                                   (_mergeOptions.Mode == MergeMode.Auto &&
                                    report.HasEnoughClips &&
                                    report.AllClipsProbed &&
                                    !report.CanLosslessConcat);

        MergeReencodeOptionsPanel.Visibility = showReencodeOptions ? Visibility.Visible : Visibility.Collapsed;
        MergeLosslessHintBorder.Visibility = showReencodeOptions ? Visibility.Collapsed : Visibility.Visible;
        MergeQualityValueText.Text = $"CQ {_mergeOptions.ReencodePreset.QualityValue}";

        if (!showReencodeOptions)
        {
            MergeResolvedModePill.Background = (Brush)FindResource("StudioLosslessBgBrush");
            MergeResolvedModePill.BorderBrush = (Brush)FindResource("StudioLosslessBrush");
            MergeResolvedModeText.Foreground = (Brush)FindResource("StudioLosslessBrush");
            MergeResolvedModeText.Text = "Stream Copy";

            if (_mergeOptions.Mode == MergeMode.ForceLossless && report.HasEnoughClips && report.AllClipsProbed && !report.CanLosslessConcat)
            {
                MergeLosslessHintBorder.Background = (Brush)FindResource("StudioWarningBgBrush");
                MergeLosslessHintBorder.BorderBrush = (Brush)FindResource("StudioWarningBrush");
                MergeLosslessHintText.Text = $"Dikkat: {string.Join(", ", report.MismatchReasons)}. Farklı formatlarda -c copy hatalı çıktı üretebilir.";
            }
            else
            {
                MergeLosslessHintBorder.Background = (Brush)FindResource("StudioLosslessBgBrush");
                MergeLosslessHintBorder.BorderBrush = (Brush)FindResource("StudioLosslessBrush");
                MergeLosslessHintText.Text = report.HasEnoughClips && report.CanLosslessConcat
                    ? $"Tüm klipler uyumlu ({report.RecommendedWidth}×{report.RecommendedHeight}). -f concat -c copy ile anında kayıpsız birleştirilecek."
                    : "Aynı format/çözünürlük algılandığında -f concat -c copy ile saniyeler içinde kayıpsız birleştirilir.";
            }
        }
        else
        {
            ResolvedEncoderInfo resolved = _mergeOptions.ReencodePreset.ResolveEncoder(hw);
            MergeResolvedModeText.Text = resolved.VideoEncoder;

            if (resolved.IsHardwareAccelerated)
            {
                MergeResolvedModePill.Background = (Brush)FindResource("StudioGpuBgBrush");
                MergeResolvedModePill.BorderBrush = (Brush)FindResource("StudioGpuBrush");
                MergeResolvedModeText.Foreground = (Brush)FindResource("StudioGpuBrush");
            }
            else
            {
                MergeResolvedModePill.Background = (Brush)FindResource("StudioAccentBgBrush");
                MergeResolvedModePill.BorderBrush = (Brush)FindResource("StudioAccentBrush");
                MergeResolvedModeText.Foreground = (Brush)FindResource("StudioAccentBrush");
            }
        }

        if (_activeModule == "Merge")
            UpdateSmartModeBadge();
    }

    private void EnqueueMergeJob()
    {
        if (!_mergeViewModel.CanMerge)
            return;

        ReadMergeControlsIntoOptions();
        IReadOnlyList<MergeClipSource> clips = _mergeViewModel.ToClipSources();
        MergeCompatibilityReport report = MergeService.AnalyzeCompatibility(clips);
        bool useLossless = MergeService.ShouldUseLosslessConcat(_mergeOptions.Mode, report);
        string ext = useLossless ? report.DefaultLosslessExtension : _mergeOptions.ReencodePreset.FileExtension;
        string outputPath = QueueViewModel.GenerateUniqueOutputPath(clips[0].FilePath, "_merged", ext);

        _queueViewModel.EnqueueMerge(
            clips,
            outputPath,
            _mergeOptions,
            _hardwareResult?.Recommended,
            report);

        StatusDot.Fill = (Brush)FindResource(useLossless ? "StudioLosslessBrush" : "StudioGpuBrush");
        StatusBarText.Text = $"Kuyruğa eklendi (Birleştir • {clips.Count} klip) • {Path.GetFileName(outputPath)} ({_queueViewModel.PendingCount} iş bekliyor)";
    }

    private async Task ExportMergeDirectAsync()
    {
        if (!_mergeViewModel.CanMerge)
            return;

        ReadMergeControlsIntoOptions();
        IReadOnlyList<MergeClipSource> clips = _mergeViewModel.ToClipSources();
        MergeCompatibilityReport report = MergeService.AnalyzeCompatibility(clips);
        bool useLossless = MergeService.ShouldUseLosslessConcat(_mergeOptions.Mode, report);

        string firstFile = clips[0].FilePath;
        string ext = useLossless ? report.DefaultLosslessExtension : _mergeOptions.ReencodePreset.FileExtension;
        string baseName = Path.GetFileNameWithoutExtension(firstFile);
        string initialDir = Path.GetDirectoryName(firstFile) ?? Environment.GetFolderPath(Environment.SpecialFolder.MyVideos);

        var saveDialog = new SaveFileDialog
        {
            Title = "Birleştirilen Videoyu Kaydet",
            InitialDirectory = initialDir,
            FileName = $"{baseName}_merged{ext}",
            DefaultExt = ext,
            Filter = useLossless
                ? $"Kaynak Format (*{ext})|*{ext}|MP4 (*.mp4)|*.mp4|MKV (*.mkv)|*.mkv|Tüm Dosyalar|*.*"
                : $"{_mergeOptions.ReencodePreset.ContainerDisplayName} (*{ext})|*{ext}|Tüm Dosyalar|*.*"
        };

        if (saveDialog.ShowDialog(this) != true)
            return;

        HardwareAcceleratorInfo? hw = _hardwareResult?.Recommended;
        ResolvedEncoderInfo resolved = _mergeOptions.ReencodePreset.ResolveEncoder(hw);
        string modeLabel = useLossless ? "Kayıpsız Concat" : resolved.DisplayLabel;

        _isExporting = true;
        _exportCts = new CancellationTokenSource();
        RefreshActionBarButtons();
        StatusProgressBar.Value = 0;
        StatusProgressBar.Visibility = Visibility.Visible;
        StatusDot.Fill = (Brush)FindResource(useLossless
            ? "StudioLosslessBrush"
            : resolved.IsHardwareAccelerated ? "StudioGpuBrush" : "StudioAccentBrush");
        StatusBarText.Text = $"Birleştiriliyor ({modeLabel}) • {Path.GetFileName(saveDialog.FileName)}";

        var progress = new Progress<FFmpegProgressInfo>(p =>
        {
            StatusProgressBar.Value = p.Percentage;
            TelemetryText.Text = p.FormatTelemetryLine();
        });

        try
        {
            MergeResult result = await MergeService.MergeAsync(
                clips,
                saveDialog.FileName,
                _mergeOptions.Clone(),
                hw,
                progress,
                _exportCts.Token);

            if (result.Success)
            {
                StatusProgressBar.Value = 100;
                StatusDot.Fill = (Brush)FindResource("StudioLosslessBrush");
                StatusBarText.Text = $"{result.Message} ({result.Elapsed:mm\\:ss})";
                TelemetryText.Text = result.UsedLosslessConcat
                    ? "100%  •  Kayıpsız Concat  •  Tamamlandı"
                    : $"100%  •  {resolved.VideoEncoder}  •  Tamamlandı";
                SetLastExportedOutput(saveDialog.FileName, isFolder: false);
            }
            else
            {
                StatusDot.Fill = (Brush)FindResource("StudioWarningBrush");
                string errSnippet = string.IsNullOrWhiteSpace(result.ErrorDetails)
                    ? result.Message
                    : result.ErrorDetails.Split('\n', StringSplitOptions.RemoveEmptyEntries).LastOrDefault() ?? result.ErrorDetails;
                StatusBarText.Text = $"Birleştirme hatası • {errSnippet.Trim()}";
                TelemetryText.Text = "Hata • FFmpeg başarısız";
            }
        }
        catch (OperationCanceledException)
        {
            StatusDot.Fill = (Brush)FindResource("StudioWarningBrush");
            StatusBarText.Text = "Birleştirme kullanıcı tarafından iptal edildi.";
            TelemetryText.Text = "İptal edildi";
        }
        finally
        {
            _isExporting = false;
            _exportCts?.Dispose();
            _exportCts = null;
            StatusProgressBar.Visibility = Visibility.Collapsed;
            RefreshActionBarButtons();
        }
    }

    private void CutSplitSubMode_Changed(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded)
            return;

        _isAutoSplitSubMode = SplitSubModeRadio.IsChecked == true;
        if (_activeModule == "CutSplit")
        {
            LosslessCutCard.Visibility = _isAutoSplitSubMode ? Visibility.Collapsed : Visibility.Visible;
            AutoSplitCard.Visibility = _isAutoSplitSubMode ? Visibility.Visible : Visibility.Collapsed;
            AudioStreamCard.Visibility = _isAutoSplitSubMode ? Visibility.Collapsed : Visibility.Visible;
            RightPanelModuleSubtitle.Text = _isAutoSplitSubMode
                ? "Videoyu süreye, hedef dosya boyutuna (MB) veya eşit parçalara kayıpsız olarak otomatik bölün."
                : "Tam Kare hassas kesim, Akıllı Hızlı (Bandicut modu) veya keyframe hizalı Kayıpsız Kopya.";
            RefreshCutModeInfoUi();
            RefreshSplitEstimateUi();
            UpdateSmartModeBadge();
        }
    }

    private void SplitOption_Changed(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded)
            return;

        ReadSplitControlsIntoOptions();
        RefreshSplitEstimateUi();
    }

    private void SplitInput_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (!IsLoaded)
            return;

        ReadSplitControlsIntoOptions();
        RefreshSplitEstimateUi();
    }

    private void SplitDurationChip_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: string secStr })
            SplitDurationSecondsTextBox.Text = secStr;
    }

    private void SplitSizeChip_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: string mbStr })
            SplitTargetSizeMbTextBox.Text = mbStr;
    }

    private void SplitCountChip_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: string countStr })
            SplitPartCountTextBox.Text = countStr;
    }

    private void ReadSplitControlsIntoOptions()
    {
        if (SplitBySizeRadio.IsChecked == true)
            _splitOptions.Mode = SplitMode.ByTargetSize;
        else if (SplitByCountRadio.IsChecked == true)
            _splitOptions.Mode = SplitMode.ByPartCount;
        else
            _splitOptions.Mode = SplitMode.ByDuration;

        if (double.TryParse(SplitDurationSecondsTextBox.Text.Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out double sec))
            _splitOptions.ChunkDurationSeconds = sec;
        else
            _splitOptions.ChunkDurationSeconds = 0;

        if (double.TryParse(SplitTargetSizeMbTextBox.Text.Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out double mb))
            _splitOptions.TargetSizeMb = mb;
        else
            _splitOptions.TargetSizeMb = 0;

        if (int.TryParse(SplitPartCountTextBox.Text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int parts))
            _splitOptions.PartCount = parts;
        else
            _splitOptions.PartCount = 0;
    }

    private void RefreshSplitEstimateUi()
    {
        if (!IsLoaded)
            return;

        ReadSplitControlsIntoOptions();

        SplitDurationPanel.Visibility = _splitOptions.Mode == SplitMode.ByDuration ? Visibility.Visible : Visibility.Collapsed;
        SplitTargetSizePanel.Visibility = _splitOptions.Mode == SplitMode.ByTargetSize ? Visibility.Visible : Visibility.Collapsed;
        SplitPartCountPanel.Visibility = _splitOptions.Mode == SplitMode.ByPartCount ? Visibility.Visible : Visibility.Collapsed;

        SplitPlanEstimate estimate = SplitService.EstimateSplitPlan(_currentMediaInfo, _splitOptions);
        SplitEstimateSummaryText.Text = estimate.SummaryText;

        if (_currentMediaInfo is null || estimate.IsValid)
        {
            SplitEstimateBanner.Background = (Brush)FindResource("StudioLosslessBgBrush");
            SplitEstimateBanner.BorderBrush = (Brush)FindResource("StudioLosslessBrush");
            SplitEstimateSummaryText.Foreground = (Brush)FindResource("StudioLosslessBrush");
        }
        else
        {
            SplitEstimateBanner.Background = (Brush)FindResource("StudioWarningBgBrush");
            SplitEstimateBanner.BorderBrush = (Brush)FindResource("StudioWarningBrush");
            SplitEstimateSummaryText.Foreground = (Brush)FindResource("StudioWarningBrush");
        }
    }

    private void EnqueueAutoSplitJob(string inputFile)
    {
        ReadSplitControlsIntoOptions();
        SplitPlanEstimate estimate = SplitService.EstimateSplitPlan(_currentMediaInfo, _splitOptions);
        if (_currentMediaInfo is not null && !estimate.IsValid)
        {
            StatusDot.Fill = (Brush)FindResource("StudioWarningBrush");
            StatusBarText.Text = $"Uyarı • {estimate.SummaryText}";
            return;
        }

        string parentDir = Path.GetDirectoryName(inputFile) ?? Environment.GetFolderPath(Environment.SpecialFolder.MyVideos);
        string baseName = Path.GetFileNameWithoutExtension(inputFile);
        string outputDir = Path.Combine(parentDir, $"{baseName}_split");
        int counter = 2;
        while (Directory.Exists(outputDir))
        {
            outputDir = Path.Combine(parentDir, $"{baseName}_split_{counter}");
            counter++;
        }

        double duration = _currentMediaInfo?.DurationSeconds ?? _mpvHost.Duration;
        _queueViewModel.EnqueueSplit(inputFile, outputDir, _splitOptions, _currentMediaInfo, duration);

        StatusDot.Fill = (Brush)FindResource("StudioLosslessBrush");
        StatusBarText.Text = $"Kuyruğa eklendi (Otomatik Böl) • {Path.GetFileName(inputFile)} ({_queueViewModel.PendingCount} iş bekliyor)";
    }

    private async Task ExportAutoSplitDirectAsync()
    {
        string inputFile = _mpvHost.CurrentFilePath!;
        ReadSplitControlsIntoOptions();

        SplitPlanEstimate estimate = SplitService.EstimateSplitPlan(_currentMediaInfo, _splitOptions);
        if (_currentMediaInfo is not null && !estimate.IsValid)
        {
            StatusDot.Fill = (Brush)FindResource("StudioWarningBrush");
            StatusBarText.Text = $"Uyarı • {estimate.SummaryText}";
            return;
        }

        string initialDir = Path.GetDirectoryName(inputFile) ?? Environment.GetFolderPath(Environment.SpecialFolder.MyVideos);
        var folderDialog = new OpenFolderDialog
        {
            Title = "Bölünen Video Parçalarının Kaydedileceği Klasörü Seç",
            InitialDirectory = initialDir
        };

        if (folderDialog.ShowDialog(this) != true)
            return;

        _isExporting = true;
        _exportCts = new CancellationTokenSource();
        RefreshActionBarButtons();
        StatusProgressBar.Value = 0;
        StatusProgressBar.Visibility = Visibility.Visible;
        StatusDot.Fill = (Brush)FindResource("StudioLosslessBrush");
        StatusBarText.Text = $"Otomatik bölünüyor ({_splitOptions.BuildSummaryText()}) • {Path.GetFileName(inputFile)}";

        var progress = new Progress<FFmpegProgressInfo>(p =>
        {
            StatusProgressBar.Value = p.Percentage;
            TelemetryText.Text = p.FormatTelemetryLine();
        });

        try
        {
            SplitResult result = await SplitService.SplitAsync(
                inputFile,
                folderDialog.FolderName,
                _splitOptions.Clone(),
                _currentMediaInfo,
                progress,
                _exportCts.Token);

            if (result.Success)
            {
                StatusProgressBar.Value = 100;
                StatusDot.Fill = (Brush)FindResource("StudioLosslessBrush");
                StatusBarText.Text = $"{result.Message} ({result.Elapsed:mm\\:ss})";
                TelemetryText.Text = $"100%  •  {result.OutputFiles.Count} parça  •  Tamamlandı";
                SetLastExportedOutput(folderDialog.FolderName, isFolder: true);
            }
            else
            {
                StatusDot.Fill = (Brush)FindResource("StudioWarningBrush");
                string errSnippet = string.IsNullOrWhiteSpace(result.ErrorDetails)
                    ? result.Message
                    : result.ErrorDetails.Split('\n', StringSplitOptions.RemoveEmptyEntries).LastOrDefault() ?? result.ErrorDetails;
                StatusBarText.Text = $"Bölme hatası • {errSnippet.Trim()}";
                TelemetryText.Text = "Hata • FFmpeg başarısız";
            }
        }
        catch (OperationCanceledException)
        {
            StatusDot.Fill = (Brush)FindResource("StudioWarningBrush");
            StatusBarText.Text = "Otomatik bölme kullanıcı tarafından iptal edildi.";
            TelemetryText.Text = "İptal edildi";
        }
        finally
        {
            _isExporting = false;
            _exportCts?.Dispose();
            _exportCts = null;
            StatusProgressBar.Visibility = Visibility.Collapsed;
            RefreshActionBarButtons();
        }
    }

    private async void Export_Click(object sender, RoutedEventArgs e)
    {
        if (_activeModule == "Queue")
        {
            if (_queueViewModel.IsRunning)
                _queueViewModel.Stop();
            else
                await _queueViewModel.StartAsync();
            return;
        }

        if (_isExporting)
        {
            _exportCts?.Cancel();
            return;
        }

        if (_activeModule == "Merge")
        {
            await ExportMergeDirectAsync();
            return;
        }

        if (!_mpvHost.IsMediaLoaded || string.IsNullOrEmpty(_mpvHost.CurrentFilePath))
            return;

        if (_activeModule == "Convert")
        {
            await ExportConvertDirectAsync();
            return;
        }

        if (_isAutoSplitSubMode)
        {
            await ExportAutoSplitDirectAsync();
            return;
        }

        await ExportLosslessCutDirectAsync();
    }

    private async Task ExportConvertDirectAsync()
    {
        ReadControlsIntoPreset();
        string inputFile = _mpvHost.CurrentFilePath!;
        string ext = _currentPreset.FileExtension;
        string baseName = Path.GetFileNameWithoutExtension(inputFile);
        string initialDir = Path.GetDirectoryName(inputFile) ?? Environment.GetFolderPath(Environment.SpecialFolder.MyVideos);

        var saveDialog = new SaveFileDialog
        {
            Title = "Dönüştürülen Videoyu Kaydet",
            InitialDirectory = initialDir,
            FileName = $"{baseName}_converted{ext}",
            DefaultExt = ext,
            Filter = $"{_currentPreset.ContainerDisplayName} (*{ext})|*{ext}|Tüm Dosyalar|*.*"
        };

        if (saveDialog.ShowDialog(this) != true)
            return;

        CutSegment? trim = GetActiveConvertTrimSegment();
        double duration = GetActiveConvertDurationSeconds();
        HardwareAcceleratorInfo? hw = _hardwareResult?.Recommended;
        ResolvedEncoderInfo resolved = _currentPreset.ResolveEncoder(hw);
        bool useTwoPass = _currentPreset.ShouldUseTwoPass(hw);
        int srcW = _currentMediaInfo?.Width ?? 0;
        int srcH = _currentMediaInfo?.Height ?? 0;

        _isExporting = true;
        _exportCts = new CancellationTokenSource();
        RefreshActionBarButtons();
        StatusProgressBar.Value = 0;
        StatusProgressBar.Visibility = Visibility.Visible;
        StatusDot.Fill = (Brush)FindResource(resolved.IsHardwareAccelerated ? "StudioGpuBrush" : "StudioAccentBrush");
        string passSuffix = useTwoPass ? " • 2-Pass" : string.Empty;
        StatusBarText.Text = $"Dönüştürülüyor ({resolved.DisplayLabel}{passSuffix}) • {Path.GetFileName(saveDialog.FileName)}";

        var progress = new Progress<FFmpegProgressInfo>(p =>
        {
            StatusProgressBar.Value = p.Percentage;
            TelemetryText.Text = p.FormatTelemetryLine();
        });

        string? tempChapterFile = ChapterService.WriteTempFfmetadataFile(_chapterOptions, duration, trim);

        try
        {
            FFmpegRunResult result;
            if (useTwoPass)
            {
                result = await FFmpegRunner.RunTwoPassAsync(
                    passPrefix => _currentPreset.BuildTwoPassFfmpegArguments(
                        inputFile,
                        saveDialog.FileName,
                        passPrefix,
                        hw,
                        duration,
                        trim,
                        _videoTransform,
                        _audioOptions,
                        srcW,
                        srcH,
                        _chapterOptions,
                        tempChapterFile,
                        _currentMediaInfo?.Fps ?? 0),
                    duration,
                    progress,
                    _exportCts.Token);
            }
            else
            {
                string arguments = _currentPreset.BuildFfmpegArguments(
                    inputFile,
                    saveDialog.FileName,
                    hw,
                    duration,
                    trim,
                    _videoTransform,
                    _audioOptions,
                    srcW,
                    srcH,
                    _chapterOptions,
                    tempChapterFile,
                    _currentMediaInfo?.Fps ?? 0);

                result = await FFmpegRunner.RunAsync(arguments, duration, progress, _exportCts.Token);
            }

            if (result.Success)
            {
                StatusProgressBar.Value = 100;
                StatusDot.Fill = (Brush)FindResource("StudioLosslessBrush");
                StatusBarText.Text = $"Dönüştürme tamamlandı ({result.Elapsed:mm\\:ss}) • {Path.GetFileName(saveDialog.FileName)}";
                TelemetryText.Text = $"100%  •  {resolved.VideoEncoder}  •  Tamamlandı";
                SetLastExportedOutput(saveDialog.FileName, isFolder: false);
            }
            else
            {
                StatusDot.Fill = (Brush)FindResource("StudioWarningBrush");
                string errSnippet = string.IsNullOrWhiteSpace(result.ErrorOutput)
                    ? $"Çıkış kodu: {result.ExitCode}"
                    : result.ErrorOutput.Split('\n', StringSplitOptions.RemoveEmptyEntries).LastOrDefault() ?? result.ErrorOutput;
                StatusBarText.Text = $"Dönüştürme hatası • {errSnippet.Trim()}";
                TelemetryText.Text = "Hata • FFmpeg başarısız";
            }
        }
        catch (OperationCanceledException)
        {
            StatusDot.Fill = (Brush)FindResource("StudioWarningBrush");
            StatusBarText.Text = "Dönüştürme kullanıcı tarafından iptal edildi.";
            TelemetryText.Text = "İptal edildi";
        }
        finally
        {
            ChapterService.TryDeleteTempFile(tempChapterFile);
            _isExporting = false;
            _exportCts?.Dispose();
            _exportCts = null;
            StatusProgressBar.Visibility = Visibility.Collapsed;
            RefreshActionBarButtons();
        }
    }

    private VideoCutOptions BuildCurrentCutOptions() => new()
    {
        Mode = _cutAccuracyMode,
        RemoveSelectedMode = _isRemoveSegmentMode,
        Hardware = _hardwareResult?.Recommended,
        MediaInfo = _currentMediaInfo,
        AudioOptions = _audioOptions.Clone()
    };

    private async Task ExportLosslessCutDirectAsync()
    {
        string inputFile = _mpvHost.CurrentFilePath!;
        List<CutSegment> rawSegments = Timeline.Segments
            .Where(s => s.DurationSeconds > 0.05)
            .Select(s => new CutSegment(s.StartSeconds, s.EndSeconds))
            .ToList();

        double sourceDuration = Timeline.Duration > 0 ? Timeline.Duration : (_currentMediaInfo?.DurationSeconds ?? 0);
        List<CutSegment> segments = LosslessCutService.ResolveEffectiveSegments(rawSegments, sourceDuration, _isRemoveSegmentMode);

        if (segments.Count == 0)
        {
            StatusBarText.Text = _isRemoveSegmentMode
                ? "Uyarı • Seçili çıkarma alanları tüm videoyu kapsıyor; geriye çıktı kalmıyor."
                : "Uyarı • Dışa aktarmak için en az bir segment (S / E veya + Segment) seçin.";
            StatusDot.Fill = (Brush)FindResource("StudioWarningBrush");
            return;
        }

        string ext = Path.GetExtension(inputFile);
        if (string.IsNullOrWhiteSpace(ext)) ext = ".mp4";
        string baseName = Path.GetFileNameWithoutExtension(inputFile);
        string initialDir = Path.GetDirectoryName(inputFile) ?? Environment.GetFolderPath(Environment.SpecialFolder.MyVideos);

        bool mergeIntoOne = segments.Count == 1 || MergeSegmentsRadio.IsChecked == true;
        string? outputFile = null;
        string? outputFolder = null;

        string modeDialogTitle = _cutAccuracyMode switch
        {
            CutAccuracyMode.SmartCut => "Akıllı Hızlı Çıktı Dosyasını Kaydet",
            CutAccuracyMode.KeyframeCopy => "Kayıpsız Kopya Çıktı Dosyasını Kaydet",
            _ => "Tam Kare Çıktı Dosyasını Kaydet"
        };

        if (mergeIntoOne)
        {
            var saveDialog = new SaveFileDialog
            {
                Title = modeDialogTitle,
                InitialDirectory = initialDir,
                FileName = $"{baseName}_cut{ext}",
                DefaultExt = ext,
                Filter = $"Kaynak Format (*{ext})|*{ext}|MP4 (*.mp4)|*.mp4|MKV (*.mkv)|*.mkv|Tüm Dosyalar|*.*"
            };

            if (saveDialog.ShowDialog(this) != true)
                return;

            outputFile = saveDialog.FileName;
        }
        else
        {
            var folderDialog = new OpenFolderDialog
            {
                Title = "Kesilen Segmentlerin Kaydedileceği Klasörü Seç",
                InitialDirectory = initialDir
            };

            if (folderDialog.ShowDialog(this) != true)
                return;

            outputFolder = folderDialog.FolderName;
        }

        VideoCutOptions cutOptions = BuildCurrentCutOptions();

        _isExporting = true;
        _exportCts = new CancellationTokenSource();
        RefreshActionBarButtons();
        StatusProgressBar.Value = 0;
        StatusProgressBar.Visibility = Visibility.Visible;
        StatusDot.Fill = (Brush)FindResource("StudioAccentBrush");

        string defaultModeBadge = _cutAccuracyMode switch
        {
            CutAccuracyMode.SmartCut => "Akıllı Hızlı",
            CutAccuracyMode.KeyframeCopy => "Kayıpsız Kopya",
            _ => _hardwareResult?.Recommended is { IsHardwareAccelerated: true } hw
                ? $"Tam Kare ({hw.ShortBadge})"
                : "Tam Kare (CPU)"
        };

        var progress = new Progress<LosslessCutProgress>(p =>
        {
            double pct = p.Percent ?? (p.TotalSteps > 0 ? 100.0 * p.CurrentStep / p.TotalSteps : 0);
            StatusProgressBar.Value = pct;
            StatusBarText.Text = p.StatusMessage;
            TelemetryText.Text = !string.IsNullOrWhiteSpace(p.Telemetry)
                ? p.Telemetry
                : $"{pct:0}%  •  {defaultModeBadge}  •  Adım {p.CurrentStep}/{p.TotalSteps}";
        });

        try
        {
            LosslessCutResult result;
            if (segments.Count == 1 && outputFile is not null)
            {
                result = await LosslessCutService.CutSingleSegmentAsync(
                    inputFile, outputFile, segments[0], progress, _exportCts.Token, _audioOptions, cutOptions);
            }
            else if (mergeIntoOne && outputFile is not null)
            {
                result = await LosslessCutService.CutAndMergeSegmentsAsync(
                    inputFile, outputFile, segments, progress, _exportCts.Token, _audioOptions, cutOptions);
            }
            else
            {
                result = await LosslessCutService.CutMultipleSegmentsSeparateAsync(
                    inputFile, outputFolder!, segments, progress, _exportCts.Token, _audioOptions, cutOptions);
            }

            if (result.Success)
            {
                StatusProgressBar.Value = 100;
                StatusDot.Fill = (Brush)FindResource("StudioLosslessBrush");
                StatusBarText.Text = result.Message;
                TelemetryText.Text = $"100%  •  {defaultModeBadge}  •  Tamamlandı";
                if (mergeIntoOne && outputFile is not null)
                    SetLastExportedOutput(outputFile, isFolder: false);
                else if (outputFolder is not null)
                    SetLastExportedOutput(outputFolder, isFolder: true);
            }
            else
            {
                StatusDot.Fill = (Brush)FindResource("StudioWarningBrush");
                StatusBarText.Text = result.Message;
                TelemetryText.Text = $"Hata • {defaultModeBadge} başarısız";
            }
        }
        catch (OperationCanceledException)
        {
            StatusDot.Fill = (Brush)FindResource("StudioWarningBrush");
            StatusBarText.Text = "Kesim işlemi iptal edildi.";
            TelemetryText.Text = "İptal edildi";
        }
        finally
        {
            _isExporting = false;
            _exportCts?.Dispose();
            _exportCts = null;
            StatusProgressBar.Visibility = Visibility.Collapsed;
            RefreshActionBarButtons();
        }
    }

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (Keyboard.FocusedElement is System.Windows.Controls.TextBox)
            return;

        Key actualKey = e.Key == Key.System ? e.SystemKey : e.Key;
        ModifierKeys mods = Keyboard.Modifiers;

        // Add-to-Queue global shortcuts (Alt+A / Ctrl+Alt+A / Ctrl+Shift+A)
        if (actualKey == Key.A)
        {
            if (mods == (ModifierKeys.Control | ModifierKeys.Alt))
            {
                EnqueueAllSourcesFromTopBar();
                e.Handled = true;
                return;
            }

            if (mods == (ModifierKeys.Control | ModifierKeys.Shift))
            {
                EnqueueSelectedSourcesFromTopBar();
                e.Handled = true;
                return;
            }

            if (mods == ModifierKeys.Alt)
            {
                EnqueueCurrentSourceFromTopBar();
                e.Handled = true;
                return;
            }
        }

        if (_activeModule is "Queue" or "Merge" || !_mpvHost.IsMediaLoaded)
            return;

        bool focusInSelector = Keyboard.FocusedElement is ComboBox or ComboBoxItem or ListBox or ListBoxItem;

        switch (actualKey)
        {
            case Key.Space when mods == ModifierKeys.Control:
                Stop_Click(this, new RoutedEventArgs());
                e.Handled = true;
                break;

            case Key.Space:
                _mpvHost.TogglePlayPause();
                e.Handled = true;
                break;

            case Key.Left when mods == ModifierKeys.Control:
                JumpToPreviousKeyframe();
                e.Handled = true;
                break;

            case Key.Right when mods == ModifierKeys.Control:
                JumpToNextKeyframe();
                e.Handled = true;
                break;

            case Key.Left when mods == ModifierKeys.Alt:
                CancelSegmentPreview(pausePlayback: false);
                _mpvHost.SeekRelative(-5.0);
                e.Handled = true;
                break;

            case Key.Right when mods == ModifierKeys.Alt:
                CancelSegmentPreview(pausePlayback: false);
                _mpvHost.SeekRelative(5.0);
                e.Handled = true;
                break;

            case Key.Left when mods == ModifierKeys.Shift:
                CancelSegmentPreview(pausePlayback: false);
                _mpvHost.SeekRelative(-1.0);
                e.Handled = true;
                break;

            case Key.Right when mods == ModifierKeys.Shift:
                CancelSegmentPreview(pausePlayback: false);
                _mpvHost.SeekRelative(1.0);
                e.Handled = true;
                break;

            case Key.Left:
                CancelSegmentPreview(pausePlayback: false);
                _mpvHost.StepBackward();
                e.Handled = true;
                break;

            case Key.Right:
                CancelSegmentPreview(pausePlayback: false);
                _mpvHost.StepForward();
                e.Handled = true;
                break;

            case Key.S when mods == ModifierKeys.None:
            case Key.I when mods == ModifierKeys.None:
                Timeline.SetInPoint(_mpvHost.Position);
                e.Handled = true;
                break;

            case Key.E when mods == ModifierKeys.None:
            case Key.O when mods == ModifierKeys.None:
                Timeline.SetOutPoint(_mpvHost.Position);
                e.Handled = true;
                break;

            case Key.B when mods is ModifierKeys.None or ModifierKeys.Control:
                Timeline.SplitAtPlayhead();
                e.Handled = true;
                break;

            case Key.N when mods == ModifierKeys.Control:
                Timeline.AddSegmentAtPlayhead();
                e.Handled = true;
                break;

            case Key.P when mods == ModifierKeys.Control:
                ToggleSegmentPreview();
                e.Handled = true;
                break;

            case Key.M when mods == ModifierKeys.None:
                Mute_Click(this, new RoutedEventArgs());
                e.Handled = true;
                break;

            case Key.Up when mods == ModifierKeys.None && !focusInSelector:
                TimelineSegment? prevSeg = Timeline.SelectPreviousSegment();
                if (prevSeg is not null)
                {
                    CancelSegmentPreview(pausePlayback: false);
                    _mpvHost.SeekAbsolute(prevSeg.StartSeconds);
                    Timeline.CurrentPosition = prevSeg.StartSeconds;
                    CurrentTimeText.Text = FormatTimecode(prevSeg.StartSeconds);
                }
                e.Handled = true;
                break;

            case Key.Down when mods == ModifierKeys.None && !focusInSelector:
                TimelineSegment? nextSeg = Timeline.SelectNextSegment();
                if (nextSeg is not null)
                {
                    CancelSegmentPreview(pausePlayback: false);
                    _mpvHost.SeekAbsolute(nextSeg.StartSeconds);
                    Timeline.CurrentPosition = nextSeg.StartSeconds;
                    CurrentTimeText.Text = FormatTimecode(nextSeg.StartSeconds);
                }
                e.Handled = true;
                break;

            case Key.Delete:
                Timeline.RemoveSelectedSegment();
                e.Handled = true;
                break;
        }
    }

    private void Window_PreviewDragEnter(object sender, DragEventArgs e)
    {
        if (HasDroppedVideoFile(e.Data))
        {
            e.Effects = DragDropEffects.Copy;
            ShowDragOverlay(true);
        }
        else
        {
            e.Effects = DragDropEffects.None;
        }

        e.Handled = true;
    }

    private void Window_PreviewDragOver(object sender, DragEventArgs e)
    {
        e.Effects = HasDroppedVideoFile(e.Data) ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private void Window_PreviewDragLeave(object sender, DragEventArgs e)
    {
        Point pos = e.GetPosition(this);
        if (pos.X <= 0 || pos.Y <= 0 || pos.X >= ActualWidth || pos.Y >= ActualHeight)
        {
            ShowDragOverlay(false);
        }
    }

    private async void Window_Drop(object sender, DragEventArgs e)
    {
        ShowDragOverlay(false);

        List<string> droppedVideos = GetAllDroppedVideoFiles(e.Data);
        if (droppedVideos.Count == 0)
        {
            e.Handled = true;
            return;
        }

        if (_activeModule == "Queue")
        {
            EnqueueBatchFiles(droppedVideos);
        }
        else if (_activeModule == "Merge")
        {
            await _mergeViewModel.AddFilesAsync(droppedVideos, _startupCts.Token);
            StatusDot.Fill = (Brush)FindResource("StudioLosslessBrush");
            StatusBarText.Text = $"{droppedVideos.Count} klip birleştirme listesine eklendi.";
        }
        else
        {
            LoadSourceFiles(droppedVideos);
        }

        e.Handled = true;
    }

    private void ShowDragOverlay(bool show)
    {
        DragDropOverlay.Visibility = show ? Visibility.Visible : Visibility.Collapsed;

        // Hide native HwndHost while dragging so WPF airspace does not occlude the drop zone overlay
        if (_mpvHost.IsMediaLoaded && _activeModule is not ("Queue" or "Merge"))
        {
            MpvViewportHost.Visibility = show ? Visibility.Collapsed : Visibility.Visible;
        }
    }

    private static bool HasDroppedVideoFile(IDataObject data) => GetAllDroppedVideoFiles(data).Count > 0;

    private static List<string> GetAllDroppedVideoFiles(IDataObject data)
    {
        if (!data.GetDataPresent(DataFormats.FileDrop) ||
            data.GetData(DataFormats.FileDrop) is not string[] entries)
        {
            return [];
        }

        var collected = new List<string>();
        foreach (string entry in entries)
        {
            if (Directory.Exists(entry))
            {
                collected.AddRange(EnumerateVideoFilesInFolder(entry));
            }
            else if (File.Exists(entry) && SupportedVideoExtensions.Contains(Path.GetExtension(entry)))
            {
                collected.Add(entry);
            }
        }

        if (collected.Count > 0)
            return collected.Distinct(StringComparer.OrdinalIgnoreCase).ToList();

        return entries.Where(File.Exists).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    private static string FormatTimecode(double totalSeconds)
    {
        if (double.IsNaN(totalSeconds) || double.IsInfinity(totalSeconds) || totalSeconds < 0)
            return "00:00:00.000";

        TimeSpan ts = TimeSpan.FromSeconds(totalSeconds);
        return $"{(int)ts.TotalHours:00}:{ts.Minutes:00}:{ts.Seconds:00}.{ts.Milliseconds:000}";
    }

    private static string FormatCompactTime(double totalSeconds)
    {
        if (double.IsNaN(totalSeconds) || double.IsInfinity(totalSeconds) || totalSeconds < 0)
            return "00:00.0";

        TimeSpan ts = TimeSpan.FromSeconds(totalSeconds);
        if (ts.TotalHours >= 1)
            return $"{(int)ts.TotalHours:00}:{ts.Minutes:00}:{ts.Seconds:00}";
        return $"{ts.Minutes:00}:{ts.Seconds:00}.{ts.Milliseconds / 100}";
    }

    // ──────────────────────────────────────────────────────────────────────────
    // Visual Tools (Crop Overlay, Rotate / Flip) & Audio Stream Management
    // ──────────────────────────────────────────────────────────────────────────

    private void ResetVisualAndAudioState()
    {
        _videoTransform.Reset();
        _audioOptions.Reset();
        _audioTrackItems.Clear();
        _convertAudioTracks.Clear();
        _chapterOptions.Reset();
        _chapterOptions.IncludeChapters = _currentPreset.IncludeChapters;
        _chapterItems.Clear();

        _isUpdatingVisualUi = true;
        FlipHorizontalCheckBox.IsChecked = false;
        FlipVerticalCheckBox.IsChecked = false;
        SyncCropAndBorderInputsFromModel();
        _isUpdatingVisualUi = false;

        _isUpdatingAudioUi = true;
        RemoveAllAudioCheckBox.IsChecked = false;
        ConvertMuteAllAudioCheckBox.IsChecked = false;
        AudioVolumeSlider.Value = 100;
        ExternalAudioModeComboBox.SelectedIndex = 0;
        _isUpdatingAudioUi = false;

        _isUpdatingChaptersUi = true;
        IncludeChaptersCheckBox.IsChecked = _chapterOptions.IncludeChapters;
        _isUpdatingChaptersUi = false;

        ApplyLiveMpvTransformPreview();
        RefreshVisualToolsUi();
        RefreshAudioStreamUi();
        RefreshConvertAudioTabUi();
        RefreshChaptersTabUi();
    }

    private void SyncCropAndBorderInputsFromModel()
    {
        CropTopTextBox.Text = _videoTransform.CropTop.ToString(CultureInfo.InvariantCulture);
        CropBottomTextBox.Text = _videoTransform.CropBottom.ToString(CultureInfo.InvariantCulture);
        CropLeftTextBox.Text = _videoTransform.CropLeft.ToString(CultureInfo.InvariantCulture);
        CropRightTextBox.Text = _videoTransform.CropRight.ToString(CultureInfo.InvariantCulture);

        BorderTopTextBox.Text = _videoTransform.BorderTop.ToString(CultureInfo.InvariantCulture);
        BorderBottomTextBox.Text = _videoTransform.BorderBottom.ToString(CultureInfo.InvariantCulture);
        BorderLeftTextBox.Text = _videoTransform.BorderLeft.ToString(CultureInfo.InvariantCulture);
        BorderRightTextBox.Text = _videoTransform.BorderRight.ToString(CultureInfo.InvariantCulture);
        BorderColorHexTextBox.Text = VideoTransformOptions.NormalizeHexColor(_videoTransform.BorderColorHex);
    }

    private async void AutoCrop_Click(object sender, RoutedEventArgs e)
    {
        if (_isDetectingAutoCrop || !_mpvHost.IsMediaLoaded || string.IsNullOrEmpty(_mpvHost.CurrentFilePath))
            return;

        int srcW = _currentMediaInfo?.Width ?? 0;
        int srcH = _currentMediaInfo?.Height ?? 0;
        if (srcW <= 0 || srcH <= 0)
        {
            StatusDot.Fill = (Brush)FindResource("StudioWarningBrush");
            StatusBarText.Text = "Uyarı • Otomatik kırpma için video çözünürlüğü henüz okunamadı.";
            return;
        }

        _isDetectingAutoCrop = true;
        AutoCropButton.IsEnabled = false;
        AutoCropButtonText.Text = "Taranıyor...";
        StatusDot.Fill = (Brush)FindResource("StudioAccentBrush");
        StatusBarText.Text = "Otomatik kırpma (cropdetect) siyah kenarlıkları tarıyor...";

        try
        {
            double duration = _currentMediaInfo?.DurationSeconds ?? _mpvHost.Duration;
            AutoCropResult result = await MediaToolsService.DetectAutoCropAsync(
                _mpvHost.CurrentFilePath,
                duration,
                srcW,
                srcH,
                _videoTransform,
                _startupCts.Token);

            if (result.Success)
            {
                _videoTransform.SetCropMargins(result.Top, result.Bottom, result.Left, result.Right, srcW, srcH, fromAutoCrop: true);
                _isUpdatingVisualUi = true;
                SyncCropAndBorderInputsFromModel();
                _isUpdatingVisualUi = false;

                ApplyLiveMpvTransformPreview();
                RefreshVisualToolsUi();
                StatusDot.Fill = (Brush)FindResource("StudioLosslessBrush");
                StatusBarText.Text = result.Message;
            }
            else
            {
                StatusDot.Fill = (Brush)FindResource("StudioWarningBrush");
                StatusBarText.Text = result.Message;
            }
        }
        catch (OperationCanceledException)
        {
            // App closing
        }
        finally
        {
            _isDetectingAutoCrop = false;
            AutoCropButtonText.Text = "Oto Algıla";
            AutoCropButton.IsEnabled = _mpvHost.IsMediaLoaded;
        }
    }

    private void CropEdgeTextBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_isUpdatingVisualUi || !IsLoaded)
            return;

        int top = ParseNonNegativeInt(CropTopTextBox.Text);
        int bottom = ParseNonNegativeInt(CropBottomTextBox.Text);
        int left = ParseNonNegativeInt(CropLeftTextBox.Text);
        int right = ParseNonNegativeInt(CropRightTextBox.Text);

        _videoTransform.SetCropMargins(
            top,
            bottom,
            left,
            right,
            _currentMediaInfo?.Width ?? 0,
            _currentMediaInfo?.Height ?? 0,
            fromAutoCrop: false);

        ApplyLiveMpvTransformPreview();
        RefreshVisualToolsUi();
    }

    private void BorderTextBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_isUpdatingVisualUi || !IsLoaded)
            return;

        int top = ParseNonNegativeInt(BorderTopTextBox.Text);
        int bottom = ParseNonNegativeInt(BorderBottomTextBox.Text);
        int left = ParseNonNegativeInt(BorderLeftTextBox.Text);
        int right = ParseNonNegativeInt(BorderRightTextBox.Text);
        string colorHex = BorderColorHexTextBox.Text;

        _videoTransform.SetBorders(top, bottom, left, right, colorHex);
        ApplyLiveMpvTransformPreview();
        RefreshVisualToolsUi();
    }

    private void BorderColorChip_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: string hex })
        {
            BorderColorHexTextBox.Text = hex;
        }
    }

    private static int ParseNonNegativeInt(string? text)
    {
        if (int.TryParse(text?.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int val) && val > 0)
            return val;
        return 0;
    }

    private void OpenCropOverlay_Click(object sender, RoutedEventArgs e)
    {
        if (!_mpvHost.IsMediaLoaded || string.IsNullOrEmpty(_mpvHost.CurrentFilePath))
            return;

        bool wasPlaying = !_mpvHost.GetIsPaused();
        if (wasPlaying)
            _mpvHost.Pause();

        var dialog = new CropOverlayWindow(
            _mpvHost.CurrentFilePath,
            _mpvHost.Position,
            _videoTransform,
            _videoTransform.Crop)
        {
            Owner = this
        };

        if (dialog.ShowDialog() == true)
        {
            _videoTransform.SetCropFromRegion(
                dialog.ResultCrop,
                _currentMediaInfo?.Width ?? 0,
                _currentMediaInfo?.Height ?? 0,
                fromAutoCrop: false);

            _isUpdatingVisualUi = true;
            SyncCropAndBorderInputsFromModel();
            _isUpdatingVisualUi = false;

            ApplyLiveMpvTransformPreview();
            RefreshVisualToolsUi();

            if (_videoTransform.HasCrop && _activeModule != "Convert")
            {
                NavConvert.IsChecked = true;
                ConvertTabDimensionsRadio.IsChecked = true;
                StatusDot.Fill = (Brush)FindResource("StudioGpuBrush");
                StatusBarText.Text = $"Görsel kırpma uygulandı ({_videoTransform.Crop!.Width}×{_videoTransform.Crop.Height}) • Dönüştür > Boyutlar sekmesine geçildi.";
            }
            else if (_videoTransform.HasCrop)
            {
                StatusDot.Fill = (Brush)FindResource("StudioGpuBrush");
                StatusBarText.Text = $"Görsel kırpma uygulandı • {_videoTransform.Crop!.Width}×{_videoTransform.Crop.Height} (X:{_videoTransform.Crop.X}, Y:{_videoTransform.Crop.Y})";
            }
            else
            {
                StatusBarText.Text = "Kırpma tam kare olarak sıfırlandı.";
            }
        }
    }

    private void ClearCrop_Click(object sender, RoutedEventArgs e)
    {
        _videoTransform.SetCropFromRegion(null, 0, 0);
        _isUpdatingVisualUi = true;
        SyncCropAndBorderInputsFromModel();
        _isUpdatingVisualUi = false;

        ApplyLiveMpvTransformPreview();
        RefreshVisualToolsUi();
        StatusBarText.Text = "Kırpma temizlendi.";
    }

    private void RotateAngle_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: string angleStr } ||
            !int.TryParse(angleStr, NumberStyles.Integer, CultureInfo.InvariantCulture, out int newAngle))
        {
            return;
        }

        int prevAngle = VideoTransformOptions.NormalizeRotation(_videoTransform.RotationDegrees);
        int normalizedNew = VideoTransformOptions.NormalizeRotation(newAngle);
        if (prevAngle == normalizedNew)
            return;

        bool orientationSwapped = (prevAngle is 90 or 270) != (normalizedNew is 90 or 270);
        _videoTransform.RotationDegrees = normalizedNew;

        if (orientationSwapped && _videoTransform.HasCrop)
        {
            _videoTransform.SetCropFromRegion(null, 0, 0);
            _isUpdatingVisualUi = true;
            SyncCropAndBorderInputsFromModel();
            _isUpdatingVisualUi = false;
            StatusBarText.Text = $"Döndürme {normalizedNew}° olarak ayarlandı (yön değiştiği için kırpma sıfırlandı).";
        }
        else
        {
            StatusBarText.Text = normalizedNew == 0
                ? "Döndürme sıfırlandı (0°)."
                : $"Video döndürme {normalizedNew}° olarak ayarlandı.";
        }

        ApplyLiveMpvTransformPreview();
        RefreshVisualToolsUi();
    }

    private void TransformOption_Changed(object sender, RoutedEventArgs e)
    {
        if (_isUpdatingVisualUi || !IsLoaded)
            return;

        _videoTransform.FlipHorizontal = FlipHorizontalCheckBox.IsChecked == true;
        _videoTransform.FlipVertical = FlipVerticalCheckBox.IsChecked == true;

        ApplyLiveMpvTransformPreview();
        RefreshVisualToolsUi();
    }

    private void LiveTransformPreview_Changed(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded)
            return;

        ApplyLiveMpvTransformPreview();
    }

    private void ResetVisualTools_Click(object sender, RoutedEventArgs e)
    {
        _videoTransform.Reset();
        _isUpdatingVisualUi = true;
        FlipHorizontalCheckBox.IsChecked = false;
        FlipVerticalCheckBox.IsChecked = false;
        SyncCropAndBorderInputsFromModel();
        _isUpdatingVisualUi = false;

        ApplyLiveMpvTransformPreview();
        RefreshVisualToolsUi();
        StatusBarText.Text = "Kırpma, döndürme ve dolgu ayarları sıfırlandı.";
    }

    private void ApplyLiveMpvTransformPreview()
    {
        if (!_mpvHost.IsMediaLoaded)
            return;

        if (LiveTransformPreviewCheckBox.IsChecked != true || !_videoTransform.HasAnyTransform)
        {
            _mpvHost.SetVideoFilterPreview(null);
            return;
        }

        string? vf = _videoTransform.BuildPreviewFilter(
            _currentMediaInfo?.Width ?? 0,
            _currentMediaInfo?.Height ?? 0);
        _mpvHost.SetVideoFilterPreview(vf);
    }

    private void RefreshVisualToolsUi()
    {
        if (!IsLoaded)
            return;

        bool hasAny = _videoTransform.HasAnyTransform;
        TransformStatusText.Text = _videoTransform.BuildSummaryText();
        ResetVisualToolsButton.Visibility = hasAny ? Visibility.Visible : Visibility.Collapsed;

        if (hasAny)
        {
            TransformStatusPill.Background = (Brush)FindResource("StudioGpuBgBrush");
            TransformStatusPill.BorderBrush = (Brush)FindResource("StudioGpuBrush");
            TransformStatusText.Foreground = (Brush)FindResource("StudioGpuBrush");
        }
        else
        {
            TransformStatusPill.Background = (Brush)FindResource("StudioBgBrush");
            TransformStatusPill.BorderBrush = (Brush)FindResource("StudioBorderBrush");
            TransformStatusText.Foreground = (Brush)FindResource("StudioTextSecondaryBrush");
        }

        (int postW, int postH) = _videoTransform.GetPostRotateDimensions(
            _currentMediaInfo?.Width ?? 0,
            _currentMediaInfo?.Height ?? 0);
        CropRegion? effectiveCrop = _videoTransform.GetEffectiveCropRegion(postW, postH);

        if (effectiveCrop is { IsValid: true })
        {
            string autoTag = _videoTransform.AutoCropApplied ? " • Oto" : string.Empty;
            CropReadoutText.Text = $"{effectiveCrop.Width}×{effectiveCrop.Height}  (X:{effectiveCrop.X}, Y:{effectiveCrop.Y}){autoTag}";
            CropReadoutText.Foreground = (Brush)FindResource("StudioAccentBrush");
            ClearCropButton.Visibility = Visibility.Visible;
        }
        else if (_videoTransform.HasCropMargins)
        {
            CropReadoutText.Text = $"Kenar kırpma: Ü:{_videoTransform.CropTop} A:{_videoTransform.CropBottom} S:{_videoTransform.CropLeft} Sğ:{_videoTransform.CropRight}";
            CropReadoutText.Foreground = (Brush)FindResource("StudioAccentBrush");
            ClearCropButton.Visibility = Visibility.Visible;
        }
        else
        {
            CropReadoutText.Text = postW > 0 && postH > 0
                ? $"Tam kare ({postW}×{postH})"
                : "Tam kare (kırpma yok)";
            CropReadoutText.Foreground = (Brush)FindResource("StudioTextSecondaryBrush");
            ClearCropButton.Visibility = Visibility.Collapsed;
        }

        try
        {
            string hex = VideoTransformOptions.NormalizeHexColor(_videoTransform.BorderColorHex);
            BorderColorPreviewSwatch.Background = (Brush)new BrushConverter().ConvertFromString(hex)!;
        }
        catch
        {
            BorderColorPreviewSwatch.Background = Brushes.Black;
        }

        int rot = VideoTransformOptions.NormalizeRotation(_videoTransform.RotationDegrees);
        HighlightRotateButton(Rotate0Button, rot == 0);
        HighlightRotateButton(Rotate90Button, rot == 90);
        HighlightRotateButton(Rotate180Button, rot == 180);
        HighlightRotateButton(Rotate270Button, rot == 270);

        RefreshConvertPreviewUi();
    }

    private void HighlightRotateButton(System.Windows.Controls.Button button, bool isActive)
    {
        if (isActive)
        {
            button.Background = (Brush)FindResource("StudioAccentBgBrush");
            button.BorderBrush = (Brush)FindResource("StudioAccentBrush");
            button.Foreground = (Brush)FindResource("StudioAccentBrush");
        }
        else
        {
            button.Background = (Brush)FindResource("StudioSurfaceHoverBrush");
            button.BorderBrush = (Brush)FindResource("StudioBorderBrush");
            button.Foreground = (Brush)FindResource("StudioTextPrimaryBrush");
        }
    }

    private void PopulateAudioTracksFromMedia(MediaInfo info)
    {
        _isUpdatingAudioUi = true;
        _audioTrackItems.Clear();

        for (int i = 0; i < info.AudioStreams.Count; i++)
        {
            MediaStreamInfo s = info.AudioStreams[i];
            string langPart = string.IsNullOrWhiteSpace(s.Language) ? string.Empty : $" [{s.Language.ToUpperInvariant()}]";
            string titlePart = string.IsNullOrWhiteSpace(s.Title) ? string.Empty : $" — {s.Title}";
            string primary = $"Kanal #{i + 1}{langPart}{titlePart}";

            string chText = s.Channels switch
            {
                1 => "Mono",
                2 => "Stereo",
                6 => "5.1",
                8 => "7.1",
                > 0 => $"{s.Channels}ch",
                _ => "--"
            };
            string srText = s.SampleRate > 0 ? $"{s.SampleRate / 1000.0:0.#} kHz" : "--";
            string brText = s.BitRate > 0 ? $" • {s.BitRate / 1000}k" : string.Empty;
            string detail = $"{s.CodecName.ToUpperInvariant()} • {chText} • {srText}{brText}";

            _audioTrackItems.Add(new AudioTrackListItem
            {
                RelativeIndex = i,
                StreamIndex = s.Index,
                CodecName = s.CodecName,
                PrimaryLabel = primary,
                DetailLabel = detail,
                IsSelected = true
            });
        }

        _isUpdatingAudioUi = false;
        SyncAudioTrackSelectionIntoOptions();
        ApplyAudioRulesToCurrentMedia(showStatusFeedback: false);
        RefreshAudioStreamUi();
    }

    private void SyncAudioTrackSelectionIntoOptions()
    {
        _audioOptions.SelectedAudioStreamIndices = _audioTrackItems
            .Where(t => t.IsSelected)
            .Select(t => t.RelativeIndex)
            .ToList();

        bool allSelected = _audioTrackItems.Count > 0 &&
                           _audioOptions.SelectedAudioStreamIndices.Count == _audioTrackItems.Count;

        _audioOptions.HasExplicitTrackSelection = _audioTrackItems.Count > 0 &&
                                                  (!allSelected || _audioTrackItems.Count > 1);
    }

    private void AudioTrackSelection_Changed(object sender, RoutedEventArgs e)
    {
        if (_isUpdatingAudioUi || !IsLoaded)
            return;

        SyncAudioTrackSelectionIntoOptions();
        RefreshAudioStreamUi();
    }

    private void AuditionAudioTrack_Click(object sender, RoutedEventArgs e)
    {
        if (!_mpvHost.IsMediaLoaded || sender is not FrameworkElement { Tag: AudioTrackListItem track })
            return;

        int mpvAid = track.RelativeIndex + 1;
        _mpvHost.SetAudioTrack(mpvAid.ToString(CultureInfo.InvariantCulture));
        StatusDot.Fill = (Brush)FindResource("StudioAccentBrush");
        StatusBarText.Text = $"Önizleme ses kanalı değiştirildi • {track.PrimaryLabel}";
    }

    private void AudioOption_Changed(object sender, RoutedEventArgs e)
    {
        if (_isUpdatingAudioUi || !IsLoaded)
            return;

        _audioOptions.RemoveAllAudio = RemoveAllAudioCheckBox.IsChecked == true;

        if ((ExternalAudioModeComboBox.SelectedItem as ComboBoxItem)?.Tag is string modeTag &&
            Enum.TryParse(modeTag, out ExternalAudioMode mode))
        {
            _audioOptions.ExternalMode = mode;
        }

        if (_mpvHost.IsMediaLoaded)
        {
            _mpvHost.SetAudioTrack(_audioOptions.RemoveAllAudio ? "no" : "auto");
        }

        RefreshAudioStreamUi();
    }

    private void AudioVolumeSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_isUpdatingAudioUi || !IsLoaded)
            return;

        _audioOptions.VolumePercent = Math.Round(e.NewValue);
        RefreshAudioStreamUi();
    }

    private void ResetAudioVolume_Click(object sender, RoutedEventArgs e)
    {
        AudioVolumeSlider.Value = 100;
    }

    private void PickExternalAudio_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = "Harici Ses Dosyası Seç",
            Filter = "Ses Dosyaları|*.mp3;*.aac;*.m4a;*.wav;*.flac;*.ogg;*.opus;*.ac3;*.wma|Tüm Dosyalar|*.*"
        };

        if (dialog.ShowDialog(this) != true)
            return;

        _audioOptions.ExternalAudioPath = dialog.FileName;
        if (_audioOptions.RemoveAllAudio)
        {
            _isUpdatingAudioUi = true;
            RemoveAllAudioCheckBox.IsChecked = false;
            _audioOptions.RemoveAllAudio = false;
            _isUpdatingAudioUi = false;
        }

        RefreshAudioStreamUi();
        StatusDot.Fill = (Brush)FindResource("StudioGpuBrush");
        StatusBarText.Text = $"Harici ses seçildi • {Path.GetFileName(dialog.FileName)}";
    }

    private void ClearExternalAudio_Click(object sender, RoutedEventArgs e)
    {
        _audioOptions.ExternalAudioPath = null;
        RefreshAudioStreamUi();
        StatusBarText.Text = "Harici ses dosyası kaldırıldı.";
    }

    private void RefreshAudioStreamUi()
    {
        if (!IsLoaded)
            return;

        bool hasTracks = _audioTrackItems.Count > 0;
        AudioTracksEmptyText.Visibility = hasTracks ? Visibility.Collapsed : Visibility.Visible;
        AudioTracksEmptyText.Text = _mpvHost.IsMediaLoaded
            ? "Bu videoda dahili ses akışı bulunamadı."
            : "Video yüklendiğinde ses kanalları listelenir.";

        AudioVolumePercentText.Text = $"{Math.Round(_audioOptions.VolumePercent):0}%";

        bool hasExternal = _audioOptions.HasExternalAudio;
        ExternalAudioFileText.Text = hasExternal
            ? Path.GetFileName(_audioOptions.ExternalAudioPath)
            : "Harici ses seç...";
        ClearExternalAudioButton.Visibility = hasExternal ? Visibility.Visible : Visibility.Collapsed;
        ExternalAudioModeComboBox.Visibility = hasExternal ? Visibility.Visible : Visibility.Collapsed;

        ExtractAudioButton.IsEnabled = _mpvHost.IsMediaLoaded && hasTracks && !_isExporting && !_queueViewModel.IsRunning;

        string summary = _audioOptions.BuildSummaryTag();
        if (string.IsNullOrEmpty(summary))
        {
            AudioStreamStatusText.Text = hasTracks ? $"{_audioTrackItems.Count} Kanal" : "Varsayılan";
            AudioStreamStatusPill.Background = (Brush)FindResource("StudioBgBrush");
            AudioStreamStatusPill.BorderBrush = (Brush)FindResource("StudioBorderBrush");
            AudioStreamStatusText.Foreground = (Brush)FindResource("StudioTextSecondaryBrush");
        }
        else
        {
            AudioStreamStatusText.Text = summary;
            bool isWarning = _audioOptions.RemoveAllAudio;
            AudioStreamStatusPill.Background = (Brush)FindResource(isWarning ? "StudioWarningBgBrush" : "StudioAccentBgBrush");
            AudioStreamStatusPill.BorderBrush = (Brush)FindResource(isWarning ? "StudioWarningBrush" : "StudioAccentBrush");
            AudioStreamStatusText.Foreground = (Brush)FindResource(isWarning ? "StudioWarningBrush" : "StudioAccentBrush");
        }

        RefreshConvertPreviewUi();
    }

    private async void ExtractAudio_Click(object sender, RoutedEventArgs e)
    {
        if (_isExporting || _queueViewModel.IsRunning || !_mpvHost.IsMediaLoaded || string.IsNullOrEmpty(_mpvHost.CurrentFilePath))
            return;

        AudioTrackListItem? targetTrack = _audioTrackItems.FirstOrDefault(t => t.IsSelected)
                                          ?? _audioTrackItems.FirstOrDefault();
        if (targetTrack is null)
        {
            StatusDot.Fill = (Brush)FindResource("StudioWarningBrush");
            StatusBarText.Text = "Uyarı • Çıkarılacak ses akışı bulunamadı.";
            return;
        }

        AudioExtractFormat format = AudioExtractFormat.Copy;
        if ((ExtractAudioFormatComboBox.SelectedItem as ComboBoxItem)?.Tag is string fmtTag &&
            Enum.TryParse(fmtTag, out AudioExtractFormat parsedFmt))
        {
            format = parsedFmt;
        }

        string inputFile = _mpvHost.CurrentFilePath;
        string ext = MediaToolsService.GetRecommendedAudioExtractExtension(format, targetTrack.CodecName);
        string baseName = Path.GetFileNameWithoutExtension(inputFile);
        string initialDir = Path.GetDirectoryName(inputFile) ?? Environment.GetFolderPath(Environment.SpecialFolder.MyMusic);

        var saveDialog = new SaveFileDialog
        {
            Title = "Ses Akışını Kaydet",
            InitialDirectory = initialDir,
            FileName = $"{baseName}_audio{targetTrack.RelativeIndex + 1}{ext}",
            DefaultExt = ext,
            Filter = $"Ses Dosyası (*{ext})|*{ext}|Tüm Dosyalar|*.*"
        };

        if (saveDialog.ShowDialog(this) != true)
            return;

        double duration = _currentMediaInfo?.DurationSeconds ?? _mpvHost.Duration;

        _isExporting = true;
        _exportCts = new CancellationTokenSource();
        RefreshActionBarButtons();
        RefreshAudioStreamUi();
        StatusProgressBar.Value = 0;
        StatusProgressBar.Visibility = Visibility.Visible;
        StatusDot.Fill = (Brush)FindResource(format == AudioExtractFormat.Copy ? "StudioLosslessBrush" : "StudioAccentBrush");
        StatusBarText.Text = $"Ses çıkarılıyor ({targetTrack.PrimaryLabel}) • {Path.GetFileName(saveDialog.FileName)}";

        var progress = new Progress<FFmpegProgressInfo>(p =>
        {
            StatusProgressBar.Value = p.Percentage;
            TelemetryText.Text = p.FormatTelemetryLine();
        });

        try
        {
            AudioExtractResult result = await MediaToolsService.ExtractAudioStreamAsync(
                inputFile,
                saveDialog.FileName,
                targetTrack.RelativeIndex,
                format,
                duration,
                progress,
                _exportCts.Token);

            if (result.Success)
            {
                StatusProgressBar.Value = 100;
                StatusDot.Fill = (Brush)FindResource("StudioLosslessBrush");
                StatusBarText.Text = $"{result.Message} ({result.Elapsed:mm\\:ss})";
                TelemetryText.Text = "100%  •  Ses Çıkarma  •  Tamamlandı";
            }
            else
            {
                StatusDot.Fill = (Brush)FindResource("StudioWarningBrush");
                string errSnippet = string.IsNullOrWhiteSpace(result.ErrorDetails)
                    ? result.Message
                    : result.ErrorDetails.Split('\n', StringSplitOptions.RemoveEmptyEntries).LastOrDefault() ?? result.ErrorDetails;
                StatusBarText.Text = $"Ses çıkarma hatası • {errSnippet.Trim()}";
                TelemetryText.Text = "Hata • FFmpeg başarısız";
            }
        }
        catch (OperationCanceledException)
        {
            StatusDot.Fill = (Brush)FindResource("StudioWarningBrush");
            StatusBarText.Text = "Ses çıkarma kullanıcı tarafından iptal edildi.";
            TelemetryText.Text = "İptal edildi";
        }
        finally
        {
            _isExporting = false;
            _exportCts?.Dispose();
            _exportCts = null;
            StatusProgressBar.Visibility = Visibility.Collapsed;
            RefreshActionBarButtons();
            RefreshAudioStreamUi();
        }
    }

    // ──────────────────────────────────────────────────────────────────────────
    // Convert Tab 4: Multi-Track Audio & Auto-Selection Rules
    // ──────────────────────────────────────────────────────────────────────────

    private void RefreshTrackCodecListForContainer(ContainerFormat container)
    {
        bool prev = _isUpdatingTrackEditor;
        _isUpdatingTrackEditor = true;

        IReadOnlyList<AudioCodecDescriptor> codecs = AudioCodecCatalog.GetCodecsForContainer(container);
        TrackCodecComboBox.ItemsSource = codecs;

        if (AudioTrackConfigsListBox.SelectedItem is AudioTrackEncodeConfig selected)
        {
            AudioCodecDescriptor? match = codecs.FirstOrDefault(c => c.Id == selected.Codec)
                                          ?? codecs.FirstOrDefault();
            TrackCodecComboBox.SelectedItem = match;
        }

        _isUpdatingTrackEditor = prev;
    }

    private void EnsureConvertAudioTracksCompatibleWithContainer(ContainerFormat container)
    {
        AudioAutoSelectionRules rules = _currentPreset.AudioRules ?? new AudioAutoSelectionRules();
        foreach (AudioTrackEncodeConfig track in _convertAudioTracks)
        {
            if (!AudioCodecCatalog.IsCodecCompatibleWithContainer(track.Codec, container))
            {
                AudioCodecId fallback = rules.ResolveSafeFallbackEncoder(container);
                AudioCodecDescriptor fbDesc = AudioCodecCatalog.GetDescriptor(fallback);
                track.Codec = fallback;
                if (fbDesc.SupportsBitrate)
                    track.BitrateKbps = rules.FallbackBitrateKbps > 0 ? rules.FallbackBitrateKbps : fbDesc.DefaultBitrateKbps;
            }
        }

        SyncConvertAudioTracksIntoOptions();
        LoadSelectedTrackIntoEditor();
    }

    private void SyncQuickAudioModeChangeToConvertTracks(AudioEncodeMode newMode)
    {
        if (newMode == AudioEncodeMode.Mute)
        {
            _audioOptions.RemoveAllAudio = true;
            _isUpdatingAudioUi = true;
            ConvertMuteAllAudioCheckBox.IsChecked = true;
            RemoveAllAudioCheckBox.IsChecked = true;
            _isUpdatingAudioUi = false;
            RefreshConvertAudioTabUi();
            return;
        }

        if (_audioOptions.RemoveAllAudio)
        {
            _audioOptions.RemoveAllAudio = false;
            _isUpdatingAudioUi = true;
            ConvertMuteAllAudioCheckBox.IsChecked = false;
            RemoveAllAudioCheckBox.IsChecked = false;
            _isUpdatingAudioUi = false;
        }

        AudioCodecId mappedCodec = AudioCodecCatalog.FromLegacyAudioMode(newMode, out int mappedBitrate);
        if (_convertAudioTracks.Count > 0)
        {
            AudioTrackEncodeConfig first = _convertAudioTracks[0];
            first.Codec = mappedCodec;
            if (mappedBitrate > 0)
                first.BitrateKbps = mappedBitrate;
            if (mappedCodec == AudioCodecId.AutoPassthru)
            {
                first.Mixdown = AudioMixdownMode.Auto;
                first.SampleRateHz = 0;
                first.Drc = 0;
                first.GainDb = 0;
            }
        }

        SyncConvertAudioTracksIntoOptions();
        LoadSelectedTrackIntoEditor();
        RefreshConvertAudioTabUi();
    }

    private void ApplyAudioRulesToControls(AudioAutoSelectionRules rules)
    {
        _isUpdatingAudioRulesUi = true;

        SelectComboItemByTag(AudioRuleBehaviorComboBox, rules.SelectionBehavior.ToString());
        AudioRuleLanguagesTextBox.Text = rules.FormatPreferredLanguagesCsv();

        RulePassAacCheckBox.IsChecked = rules.AutoPassthruAac;
        RulePassOpusCheckBox.IsChecked = rules.AutoPassthruOpus;
        RulePassFlacCheckBox.IsChecked = rules.AutoPassthruFlac;
        RulePassAlacCheckBox.IsChecked = rules.AutoPassthruAlac;
        RulePassPcmCheckBox.IsChecked = rules.AutoPassthruPcm;
        RulePassAc3CheckBox.IsChecked = rules.AutoPassthruAc3;
        RulePassEac3CheckBox.IsChecked = rules.AutoPassthruEac3;
        RulePassDtsCheckBox.IsChecked = rules.AutoPassthruDts;
        RulePassTrueHdCheckBox.IsChecked = rules.AutoPassthruTrueHd;

        AudioCodecDescriptor? fbMatch = AudioCodecCatalog.FallbackEncoders.FirstOrDefault(c => c.Id == rules.FallbackEncoder)
                                        ?? AudioCodecCatalog.FallbackEncoders.FirstOrDefault();
        AudioRuleFallbackEncoderComboBox.SelectedItem = fbMatch;
        SelectComboItemByTag(AudioRuleFallbackBitrateComboBox, rules.FallbackBitrateKbps.ToString(CultureInfo.InvariantCulture));
        SelectComboItemByTag(AudioRuleFallbackMixdownComboBox, rules.FallbackMixdown.ToString());

        _isUpdatingAudioRulesUi = false;
    }

    private void ReadAudioRulesFromControls()
    {
        if (!IsLoaded)
            return;

        AudioAutoSelectionRules rules = _currentPreset.AudioRules ??= new AudioAutoSelectionRules();

        if ((AudioRuleBehaviorComboBox.SelectedItem as ComboBoxItem)?.Tag is string bTag &&
            Enum.TryParse(bTag, out AudioTrackSelectionBehavior behavior))
        {
            rules.SelectionBehavior = behavior;
        }

        rules.ParsePreferredLanguagesCsv(AudioRuleLanguagesTextBox.Text);

        rules.AutoPassthruAac = RulePassAacCheckBox.IsChecked == true;
        rules.AutoPassthruOpus = RulePassOpusCheckBox.IsChecked == true;
        rules.AutoPassthruFlac = RulePassFlacCheckBox.IsChecked == true;
        rules.AutoPassthruAlac = RulePassAlacCheckBox.IsChecked == true;
        rules.AutoPassthruPcm = RulePassPcmCheckBox.IsChecked == true;
        rules.AutoPassthruAc3 = RulePassAc3CheckBox.IsChecked == true;
        rules.AutoPassthruEac3 = RulePassEac3CheckBox.IsChecked == true;
        rules.AutoPassthruDts = RulePassDtsCheckBox.IsChecked == true;
        rules.AutoPassthruTrueHd = RulePassTrueHdCheckBox.IsChecked == true;

        if (AudioRuleFallbackEncoderComboBox.SelectedItem is AudioCodecDescriptor fbDesc)
            rules.FallbackEncoder = fbDesc.Id;

        if ((AudioRuleFallbackBitrateComboBox.SelectedItem as ComboBoxItem)?.Tag is string brTag &&
            int.TryParse(brTag, NumberStyles.Integer, CultureInfo.InvariantCulture, out int fbBr))
        {
            rules.FallbackBitrateKbps = fbBr;
        }

        if ((AudioRuleFallbackMixdownComboBox.SelectedItem as ComboBoxItem)?.Tag is string mTag &&
            Enum.TryParse(mTag, out AudioMixdownMode fbMix))
        {
            rules.FallbackMixdown = fbMix;
        }
    }

    private void ApplyAudioRulesToCurrentMedia(bool showStatusFeedback)
    {
        ReadAudioRulesFromControls();
        _convertAudioTracks.Clear();

        if (_currentMediaInfo is { AudioStreams.Count: > 0 } info &&
            _currentPreset.GetEffectiveAudioMode() != AudioEncodeMode.Mute)
        {
            AudioCodecId defCodec = AudioCodecCatalog.FromLegacyAudioMode(_currentPreset.GetEffectiveAudioMode(), out int defBr);
            AudioAutoSelectionRules rules = _currentPreset.AudioRules ?? new AudioAutoSelectionRules();

            List<AudioTrackEncodeConfig> generated = rules.BuildTracksForStreams(
                info.AudioStreams,
                _currentPreset.Container,
                defCodec,
                defBr);

            foreach (AudioTrackEncodeConfig t in generated)
                _convertAudioTracks.Add(t);
        }

        SyncConvertAudioTracksIntoOptions();

        if (_convertAudioTracks.Count > 0)
            AudioTrackConfigsListBox.SelectedIndex = 0;

        RefreshConvertAudioTabUi();

        if (showStatusFeedback)
        {
            StatusDot.Fill = (Brush)FindResource("StudioLosslessBrush");
            StatusBarText.Text = _convertAudioTracks.Count > 0
                ? $"Otomatik ses kuralları uygulandı • {_convertAudioTracks.Count} parça oluşturuldu."
                : "Otomatik ses kuralları kaydedildi (medya yüklendiğinde uygulanır).";
        }
    }

    private void SyncConvertAudioTracksIntoOptions()
    {
        _audioOptions.TrackConfigs = _convertAudioTracks.Select(t => t.Clone()).ToList();
    }

    private void RefreshConvertAudioTabUi()
    {
        if (!IsLoaded)
            return;

        bool hasTracks = _convertAudioTracks.Count > 0;
        ConvertAudioEmptyText.Visibility = hasTracks ? Visibility.Collapsed : Visibility.Visible;
        ConvertAudioEmptyText.Text = _currentMediaInfo is null
            ? "Video yüklendiğinde ses parçaları otomatik oluşturulur."
            : (_currentMediaInfo.AudioStreams.Count == 0
                ? "Kaynak videoda ses akışı yok. '+ Harici' ile dışarıdan ses ekleyebilirsiniz."
                : "Ses parçası yok. '+ Parça' veya 'Oto Kural' ile parça ekleyebilirsiniz.");

        if (_audioOptions.RemoveAllAudio)
        {
            ConvertAudioCountText.Text = "Sessiz";
            ConvertAudioCountPill.Background = (Brush)FindResource("StudioWarningBgBrush");
            ConvertAudioCountPill.BorderBrush = (Brush)FindResource("StudioWarningBrush");
            ConvertAudioCountText.Foreground = (Brush)FindResource("StudioWarningBrush");
        }
        else
        {
            ConvertAudioCountText.Text = $"{_convertAudioTracks.Count} parça";
            ConvertAudioCountPill.Background = (Brush)FindResource(hasTracks ? "StudioAccentBgBrush" : "StudioBgBrush");
            ConvertAudioCountPill.BorderBrush = (Brush)FindResource(hasTracks ? "StudioAccentBrush" : "StudioBorderBrush");
            ConvertAudioCountText.Foreground = (Brush)FindResource(hasTracks ? "StudioAccentBrush" : "StudioTextSecondaryBrush");
        }

        LoadSelectedTrackIntoEditor();
        RefreshConvertPreviewUi();
    }

    private void LoadSelectedTrackIntoEditor()
    {
        if (!IsLoaded)
            return;

        if (AudioTrackConfigsListBox.SelectedItem is not AudioTrackEncodeConfig track || _audioOptions.RemoveAllAudio)
        {
            SelectedAudioTrackEditorCard.Visibility = Visibility.Collapsed;
            return;
        }

        SelectedAudioTrackEditorCard.Visibility = Visibility.Visible;
        _isUpdatingTrackEditor = true;

        // Populate source stream choices
        TrackSourceStreamComboBox.Items.Clear();
        if (track.IsExternalTrack)
        {
            TrackSourceStreamComboBox.Items.Add(new ComboBoxItem
            {
                Content = $"Harici: {Path.GetFileName(track.ExternalAudioPath)}",
                Tag = -1,
                IsSelected = true
            });
            TrackSourceStreamComboBox.IsEnabled = false;
        }
        else
        {
            TrackSourceStreamComboBox.IsEnabled = true;
            if (_currentMediaInfo is { AudioStreams.Count: > 0 } info)
            {
                for (int i = 0; i < info.AudioStreams.Count; i++)
                {
                    TrackSourceStreamComboBox.Items.Add(new ComboBoxItem
                    {
                        Content = AudioAutoSelectionRules.FormatStreamSourceLabel(info.AudioStreams[i], i),
                        Tag = i
                    });
                }

                int selIdx = Math.Clamp(track.SourceStreamRelativeIndex, 0, info.AudioStreams.Count - 1);
                TrackSourceStreamComboBox.SelectedIndex = selIdx;
            }
            else
            {
                TrackSourceStreamComboBox.Items.Add(new ComboBoxItem
                {
                    Content = $"Kanal #{track.SourceStreamRelativeIndex + 1}",
                    Tag = track.SourceStreamRelativeIndex,
                    IsSelected = true
                });
            }
        }

        // Codec selector
        IReadOnlyList<AudioCodecDescriptor> codecs = AudioCodecCatalog.GetCodecsForContainer(_currentPreset.Container);
        TrackCodecComboBox.ItemsSource = codecs;
        AudioCodecDescriptor desc = codecs.FirstOrDefault(c => c.Id == track.Codec)
                                    ?? codecs.FirstOrDefault()
                                    ?? AudioCodecCatalog.GetDescriptor(AudioCodecId.Aac);
        TrackCodecComboBox.SelectedItem = desc;

        PopulateTrackBitrateComboBox(desc, track.BitrateKbps);
        SelectComboItemByTag(TrackMixdownComboBox, track.Mixdown.ToString());
        SelectComboItemByTag(TrackSampleRateComboBox, track.SampleRateHz.ToString(CultureInfo.InvariantCulture));
        TrackNameTextBox.Text = track.TrackName ?? string.Empty;

        TrackDrcSlider.Value = Math.Clamp(track.Drc, 0.0, 4.0);
        TrackDrcValueText.Text = track.Drc < 0.1 ? "Kapalı" : track.Drc.ToString("0.0", CultureInfo.InvariantCulture);

        TrackGainSlider.Value = Math.Clamp(track.GainDb, -20.0, 20.0);
        TrackGainValueText.Text = track.GainDb > 0.05
            ? $"+{track.GainDb:0.#} dB"
            : $"{track.GainDb:0.#} dB";

        UpdateTrackPassthruEditorState(track, desc);
        _isUpdatingTrackEditor = false;
    }

    private void PopulateTrackBitrateComboBox(AudioCodecDescriptor desc, int currentBitrate)
    {
        TrackBitrateComboBox.Items.Clear();
        if (!desc.SupportsBitrate || desc.AllowedBitrates.Count == 0)
        {
            TrackBitrateComboBox.Items.Add(new ComboBoxItem
            {
                Content = desc.IsPassthru ? "Kopya" : "Kayıpsız",
                Tag = 0,
                IsSelected = true
            });
            TrackBitrateComboBox.IsEnabled = false;
            return;
        }

        TrackBitrateComboBox.IsEnabled = true;
        int targetBr = currentBitrate > 0 ? currentBitrate : desc.DefaultBitrateKbps;
        ComboBoxItem? match = null;

        foreach (int br in desc.AllowedBitrates)
        {
            var item = new ComboBoxItem { Content = $"{br} kbps", Tag = br };
            TrackBitrateComboBox.Items.Add(item);
            if (br == targetBr)
                match = item;
        }

        if (match is not null)
        {
            TrackBitrateComboBox.SelectedItem = match;
        }
        else
        {
            int closestIdx = 0;
            int minDiff = int.MaxValue;
            for (int i = 0; i < desc.AllowedBitrates.Count; i++)
            {
                int diff = Math.Abs(desc.AllowedBitrates[i] - targetBr);
                if (diff < minDiff)
                {
                    minDiff = diff;
                    closestIdx = i;
                }
            }
            TrackBitrateComboBox.SelectedIndex = closestIdx;
        }
    }

    private void UpdateTrackPassthruEditorState(AudioTrackEncodeConfig track, AudioCodecDescriptor desc)
    {
        bool isPassthru = desc.IsPassthru;
        TrackMixdownComboBox.IsEnabled = !isPassthru;
        TrackSampleRateComboBox.IsEnabled = !isPassthru;
        TrackDspSlidersPanel.IsEnabled = !isPassthru;
        TrackDspSlidersPanel.Opacity = isPassthru ? 0.45 : 1.0;

        if (!isPassthru)
        {
            TrackPassthruHintBorder.Visibility = Visibility.Collapsed;
            return;
        }

        TrackPassthruHintBorder.Visibility = Visibility.Visible;
        AudioAutoSelectionRules rules = _currentPreset.AudioRules ?? new AudioAutoSelectionRules();
        AudioCodecDescriptor fbDesc = AudioCodecCatalog.GetDescriptor(rules.ResolveSafeFallbackEncoder(_currentPreset.Container));

        bool willCopy;
        if (desc.IsAutoPassthru)
        {
            willCopy = !track.IsExternalTrack &&
                       rules.IsSourceCodecAllowedForAutoPassthru(track.SourceCodecName, _currentPreset.Container);
        }
        else
        {
            willCopy = AudioCodecCatalog.IsCodecCompatibleWithContainer(desc.Id, _currentPreset.Container) &&
                       (track.IsExternalTrack || AudioCodecCatalog.MatchesSourceCodec(desc.Id, track.SourceCodecName));
        }

        if (willCopy || string.IsNullOrWhiteSpace(track.SourceCodecName))
        {
            TrackPassthruHintBorder.Background = (Brush)FindResource("StudioLosslessBgBrush");
            TrackPassthruHintBorder.BorderBrush = (Brush)FindResource("StudioLosslessBrush");
            TrackPassthruHintText.Foreground = (Brush)FindResource("StudioLosslessBrush");
            string srcLabel = string.IsNullOrWhiteSpace(track.SourceCodecName) ? "Kaynak" : track.SourceCodecName.ToUpperInvariant();
            TrackPassthruHintText.Text = $"Kayıpsız Passthru aktif ({srcLabel} → Stream Copy).";
        }
        else
        {
            TrackPassthruHintBorder.Background = (Brush)FindResource("StudioWarningBgBrush");
            TrackPassthruHintBorder.BorderBrush = (Brush)FindResource("StudioWarningBrush");
            TrackPassthruHintText.Foreground = (Brush)FindResource("StudioWarningBrush");
            TrackPassthruHintText.Text = $"Kaynak ({track.SourceCodecName.ToUpperInvariant()}) bu passthru kuralına uymuyor → Yedek kodlayıcı: {fbDesc.ShortName} {rules.FallbackBitrateKbps}k.";
        }
    }

    private void AddAudioTrack_Click(object sender, RoutedEventArgs e)
    {
        if (_audioOptions.RemoveAllAudio)
        {
            _audioOptions.RemoveAllAudio = false;
            _isUpdatingAudioUi = true;
            ConvertMuteAllAudioCheckBox.IsChecked = false;
            RemoveAllAudioCheckBox.IsChecked = false;
            _isUpdatingAudioUi = false;
        }

        AudioCodecId defCodec = AudioCodecCatalog.FromLegacyAudioMode(_currentPreset.GetEffectiveAudioMode(), out int defBr);
        AudioCodecDescriptor desc = AudioCodecCatalog.GetDescriptor(defCodec);
        if (!AudioCodecCatalog.IsCodecCompatibleWithContainer(defCodec, _currentPreset.Container))
        {
            defCodec = (_currentPreset.AudioRules ?? new AudioAutoSelectionRules()).ResolveSafeFallbackEncoder(_currentPreset.Container);
            desc = AudioCodecCatalog.GetDescriptor(defCodec);
            defBr = desc.DefaultBitrateKbps;
        }

        int nextStreamRelIdx = 0;
        string sourceLabel = "Kanal #1";
        string sourceCodec = string.Empty;
        string? sourceLang = null;
        int sourceChannels = 2;
        string title = string.Empty;

        if (_currentMediaInfo is { AudioStreams.Count: > 0 } info)
        {
            HashSet<int> usedIndices = _convertAudioTracks
                .Where(t => !t.IsExternalTrack)
                .Select(t => t.SourceStreamRelativeIndex)
                .ToHashSet();

            nextStreamRelIdx = Enumerable.Range(0, info.AudioStreams.Count)
                .FirstOrDefault(i => !usedIndices.Contains(i), 0);

            MediaStreamInfo s = info.AudioStreams[nextStreamRelIdx];
            sourceLabel = AudioAutoSelectionRules.FormatStreamSourceLabel(s, nextStreamRelIdx);
            sourceCodec = s.CodecName;
            sourceLang = s.Language;
            sourceChannels = s.Channels > 0 ? s.Channels : 2;
            title = s.Title ?? string.Empty;
        }

        var track = new AudioTrackEncodeConfig
        {
            SourceStreamRelativeIndex = nextStreamRelIdx,
            SourceLabel = sourceLabel,
            SourceCodecName = sourceCodec,
            SourceLanguage = sourceLang,
            SourceChannels = sourceChannels,
            Codec = defCodec,
            BitrateKbps = defBr > 0 ? defBr : desc.DefaultBitrateKbps,
            Mixdown = desc.IsPassthru ? AudioMixdownMode.Auto : AudioMixdownMode.Stereo,
            SampleRateHz = 0,
            TrackName = title
        };

        _convertAudioTracks.Add(track);
        SyncConvertAudioTracksIntoOptions();
        AudioTrackConfigsListBox.SelectedItem = track;
        RefreshConvertAudioTabUi();
    }

    private void AddExternalAudioTrack_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = "Harici Ses Parçası Ekle",
            Filter = "Ses Dosyaları|*.mp3;*.aac;*.m4a;*.wav;*.flac;*.ogg;*.opus;*.ac3;*.eac3;*.dts;*.wma|Tüm Dosyalar|*.*"
        };

        if (dialog.ShowDialog(this) != true)
            return;

        if (_audioOptions.RemoveAllAudio)
        {
            _audioOptions.RemoveAllAudio = false;
            _isUpdatingAudioUi = true;
            ConvertMuteAllAudioCheckBox.IsChecked = false;
            RemoveAllAudioCheckBox.IsChecked = false;
            _isUpdatingAudioUi = false;
        }

        AudioCodecId defCodec = _currentPreset.Container == ContainerFormat.WebM ? AudioCodecId.Opus : AudioCodecId.Aac;
        AudioCodecDescriptor desc = AudioCodecCatalog.GetDescriptor(defCodec);

        var extTrack = new AudioTrackEncodeConfig
        {
            SourceStreamRelativeIndex = -1,
            ExternalAudioPath = dialog.FileName,
            SourceLabel = Path.GetFileName(dialog.FileName),
            Codec = defCodec,
            BitrateKbps = desc.DefaultBitrateKbps,
            Mixdown = AudioMixdownMode.Stereo,
            SampleRateHz = 0
        };

        _convertAudioTracks.Add(extTrack);
        SyncConvertAudioTracksIntoOptions();
        AudioTrackConfigsListBox.SelectedItem = extTrack;
        RefreshConvertAudioTabUi();

        StatusDot.Fill = (Brush)FindResource("StudioGpuBrush");
        StatusBarText.Text = $"Harici ses parçası eklendi • {Path.GetFileName(dialog.FileName)}";
    }

    private void ApplyAudioRulesNow_Click(object sender, RoutedEventArgs e)
    {
        ApplyAudioRulesToCurrentMedia(showStatusFeedback: true);
    }

    private void ConvertMuteAllAudio_Changed(object sender, RoutedEventArgs e)
    {
        if (_isUpdatingAudioUi || !IsLoaded)
            return;

        bool muted = ConvertMuteAllAudioCheckBox.IsChecked == true;
        _audioOptions.RemoveAllAudio = muted;

        _isUpdatingAudioUi = true;
        RemoveAllAudioCheckBox.IsChecked = muted;
        _isUpdatingAudioUi = false;

        if (_mpvHost.IsMediaLoaded)
            _mpvHost.SetAudioTrack(muted ? "no" : "auto");

        RefreshConvertAudioTabUi();
        RefreshAudioStreamUi();
    }

    private void AudioTrackConfigsListBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!IsLoaded)
            return;

        LoadSelectedTrackIntoEditor();
    }

    private void AuditionConfigTrack_Click(object sender, RoutedEventArgs e)
    {
        if (!_mpvHost.IsMediaLoaded || sender is not FrameworkElement { Tag: AudioTrackEncodeConfig track })
            return;

        if (track.IsExternalTrack)
        {
            StatusDot.Fill = (Brush)FindResource("StudioWarningBrush");
            StatusBarText.Text = "Harici ses parçası dışa aktarma sırasında eklenecektir.";
            return;
        }

        int mpvAid = Math.Max(0, track.SourceStreamRelativeIndex) + 1;
        _mpvHost.SetAudioTrack(mpvAid.ToString(CultureInfo.InvariantCulture));
        StatusDot.Fill = (Brush)FindResource("StudioAccentBrush");
        StatusBarText.Text = $"Önizleme ses parçası değiştirildi • {track.HeaderDisplay}";
    }

    private void RemoveAudioTrack_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: AudioTrackEncodeConfig track })
            return;

        int idx = _convertAudioTracks.IndexOf(track);
        if (idx < 0)
            return;

        _convertAudioTracks.RemoveAt(idx);
        SyncConvertAudioTracksIntoOptions();

        if (_convertAudioTracks.Count > 0)
            AudioTrackConfigsListBox.SelectedIndex = Math.Clamp(idx, 0, _convertAudioTracks.Count - 1);

        RefreshConvertAudioTabUi();
    }

    private void TrackCodecComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isUpdatingTrackEditor || !IsLoaded ||
            AudioTrackConfigsListBox.SelectedItem is not AudioTrackEncodeConfig track ||
            TrackCodecComboBox.SelectedItem is not AudioCodecDescriptor desc)
        {
            return;
        }

        _isUpdatingTrackEditor = true;
        track.Codec = desc.Id;

        if (desc.IsPassthru)
        {
            track.Mixdown = AudioMixdownMode.Auto;
            track.SampleRateHz = 0;
            track.Drc = 0;
            track.GainDb = 0;
            SelectComboItemByTag(TrackMixdownComboBox, AudioMixdownMode.Auto.ToString());
            SelectComboItemByTag(TrackSampleRateComboBox, "0");
            TrackDrcSlider.Value = 0;
            TrackDrcValueText.Text = "Kapalı";
            TrackGainSlider.Value = 0;
            TrackGainValueText.Text = "0 dB";
        }
        else if (desc.SupportsBitrate && (track.BitrateKbps <= 0 || !desc.AllowedBitrates.Contains(track.BitrateKbps)))
        {
            track.BitrateKbps = desc.DefaultBitrateKbps;
        }

        PopulateTrackBitrateComboBox(desc, track.BitrateKbps);
        UpdateTrackPassthruEditorState(track, desc);
        _isUpdatingTrackEditor = false;

        SyncConvertAudioTracksIntoOptions();
        RefreshConvertPreviewUi();
    }

    private void TrackEditor_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_isUpdatingTrackEditor || !IsLoaded ||
            AudioTrackConfigsListBox.SelectedItem is not AudioTrackEncodeConfig track)
        {
            return;
        }

        if (!track.IsExternalTrack && TrackSourceStreamComboBox.SelectedItem is ComboBoxItem { Tag: int relIdx })
        {
            track.SourceStreamRelativeIndex = relIdx;
            if (_currentMediaInfo is { AudioStreams.Count: > 0 } info && relIdx >= 0 && relIdx < info.AudioStreams.Count)
            {
                MediaStreamInfo s = info.AudioStreams[relIdx];
                track.SourceLabel = AudioAutoSelectionRules.FormatStreamSourceLabel(s, relIdx);
                track.SourceCodecName = s.CodecName;
                track.SourceLanguage = s.Language;
                track.SourceChannels = s.Channels > 0 ? s.Channels : 2;
            }
        }

        if (TrackBitrateComboBox.SelectedItem is ComboBoxItem { Tag: int br } && br > 0)
            track.BitrateKbps = br;

        if ((TrackMixdownComboBox.SelectedItem as ComboBoxItem)?.Tag is string mixTag &&
            Enum.TryParse(mixTag, out AudioMixdownMode mixdown))
        {
            track.Mixdown = mixdown;
        }

        if ((TrackSampleRateComboBox.SelectedItem as ComboBoxItem)?.Tag is string srTag &&
            int.TryParse(srTag, NumberStyles.Integer, CultureInfo.InvariantCulture, out int srHz))
        {
            track.SampleRateHz = srHz;
        }

        AudioCodecDescriptor desc = AudioCodecCatalog.GetDescriptor(track.Codec);
        UpdateTrackPassthruEditorState(track, desc);
        SyncConvertAudioTracksIntoOptions();
        RefreshConvertPreviewUi();
    }

    private void TrackNameTextBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_isUpdatingTrackEditor || !IsLoaded ||
            AudioTrackConfigsListBox.SelectedItem is not AudioTrackEncodeConfig track)
        {
            return;
        }

        track.TrackName = TrackNameTextBox.Text ?? string.Empty;
        SyncConvertAudioTracksIntoOptions();
        RefreshConvertPreviewUi();
    }

    private void TrackDrcSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_isUpdatingTrackEditor || !IsLoaded ||
            AudioTrackConfigsListBox.SelectedItem is not AudioTrackEncodeConfig track)
        {
            return;
        }

        double val = Math.Round(e.NewValue, 1);
        track.Drc = val;
        TrackDrcValueText.Text = val < 0.1 ? "Kapalı" : val.ToString("0.0", CultureInfo.InvariantCulture);
        SyncConvertAudioTracksIntoOptions();
        RefreshConvertPreviewUi();
    }

    private void TrackGainSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_isUpdatingTrackEditor || !IsLoaded ||
            AudioTrackConfigsListBox.SelectedItem is not AudioTrackEncodeConfig track)
        {
            return;
        }

        double val = Math.Round(e.NewValue * 2.0) / 2.0;
        track.GainDb = val;
        TrackGainValueText.Text = val > 0.05 ? $"+{val:0.#} dB" : $"{val:0.#} dB";
        SyncConvertAudioTracksIntoOptions();
        RefreshConvertPreviewUi();
    }

    private void ResetTrackGain_Click(object sender, RoutedEventArgs e)
    {
        TrackGainSlider.Value = 0;
    }

    private void AudioRules_Changed(object sender, RoutedEventArgs e)
    {
        if (_isUpdatingAudioRulesUi || !IsLoaded)
            return;

        ReadAudioRulesFromControls();
        if (AudioTrackConfigsListBox.SelectedItem is AudioTrackEncodeConfig track)
            UpdateTrackPassthruEditorState(track, AudioCodecCatalog.GetDescriptor(track.Codec));
    }

    private void AudioRuleLanguages_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_isUpdatingAudioRulesUi || !IsLoaded)
            return;

        ReadAudioRulesFromControls();
    }

    private void AudioLangChip_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: string langs })
            AudioRuleLanguagesTextBox.Text = langs;
    }

    // ──────────────────────────────────────────────────────────────────────────
    // Convert Tab 5: Chapters (Create, Timestamp Naming, Import/Export)
    // ──────────────────────────────────────────────────────────────────────────

    private void PopulateChaptersFromMedia(MediaInfo info)
    {
        _isUpdatingChaptersUi = true;
        _chapterItems.Clear();
        _chapterOptions.Chapters.Clear();
        _chapterOptions.HasCustomChapters = false;
        _chapterOptions.IncludeChapters = _currentPreset.IncludeChapters;
        IncludeChaptersCheckBox.IsChecked = _chapterOptions.IncludeChapters;

        foreach (MediaChapterInfo ch in info.SafeChapters)
        {
            _chapterItems.Add(new ChapterMarker
            {
                Index = ch.Index,
                StartSeconds = ch.StartSeconds,
                EndSeconds = ch.EndSeconds,
                Title = ch.Title
            });
        }

        NormalizeChapterCollection(markCustom: false);
        _isUpdatingChaptersUi = false;
        RefreshChaptersTabUi();
    }

    private void NormalizeChapterCollection(bool markCustom)
    {
        double totalDur = _currentMediaInfo?.DurationSeconds ?? _mpvHost.Duration;
        List<ChapterMarker> list = _chapterItems.ToList();
        ChapterService.NormalizeChapters(list, totalDur);

        bool orderChanged = list.Count == _chapterItems.Count &&
                            Enumerable.Range(0, list.Count).Any(i => !ReferenceEquals(list[i], _chapterItems[i]));
        if (orderChanged)
        {
            _chapterItems.Clear();
            foreach (ChapterMarker item in list)
                _chapterItems.Add(item);
        }

        _chapterOptions.Chapters = list.Select(c => c.Clone()).ToList();
        if (markCustom)
            _chapterOptions.HasCustomChapters = true;
    }

    private void RefreshChaptersTabUi()
    {
        if (!IsLoaded)
            return;

        bool hasChapters = _chapterItems.Count > 0;
        ChaptersEmptyText.Visibility = hasChapters ? Visibility.Collapsed : Visibility.Visible;
        ExportChaptersButton.IsEnabled = hasChapters;

        if (!_chapterOptions.IncludeChapters)
        {
            ChaptersCountText.Text = "Kapalı";
            ChaptersCountPill.Background = (Brush)FindResource("StudioWarningBgBrush");
            ChaptersCountPill.BorderBrush = (Brush)FindResource("StudioWarningBrush");
            ChaptersCountText.Foreground = (Brush)FindResource("StudioWarningBrush");
        }
        else
        {
            ChaptersCountText.Text = $"{_chapterItems.Count} bölüm";
            ChaptersCountPill.Background = (Brush)FindResource(hasChapters ? "StudioAccentBgBrush" : "StudioBgBrush");
            ChaptersCountPill.BorderBrush = (Brush)FindResource(hasChapters ? "StudioAccentBrush" : "StudioBorderBrush");
            ChaptersCountText.Foreground = (Brush)FindResource(hasChapters ? "StudioAccentBrush" : "StudioTextSecondaryBrush");
        }

        RefreshConvertPreviewUi();
    }

    private void IncludeChapters_Changed(object sender, RoutedEventArgs e)
    {
        if (_isUpdatingChaptersUi || !IsLoaded)
            return;

        bool include = IncludeChaptersCheckBox.IsChecked == true;
        _chapterOptions.IncludeChapters = include;
        _currentPreset.IncludeChapters = include;
        RefreshChaptersTabUi();
    }

    private void AddChapterAtPlayhead_Click(object sender, RoutedEventArgs e)
    {
        double pos = _mpvHost.IsMediaLoaded ? Math.Max(0, _mpvHost.Position) : 0.0;
        string prefix = string.IsNullOrWhiteSpace(ChapterAutoPrefixTextBox.Text)
            ? "Bölüm"
            : ChapterAutoPrefixTextBox.Text.Trim();

        // If first marker added is beyond 0.5s, also create an automatic intro marker at 00:00:00.000
        if (_chapterItems.Count == 0 && pos > 0.5)
        {
            _chapterItems.Add(new ChapterMarker
            {
                StartSeconds = 0,
                Title = $"{prefix} 1"
            });
        }

        _chapterItems.Add(new ChapterMarker
        {
            StartSeconds = pos,
            Title = $"{prefix} {_chapterItems.Count + 1}"
        });

        _chapterOptions.IncludeChapters = true;
        _isUpdatingChaptersUi = true;
        IncludeChaptersCheckBox.IsChecked = true;
        _isUpdatingChaptersUi = false;

        NormalizeChapterCollection(markCustom: true);
        RefreshChaptersTabUi();

        StatusDot.Fill = (Brush)FindResource("StudioAccentBrush");
        StatusBarText.Text = $"Bölüm işaretçisi eklendi • {ChapterMarker.FormatTimestamp(pos)}";
    }

    private void AutoGenerateChapters_Click(object sender, RoutedEventArgs e)
    {
        // Restore source chapters if list was cleared and source has chapters
        if (_chapterItems.Count == 0 && _currentMediaInfo is { SafeChapters.Count: > 0 } info)
        {
            PopulateChaptersFromMedia(info);
            StatusDot.Fill = (Brush)FindResource("StudioLosslessBrush");
            StatusBarText.Text = $"Kaynak videodaki {info.SafeChapters.Count} bölüm geri yüklendi.";
            return;
        }

        double duration = _currentMediaInfo?.DurationSeconds ?? _mpvHost.Duration;
        if (duration <= 1.0)
        {
            StatusDot.Fill = (Brush)FindResource("StudioWarningBrush");
            StatusBarText.Text = "Uyarı • Otomatik bölüm oluşturmak için önce bir video yükleyin.";
            return;
        }

        int count = duration switch
        {
            <= 120 => 4,
            <= 600 => 6,
            <= 1800 => 8,
            _ => 10
        };

        string prefix = string.IsNullOrWhiteSpace(ChapterAutoPrefixTextBox.Text)
            ? "Bölüm"
            : ChapterAutoPrefixTextBox.Text.Trim();

        _chapterItems.Clear();
        double step = duration / count;
        for (int i = 0; i < count; i++)
        {
            _chapterItems.Add(new ChapterMarker
            {
                StartSeconds = i * step,
                Title = $"{prefix} {i + 1}"
            });
        }

        _chapterOptions.IncludeChapters = true;
        _isUpdatingChaptersUi = true;
        IncludeChaptersCheckBox.IsChecked = true;
        _isUpdatingChaptersUi = false;

        NormalizeChapterCollection(markCustom: true);
        RefreshChaptersTabUi();

        StatusDot.Fill = (Brush)FindResource("StudioLosslessBrush");
        StatusBarText.Text = $"{count} eşit aralıklı bölüm işaretçisi oluşturuldu.";
    }

    private void ClearChapters_Click(object sender, RoutedEventArgs e)
    {
        _chapterItems.Clear();
        _chapterOptions.Chapters.Clear();
        _chapterOptions.HasCustomChapters = false;
        RefreshChaptersTabUi();
        StatusBarText.Text = "Bölüm işaretçileri temizlendi.";
    }

    private void ImportChapters_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = "Bölüm İşaretçilerini İçe Aktar",
            Filter = "Bölüm Dosyaları (*.csv;*.txt;*.ffmetadata;*.json)|*.csv;*.txt;*.ffmetadata;*.json|CSV (*.csv)|*.csv|OGM / Metin (*.txt)|*.txt|FFMETADATA (*.ffmetadata)|*.ffmetadata|JSON (*.json)|*.json|Tüm Dosyalar|*.*"
        };

        if (dialog.ShowDialog(this) != true)
            return;

        double duration = _currentMediaInfo?.DurationSeconds ?? _mpvHost.Duration;
        ChapterImportResult result = ChapterService.ImportFromFile(dialog.FileName, duration);
        if (!result.Success)
        {
            StatusDot.Fill = (Brush)FindResource("StudioWarningBrush");
            StatusBarText.Text = result.Message;
            return;
        }

        _chapterItems.Clear();
        foreach (ChapterMarker ch in result.Chapters)
            _chapterItems.Add(ch);

        _chapterOptions.IncludeChapters = true;
        _isUpdatingChaptersUi = true;
        IncludeChaptersCheckBox.IsChecked = true;
        _isUpdatingChaptersUi = false;

        NormalizeChapterCollection(markCustom: true);
        RefreshChaptersTabUi();

        StatusDot.Fill = (Brush)FindResource("StudioLosslessBrush");
        StatusBarText.Text = $"{result.Message} • {Path.GetFileName(dialog.FileName)}";
    }

    private void ExportChapters_Click(object sender, RoutedEventArgs e)
    {
        if (_chapterItems.Count == 0)
            return;

        string baseName = _mpvHost.IsMediaLoaded && !string.IsNullOrEmpty(_mpvHost.CurrentFilePath)
            ? Path.GetFileNameWithoutExtension(_mpvHost.CurrentFilePath)
            : "video";

        var dialog = new SaveFileDialog
        {
            Title = "Bölüm İşaretçilerini Dışa Aktar",
            FileName = $"{baseName}_chapters.csv",
            DefaultExt = ".csv",
            Filter = "CSV Bölüm Dosyası (*.csv)|*.csv|OGM Bölüm Metni (*.txt)|*.txt|FFmpeg Metadata (*.ffmetadata)|*.ffmetadata|JSON (*.json)|*.json"
        };

        if (dialog.ShowDialog(this) != true)
            return;

        try
        {
            double duration = _currentMediaInfo?.DurationSeconds ?? _mpvHost.Duration;
            ChapterService.ExportToFile(dialog.FileName, _chapterItems.ToList(), duration);
            StatusDot.Fill = (Brush)FindResource("StudioLosslessBrush");
            StatusBarText.Text = $"{_chapterItems.Count} bölüm dışa aktarıldı • {Path.GetFileName(dialog.FileName)}";
        }
        catch (Exception ex)
        {
            StatusDot.Fill = (Brush)FindResource("StudioWarningBrush");
            StatusBarText.Text = $"Bölüm dışa aktarma hatası • {ex.Message}";
        }
    }

    private void SeekToChapter_Click(object sender, RoutedEventArgs e)
    {
        if (!_mpvHost.IsMediaLoaded || sender is not FrameworkElement { Tag: ChapterMarker marker })
            return;

        _mpvHost.SeekAbsolute(marker.StartSeconds);
        Timeline.CurrentPosition = marker.StartSeconds;
        CurrentTimeText.Text = FormatTimecode(marker.StartSeconds);
        StatusBarText.Text = $"Bölüm #{marker.Index} ({marker.Title}) • {marker.StartTimecode}";
    }

    private void ChapterTimecode_LostFocus(object sender, RoutedEventArgs e)
    {
        if (_isUpdatingChaptersUi || sender is not System.Windows.Controls.TextBox tb || tb.Tag is not ChapterMarker marker)
            return;

        if (ChapterMarker.TryParseTimestamp(tb.Text, out double parsed))
        {
            marker.StartSeconds = parsed;
            NormalizeChapterCollection(markCustom: true);
            RefreshChaptersTabUi();
        }
        else
        {
            tb.Text = marker.StartTimecode;
        }
    }

    private void ChapterTitle_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_isUpdatingChaptersUi || !IsLoaded)
            return;

        _chapterOptions.Chapters = _chapterItems.Select(c => c.Clone()).ToList();
        _chapterOptions.HasCustomChapters = true;
        RefreshConvertPreviewUi();
    }

    private void RemoveChapter_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: ChapterMarker marker })
            return;

        _chapterItems.Remove(marker);
        NormalizeChapterCollection(markCustom: _chapterItems.Count > 0);
        RefreshChaptersTabUi();
    }

    private void RenumberChapters_Click(object sender, RoutedEventArgs e)
    {
        if (_chapterItems.Count == 0)
            return;

        string prefix = string.IsNullOrWhiteSpace(ChapterAutoPrefixTextBox.Text)
            ? "Bölüm"
            : ChapterAutoPrefixTextBox.Text.Trim();

        _isUpdatingChaptersUi = true;
        for (int i = 0; i < _chapterItems.Count; i++)
        {
            _chapterItems[i].Title = $"{prefix} {i + 1}";
        }
        _isUpdatingChaptersUi = false;

        NormalizeChapterCollection(markCustom: true);
        RefreshChaptersTabUi();
        StatusDot.Fill = (Brush)FindResource("StudioLosslessBrush");
        StatusBarText.Text = $"{_chapterItems.Count} bölüm '{prefix} 1..{_chapterItems.Count}' olarak adlandırıldı.";
    }
}
