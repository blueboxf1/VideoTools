using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using VideoTools.Core;
using VideoTools.Models;
using Wpf.Ui.Controls;

namespace VideoTools.Views;

public partial class CropOverlayWindow : FluentWindow
{
    private readonly string _inputFilePath;
    private readonly double _positionSeconds;
    private readonly VideoTransformOptions _preCropTransform;
    private readonly CropRegion? _initialCrop;
    private readonly CancellationTokenSource _loadCts = new();

    private bool _isUpdatingNumericBoxes;
    private bool _frameLoaded;

    public CropRegion? ResultCrop { get; private set; }

    public CropOverlayWindow(
        string inputFilePath,
        double positionSeconds,
        VideoTransformOptions preCropTransform,
        CropRegion? initialCrop)
    {
        InitializeComponent();

        _inputFilePath = inputFilePath;
        _positionSeconds = positionSeconds;
        _preCropTransform = preCropTransform.Clone();
        _initialCrop = initialCrop;

        Closed += (_, _) =>
        {
            _loadCts.Cancel();
            _loadCts.Dispose();
        };
    }

    private async void Window_Loaded(object sender, RoutedEventArgs e)
    {
        try
        {
            FrameGrabResult result = await MediaToolsService.CaptureFrameAsync(
                _inputFilePath,
                _positionSeconds,
                _preCropTransform,
                _loadCts.Token);

            if (!result.Success || result.Image is null)
            {
                LoadingStatusText.Text = "Video karesi yakalanamadı";
                LoadingSubText.Text = result.ErrorMessage ?? "FFmpeg karesi alınamadı.";
                return;
            }

            _frameLoaded = true;
            LoadingOverlay.Visibility = Visibility.Collapsed;
            ApplyCropButton.IsEnabled = true;

            SourceDimsText.Text = $"Kare: {result.PixelWidth}×{result.PixelHeight}";
            CropCanvas.SetFrame(result.Image, result.PixelWidth, result.PixelHeight, _initialCrop);
        }
        catch (OperationCanceledException)
        {
            // Window closed before frame grab completed
        }
    }

    private void CropCanvas_CropChanged(object? sender, CropRegion crop)
    {
        _isUpdatingNumericBoxes = true;
        CropXBox.Text = crop.X.ToString(CultureInfo.InvariantCulture);
        CropYBox.Text = crop.Y.ToString(CultureInfo.InvariantCulture);
        CropWBox.Text = crop.Width.ToString(CultureInfo.InvariantCulture);
        CropHBox.Text = crop.Height.ToString(CultureInfo.InvariantCulture);
        _isUpdatingNumericBoxes = false;
    }

    private void NumericCropBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_isUpdatingNumericBoxes || !_frameLoaded)
            return;

        if (!int.TryParse(CropXBox.Text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int x) ||
            !int.TryParse(CropYBox.Text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int y) ||
            !int.TryParse(CropWBox.Text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int w) ||
            !int.TryParse(CropHBox.Text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int h))
        {
            return;
        }

        if (w < 16 || h < 16)
            return;

        CropCanvas.SetCropRegion(new CropRegion(x, y, w, h), raiseEvent: false);
    }

    private void AspectRatio_Checked(object sender, RoutedEventArgs e)
    {
        if (!_frameLoaded || sender is not RadioButton { Tag: string tag })
            return;

        double? ratio = tag switch
        {
            "16:9" => 16.0 / 9.0,
            "9:16" => 9.0 / 16.0,
            "4:3" => 4.0 / 3.0,
            "1:1" => 1.0,
            "21:9" => 21.0 / 9.0,
            "Original" when CropCanvas.FrameHeight > 0 => (double)CropCanvas.FrameWidth / CropCanvas.FrameHeight,
            _ => null
        };

        CropCanvas.SetAspectRatioLock(ratio);
    }

    private void ResetCrop_Click(object sender, RoutedEventArgs e)
    {
        if (!_frameLoaded)
            return;

        AspectFreeRadio.IsChecked = true;
        CropCanvas.ResetToFullFrame();
    }

    private void Apply_Click(object sender, RoutedEventArgs e)
    {
        if (!_frameLoaded)
            return;

        CropRegion crop = CropCanvas.CurrentCrop.NormalizeForFrame(CropCanvas.FrameWidth, CropCanvas.FrameHeight);
        ResultCrop = crop.IsFullFrame(CropCanvas.FrameWidth, CropCanvas.FrameHeight) ? null : crop;
        DialogResult = true;
    }

    private void Cancel_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
    }

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            DialogResult = false;
            e.Handled = true;
        }
        else if (e.Key == Key.Enter && _frameLoaded && Keyboard.FocusedElement is not System.Windows.Controls.TextBox)
        {
            Apply_Click(sender, e);
            e.Handled = true;
        }
    }
}
