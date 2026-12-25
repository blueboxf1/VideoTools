using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using VideoTools.Models;
using Wpf.Ui.Controls;

namespace VideoTools.Views;

public partial class BatchSelectTitlesWindow : FluentWindow
{
    private readonly List<SourceTitleItem> _allItems;

    public IReadOnlyList<SourceTitleItem> SelectedTitles { get; private set; } = [];

    public BatchSelectTitlesWindow(IEnumerable<SourceTitleItem> titles, string activePresetSummary)
    {
        InitializeComponent();

        _allItems = titles.ToList();
        PresetSummaryText.Text = $"Profil: {activePresetSummary}";

        ApplyFilter();
        UpdateSelectionSummary();
    }

    private void ApplyFilter()
    {
        string q = FilterTextBox.Text.Trim();
        if (string.IsNullOrEmpty(q))
        {
            TitlesItemsControl.ItemsSource = _allItems;
        }
        else
        {
            TitlesItemsControl.ItemsSource = _allItems
                .Where(t => t.FileName.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                            t.MetadataSummary.Contains(q, StringComparison.OrdinalIgnoreCase))
                .ToList();
        }
    }

    private void UpdateSelectionSummary()
    {
        int selected = _allItems.Count(t => t.IsSelected);
        SelectionSummaryText.Text = $"{selected} / {_allItems.Count} başlık seçili";
        ConfirmButton.IsEnabled = selected > 0;
        ConfirmButtonText.Text = selected > 0 ? $"Sıraya Ekle ({selected})" : "Sıraya Ekle";
    }

    private void FilterTextBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        FilterPlaceholder.Visibility = string.IsNullOrEmpty(FilterTextBox.Text) ? Visibility.Visible : Visibility.Collapsed;
        ApplyFilter();
    }

    private void ItemCheck_Changed(object sender, RoutedEventArgs e)
    {
        UpdateSelectionSummary();
    }

    private void SelectAll_Click(object sender, RoutedEventArgs e)
    {
        foreach (SourceTitleItem item in GetVisibleItems())
            item.IsSelected = true;
        UpdateSelectionSummary();
    }

    private void SelectNone_Click(object sender, RoutedEventArgs e)
    {
        foreach (SourceTitleItem item in GetVisibleItems())
            item.IsSelected = false;
        UpdateSelectionSummary();
    }

    private void InvertSelection_Click(object sender, RoutedEventArgs e)
    {
        foreach (SourceTitleItem item in GetVisibleItems())
            item.IsSelected = !item.IsSelected;
        UpdateSelectionSummary();
    }

    private IEnumerable<SourceTitleItem> GetVisibleItems()
    {
        return TitlesItemsControl.ItemsSource as IEnumerable<SourceTitleItem> ?? _allItems;
    }

    private void Confirm_Click(object sender, RoutedEventArgs e)
    {
        SelectedTitles = _allItems.Where(t => t.IsSelected).ToList();
        DialogResult = true;
        Close();
    }

    private void Cancel_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            Cancel_Click(sender, e);
            e.Handled = true;
        }
    }
}
