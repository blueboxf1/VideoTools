using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Microsoft.Win32;
using VideoTools.Core;
using VideoTools.Models;
using Wpf.Ui.Controls;

namespace VideoTools.Views;

public partial class PresetManagerWindow : FluentWindow
{
    private readonly PresetManagerService _presetManager;
    private readonly EncodePreset _currentActiveSettings;
    private readonly HardwareAcceleratorInfo? _hardware;

    private string _activeCategoryFilter = "Tümü";
    private EncodePreset? _selectedPreset;
    private bool _isLoadingEditor;

    public EncodePreset? AppliedPreset { get; private set; }

    public PresetManagerWindow(
        PresetManagerService presetManager,
        EncodePreset currentActiveSettings,
        HardwareAcceleratorInfo? hardware,
        string? initialSelectedPresetId = null)
    {
        InitializeComponent();

        _presetManager = presetManager;
        _currentActiveSettings = currentActiveSettings.Clone();
        _hardware = hardware;

        RefreshPresetList(initialSelectedPresetId ?? _presetManager.DefaultPresetId);
    }

    private void RefreshPresetList(string? selectPresetId = null)
    {
        string targetId = selectPresetId ?? _selectedPreset?.Id ?? _presetManager.DefaultPresetId;
        IReadOnlyList<EncodePreset> filtered = _presetManager.Search(SearchTextBox.Text, _activeCategoryFilter);

        PresetsListBox.ItemsSource = filtered;
        PresetCountText.Text = $"{filtered.Count} profil";

        EncodePreset? match = filtered.FirstOrDefault(p => string.Equals(p.Id, targetId, StringComparison.OrdinalIgnoreCase))
                              ?? filtered.FirstOrDefault();
        PresetsListBox.SelectedItem = match;
        if (match is null)
        {
            LoadPresetIntoEditor(null);
        }
    }

    private void LoadPresetIntoEditor(EncodePreset? preset)
    {
        _selectedPreset = preset;
        _isLoadingEditor = true;

        bool hasSelection = preset is not null;
        bool isEditable = preset is { IsBuiltIn: false };

        EditorFormPanel.IsEnabled = hasSelection;
        ApplyPresetButton.IsEnabled = hasSelection;
        ExportPresetButton.IsEnabled = hasSelection;
        ClonePresetButton.IsEnabled = hasSelection;
        SetDefaultButton.IsEnabled = hasSelection && !preset!.IsDefault;
        DeletePresetButton.IsEnabled = isEditable;
        SaveChangesButton.Visibility = isEditable ? Visibility.Visible : Visibility.Collapsed;
        BuiltInBadge.Visibility = preset is { IsBuiltIn: true } ? Visibility.Visible : Visibility.Collapsed;
        BuiltInHintBanner.Visibility = preset is { IsBuiltIn: true } ? Visibility.Visible : Visibility.Collapsed;

        EditNameTextBox.IsReadOnly = !isEditable;
        EditCategoryTextBox.IsReadOnly = !isEditable;
        EditDescriptionTextBox.IsReadOnly = !isEditable;
        EditContainerComboBox.IsEnabled = isEditable;
        EditCodecComboBox.IsEnabled = isEditable;
        EditEngineComboBox.IsEnabled = isEditable;
        EditSpeedComboBox.IsEnabled = isEditable;
        EditRateControlComboBox.IsEnabled = isEditable;
        EditRateValueTextBox.IsReadOnly = !isEditable;
        EditResolutionComboBox.IsEnabled = isEditable;
        EditAudioComboBox.IsEnabled = isEditable;

        if (preset is null)
        {
            DetailHeaderTitle.Text = "Ön ayar seçilmedi";
            DetailResolvedEncoderText.Text = "Kodlayıcı: --";
            EditNameTextBox.Text = string.Empty;
            EditCategoryTextBox.Text = string.Empty;
            EditDescriptionTextBox.Text = string.Empty;
            EditRateValueTextBox.Text = string.Empty;
            _isLoadingEditor = false;
            return;
        }

        ResolvedEncoderInfo resolved = preset.ResolveEncoder(_hardware);
        DetailHeaderTitle.Text = preset.Name;
        DetailResolvedEncoderText.Text = $"Kodlayıcı: {resolved.DisplayLabel}  •  {preset.QuickSpecsLine}";

        EditNameTextBox.Text = preset.Name;
        EditCategoryTextBox.Text = preset.Category;
        EditDescriptionTextBox.Text = preset.Description;

        SelectComboItemByTag(EditContainerComboBox, preset.Container.ToString());
        VideoCodecChoice displayCodec = preset.VideoEncoder != VideoEncoderId.Auto
            ? VideoEncoderCatalog.MapEncoderToLegacyCodec(preset.VideoEncoder)
            : preset.VideoCodec;
        bool displayHardware = preset.VideoEncoder != VideoEncoderId.Auto
            ? VideoEncoderCatalog.GetDescriptor(preset.VideoEncoder).IsHardware
            : preset.PreferHardware;
        SelectComboItemByTag(EditCodecComboBox, displayCodec.ToString());
        SelectComboItemByTag(EditEngineComboBox, displayHardware ? "AutoGpu" : "Cpu");
        SelectComboItemByTag(EditSpeedComboBox, preset.SpeedTier.ToString());
        SelectComboItemByTag(EditRateControlComboBox, preset.RateControl.ToString());
        SelectComboItemByTag(EditResolutionComboBox, preset.TargetHeight.ToString(CultureInfo.InvariantCulture));
        SelectComboItemByTag(EditAudioComboBox, preset.AudioMode.ToString());

        UpdateRateControlField(preset.RateControl, preset.QualityValue, preset.AverageBitrateKbps, preset.TargetSizeMb);

        _isLoadingEditor = false;
    }

    private void UpdateRateControlField(RateControlMode mode, int qualityValue, int avgBitrateKbps, double targetSizeMb)
    {
        if (mode == RateControlMode.TargetFileSize)
        {
            EditRateValueLabel.Text = "Hedef Boyut (MB)";
            EditRateValueTextBox.Text = targetSizeMb.ToString("0.#", CultureInfo.InvariantCulture);
        }
        else if (mode == RateControlMode.AverageBitrate)
        {
            EditRateValueLabel.Text = "Ortalama Bit Hızı (kbps)";
            EditRateValueTextBox.Text = avgBitrateKbps.ToString(CultureInfo.InvariantCulture);
        }
        else
        {
            EditRateValueLabel.Text = "CQ / CRF Değeri (14-36)";
            EditRateValueTextBox.Text = qualityValue.ToString(CultureInfo.InvariantCulture);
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

    private EncodePreset? BuildUpdatedPresetFromEditor()
    {
        if (_selectedPreset is null || _selectedPreset.IsBuiltIn)
            return null;

        EncodePreset edited = _selectedPreset.Clone();
        edited.Name = string.IsNullOrWhiteSpace(EditNameTextBox.Text) ? edited.Name : EditNameTextBox.Text.Trim();
        edited.Category = string.IsNullOrWhiteSpace(EditCategoryTextBox.Text) ? PresetCategories.Custom : EditCategoryTextBox.Text.Trim();
        edited.Description = EditDescriptionTextBox.Text.Trim();

        if ((EditContainerComboBox.SelectedItem as ComboBoxItem)?.Tag is string cTag &&
            Enum.TryParse(cTag, out ContainerFormat container))
            edited.Container = container;

        if ((EditCodecComboBox.SelectedItem as ComboBoxItem)?.Tag is string vTag &&
            Enum.TryParse(vTag, out VideoCodecChoice codec))
            edited.VideoCodec = codec;

        if ((EditEngineComboBox.SelectedItem as ComboBoxItem)?.Tag is string eTag)
            edited.PreferHardware = eTag == "AutoGpu";

        VideoCodecChoice prevEffectiveCodec = _selectedPreset.VideoEncoder != VideoEncoderId.Auto
            ? VideoEncoderCatalog.MapEncoderToLegacyCodec(_selectedPreset.VideoEncoder)
            : _selectedPreset.VideoCodec;
        bool prevEffectiveHw = _selectedPreset.VideoEncoder != VideoEncoderId.Auto
            ? VideoEncoderCatalog.GetDescriptor(_selectedPreset.VideoEncoder).IsHardware
            : _selectedPreset.PreferHardware;

        if (edited.VideoCodec != prevEffectiveCodec ||
            edited.PreferHardware != prevEffectiveHw ||
            (edited.VideoEncoder != VideoEncoderId.Auto &&
             !VideoEncoderCatalog.IsEncoderCompatibleWithContainer(edited.VideoEncoder, edited.Container)))
        {
            edited.VideoEncoder = VideoEncoderId.Auto;
            edited.EncoderPresetIndex = -1;
        }

        if ((EditSpeedComboBox.SelectedItem as ComboBoxItem)?.Tag is string sTag &&
            Enum.TryParse(sTag, out EncodeSpeedTier speed))
            edited.SpeedTier = speed;

        if ((EditRateControlComboBox.SelectedItem as ComboBoxItem)?.Tag is string rTag &&
            Enum.TryParse(rTag, out RateControlMode rc))
            edited.RateControl = rc;

        if (edited.RateControl == RateControlMode.TargetFileSize)
        {
            if (double.TryParse(EditRateValueTextBox.Text.Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out double mb) && mb > 0)
                edited.TargetSizeMb = Math.Clamp(mb, 1, 100000);
        }
        else if (edited.RateControl == RateControlMode.AverageBitrate)
        {
            if (int.TryParse(EditRateValueTextBox.Text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int kbps) && kbps > 0)
                edited.AverageBitrateKbps = Math.Clamp(kbps, 100, 250000);
        }
        else
        {
            if (int.TryParse(EditRateValueTextBox.Text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int cq))
                edited.QualityValue = Math.Clamp(cq, 12, 55);
        }

        if ((EditResolutionComboBox.SelectedItem as ComboBoxItem)?.Tag is string resTag &&
            int.TryParse(resTag, NumberStyles.Integer, CultureInfo.InvariantCulture, out int height))
            edited.TargetHeight = height;

        if ((EditAudioComboBox.SelectedItem as ComboBoxItem)?.Tag is string aTag &&
            Enum.TryParse(aTag, out AudioEncodeMode audio))
            edited.AudioMode = audio;

        edited.VideoCodec = edited.GetEffectiveCodecForContainer();
        edited.AudioMode = edited.GetEffectiveAudioMode();
        return edited;
    }

    private void ShowFeedback(string message, bool isWarning = false)
    {
        FeedbackStatusText.Text = message;
        FeedbackStatusText.Foreground = (Brush)FindResource(isWarning ? "StudioWarningBrush" : "StudioLosslessBrush");
    }

    private void SearchTextBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        SearchPlaceholder.Visibility = string.IsNullOrEmpty(SearchTextBox.Text) ? Visibility.Visible : Visibility.Collapsed;
        RefreshPresetList();
    }

    private void CategoryFilter_Checked(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded || sender is not RadioButton { Tag: string cat })
            return;

        _activeCategoryFilter = cat;
        RefreshPresetList();
    }

    private void PresetsListBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        LoadPresetIntoEditor(PresetsListBox.SelectedItem as EncodePreset);
    }

    private void PresetsListBox_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (_selectedPreset is not null)
        {
            ApplyPreset_Click(sender, e);
        }
    }

    private void EditRateControlComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isLoadingEditor || _selectedPreset is null)
            return;

        if ((EditRateControlComboBox.SelectedItem as ComboBoxItem)?.Tag is string rTag &&
            Enum.TryParse(rTag, out RateControlMode mode))
        {
            UpdateRateControlField(mode, _selectedPreset.QualityValue, _selectedPreset.AverageBitrateKbps, _selectedPreset.TargetSizeMb);
        }
    }

    private void CreateFromCurrent_Click(object sender, RoutedEventArgs e)
    {
        EncodePreset newPreset = _currentActiveSettings.Clone();
        newPreset.Name = $"Özel • {newPreset.ContainerDisplayName} {newPreset.CodecDisplayName}";
        newPreset.Category = PresetCategories.Custom;
        newPreset.Description = "Ana penceredeki aktif dönüştürme ayarlarından oluşturuldu.";

        EncodePreset added = _presetManager.AddCustomPreset(newPreset);
        _activeCategoryFilter = "Tümü";
        CatAllRadio.IsChecked = true;
        RefreshPresetList(added.Id);
        EditNameTextBox.Focus();
        EditNameTextBox.SelectAll();
        ShowFeedback($"Yeni özel ön ayar oluşturuldu: {added.Name}");
    }

    private void ClonePreset_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedPreset is null) return;

        EncodePreset cloned = _presetManager.ClonePreset(_selectedPreset);
        _activeCategoryFilter = "Tümü";
        CatAllRadio.IsChecked = true;
        RefreshPresetList(cloned.Id);
        EditNameTextBox.Focus();
        EditNameTextBox.SelectAll();
        ShowFeedback($"Ön ayar klonlandı: {cloned.Name}");
    }

    private void SetDefault_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedPreset is null) return;

        _presetManager.SetDefaultPreset(_selectedPreset.Id);
        RefreshPresetList(_selectedPreset.Id);
        ShowFeedback($"Varsayılan ön ayar güncellendi: {_selectedPreset.Name}");
    }

    private void SaveChanges_Click(object sender, RoutedEventArgs e)
    {
        EncodePreset? edited = BuildUpdatedPresetFromEditor();
        if (edited is null) return;

        if (_presetManager.UpdateCustomPreset(edited))
        {
            RefreshPresetList(edited.Id);
            ShowFeedback($"Değişiklikler kaydedildi: {edited.Name}");
        }
    }

    private void DeletePreset_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedPreset is null || _selectedPreset.IsBuiltIn) return;

        string deletedName = _selectedPreset.Name;
        if (_presetManager.DeleteCustomPreset(_selectedPreset.Id))
        {
            RefreshPresetList(_presetManager.DefaultPresetId);
            ShowFeedback($"Ön ayar silindi: {deletedName}", isWarning: true);
        }
    }

    private void ExportPreset_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedPreset is null) return;

        string safeName = string.Concat(_selectedPreset.Name.Split(Path.GetInvalidFileNameChars())).Trim();
        if (string.IsNullOrWhiteSpace(safeName)) safeName = "preset";

        var dialog = new SaveFileDialog
        {
            Title = "Ön Ayarı Dışa Aktar",
            FileName = $"{safeName}.json",
            DefaultExt = ".json",
            Filter = "VideoTools Ön Ayar (*.json)|*.json|Tüm Dosyalar|*.*"
        };

        if (dialog.ShowDialog(this) != true)
            return;

        try
        {
            _presetManager.ExportPresetsToFile(dialog.FileName, [_selectedPreset]);
            ShowFeedback($"Dışa aktarıldı: {Path.GetFileName(dialog.FileName)}");
        }
        catch (Exception ex)
        {
            ShowFeedback($"Dışa aktarma hatası: {ex.Message}", isWarning: true);
        }
    }

    private void ExportAllCustom_Click(object sender, RoutedEventArgs e)
    {
        List<EncodePreset> customs = _presetManager.GetAllPresets().Where(p => !p.IsBuiltIn).ToList();
        if (customs.Count == 0)
        {
            ShowFeedback("Dışa aktarılacak özel ön ayar bulunamadı.", isWarning: true);
            return;
        }

        var dialog = new SaveFileDialog
        {
            Title = "Tüm Özel Ön Ayarları Dışa Aktar",
            FileName = "VideoTools_Ozel_OnAyarlar.json",
            DefaultExt = ".json",
            Filter = "VideoTools Ön Ayar (*.json)|*.json|Tüm Dosyalar|*.*"
        };

        if (dialog.ShowDialog(this) != true)
            return;

        try
        {
            _presetManager.ExportPresetsToFile(dialog.FileName, customs);
            ShowFeedback($"{customs.Count} özel ön ayar dışa aktarıldı.");
        }
        catch (Exception ex)
        {
            ShowFeedback($"Dışa aktarma hatası: {ex.Message}", isWarning: true);
        }
    }

    private void ImportPresets_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = "Ön Ayar Dosyası İçe Aktar",
            Filter = "JSON Ön Ayar Dosyaları (*.json)|*.json|Tüm Dosyalar|*.*"
        };

        if (dialog.ShowDialog(this) != true)
            return;

        PresetImportResult result = _presetManager.ImportPresetsFromFile(dialog.FileName);
        if (!string.IsNullOrEmpty(result.ErrorMessage))
        {
            ShowFeedback(result.ErrorMessage, isWarning: true);
            return;
        }

        _activeCategoryFilter = "Tümü";
        CatAllRadio.IsChecked = true;
        RefreshPresetList(result.ImportedPresets.FirstOrDefault()?.Id);
        ShowFeedback($"{result.ImportedCount} ön ayar başarıyla içe aktarıldı.");
    }

    private void ApplyPreset_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedPreset is null) return;

        if (!_selectedPreset.IsBuiltIn)
        {
            EncodePreset? edited = BuildUpdatedPresetFromEditor();
            if (edited is not null)
            {
                _presetManager.UpdateCustomPreset(edited);
                AppliedPreset = edited;
            }
            else
            {
                AppliedPreset = _selectedPreset.Clone();
            }
        }
        else
        {
            AppliedPreset = _selectedPreset.Clone();
        }

        DialogResult = true;
        Close();
    }

    private void Close_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            Close_Click(sender, e);
            e.Handled = true;
        }
    }
}
