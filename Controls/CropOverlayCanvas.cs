using System.Globalization;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using VideoTools.Models;

namespace VideoTools.Controls;

public sealed class CropOverlayCanvas : FrameworkElement
{
    private enum DragMode
    {
        None,
        Move,
        NewSelection,
        ResizeNW,
        ResizeN,
        ResizeNE,
        ResizeE,
        ResizeSE,
        ResizeS,
        ResizeSW,
        ResizeW
    }

    private const double ViewportPadding = 18.0;
    private const double HandleHitRadius = 11.0;
    private const double CornerHandleSize = 9.0;
    private const double EdgeHandleLength = 22.0;
    private const double EdgeHandleThickness = 5.0;

    private static readonly Brush ScrimBrush = Freeze(new SolidColorBrush(Color.FromArgb(168, 0, 0, 0)));
    private static readonly Brush FrameBgBrush = Freeze(new SolidColorBrush(Color.FromRgb(8, 8, 10)));
    private static readonly Brush AccentBrush = Freeze(new SolidColorBrush(Color.FromRgb(59, 130, 246)));
    private static readonly Brush HandleFillBrush = Freeze(new SolidColorBrush(Color.FromRgb(244, 244, 245)));
    private static readonly Brush BadgeBgBrush = Freeze(new SolidColorBrush(Color.FromArgb(220, 15, 15, 18)));
    private static readonly Pen CropBorderPen = Freeze(new Pen(AccentBrush, 2.0));
    private static readonly Pen InnerHighlightPen = Freeze(new Pen(new SolidColorBrush(Color.FromArgb(110, 255, 255, 255)), 1.0));
    private static readonly Pen GridPen = Freeze(new Pen(new SolidColorBrush(Color.FromArgb(95, 255, 255, 255)), 1.0));
    private static readonly Pen HandleStrokePen = Freeze(new Pen(AccentBrush, 1.5));
    private static readonly Typeface MonoTypeface = new(new FontFamily("Cascadia Mono, Consolas, Courier New"), FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal);

    private BitmapSource? _sourceImage;
    private int _frameWidth;
    private int _frameHeight;
    private Rect _imageRect;
    private CropRegion _crop = new(0, 0, 0, 0);
    private double? _lockedAspectRatio;

    private DragMode _dragMode = DragMode.None;
    private Point _dragStartMouse;
    private CropRegion _dragStartCrop = new(0, 0, 0, 0);
    private Point _newSelectionAnchorPx;

    public event EventHandler<CropRegion>? CropChanged;

    public int FrameWidth => _frameWidth;
    public int FrameHeight => _frameHeight;
    public CropRegion CurrentCrop => _crop;
    public double? LockedAspectRatio => _lockedAspectRatio;

    public CropOverlayCanvas()
    {
        ClipToBounds = true;
        Focusable = true;
    }

    public void SetFrame(BitmapSource image, int pixelWidth, int pixelHeight, CropRegion? initialCrop = null)
    {
        _sourceImage = image;
        _frameWidth = Math.Max(2, pixelWidth);
        _frameHeight = Math.Max(2, pixelHeight);

        if (initialCrop is { IsValid: true })
        {
            _crop = initialCrop.NormalizeForFrame(_frameWidth, _frameHeight);
        }
        else
        {
            _crop = new CropRegion(0, 0, _frameWidth & ~1, _frameHeight & ~1);
        }

        InvalidateVisual();
        CropChanged?.Invoke(this, _crop);
    }

    public void SetCropRegion(CropRegion region, bool raiseEvent = false)
    {
        if (_frameWidth <= 0 || _frameHeight <= 0)
            return;

        CropRegion normalized = region.NormalizeForFrame(_frameWidth, _frameHeight);
        if (normalized == _crop)
            return;

        _crop = normalized;
        InvalidateVisual();
        if (raiseEvent)
            CropChanged?.Invoke(this, _crop);
    }

    public void ResetToFullFrame()
    {
        if (_frameWidth <= 0 || _frameHeight <= 0)
            return;

        _lockedAspectRatio = null;
        _crop = new CropRegion(0, 0, _frameWidth & ~1, _frameHeight & ~1);
        InvalidateVisual();
        CropChanged?.Invoke(this, _crop);
    }

    public void SetAspectRatioLock(double? aspectRatio)
    {
        _lockedAspectRatio = aspectRatio is > 0.05 ? aspectRatio : null;

        if (_lockedAspectRatio is double ratio && _frameWidth > 0 && _frameHeight > 0)
        {
            ApplyCenteredAspectRatio(ratio);
        }
    }

    private void ApplyCenteredAspectRatio(double ratio)
    {
        int centerX = _crop.X + _crop.Width / 2;
        int centerY = _crop.Y + _crop.Height / 2;

        double targetW = _crop.Width;
        double targetH = targetW / ratio;

        if (targetH > _frameHeight)
        {
            targetH = _frameHeight;
            targetW = targetH * ratio;
        }

        if (targetW > _frameWidth)
        {
            targetW = _frameWidth;
            targetH = targetW / ratio;
        }

        int w = Math.Max(16, ((int)Math.Round(targetW)) & ~1);
        int h = Math.Max(16, ((int)Math.Round(targetH)) & ~1);
        int x = Math.Clamp(centerX - w / 2, 0, Math.Max(0, _frameWidth - w));
        int y = Math.Clamp(centerY - h / 2, 0, Math.Max(0, _frameHeight - h));

        _crop = new CropRegion(x, y, w, h).NormalizeForFrame(_frameWidth, _frameHeight);
        InvalidateVisual();
        CropChanged?.Invoke(this, _crop);
    }

    protected override void OnRender(DrawingContext dc)
    {
        base.OnRender(dc);

        double w = ActualWidth;
        double h = ActualHeight;
        if (w <= 1 || h <= 1)
            return;

        dc.DrawRectangle(FrameBgBrush, null, new Rect(0, 0, w, h));

        if (_sourceImage is null || _frameWidth <= 0 || _frameHeight <= 0)
            return;

        _imageRect = ComputeImageViewportRect(w, h);
        dc.DrawImage(_sourceImage, _imageRect);

        Rect cropScreen = CropToScreenRect(_crop);
        DrawScrimOutside(dc, _imageRect, cropScreen);
        DrawRuleOfThirds(dc, cropScreen);

        dc.DrawRectangle(null, InnerHighlightPen, new Rect(
            cropScreen.X + 1,
            cropScreen.Y + 1,
            Math.Max(0, cropScreen.Width - 2),
            Math.Max(0, cropScreen.Height - 2)));
        dc.DrawRectangle(null, CropBorderPen, cropScreen);

        DrawHandles(dc, cropScreen);
        DrawDimensionBadge(dc, cropScreen);
    }

    private Rect ComputeImageViewportRect(double viewportW, double viewportH)
    {
        double availW = Math.Max(10, viewportW - ViewportPadding * 2);
        double availH = Math.Max(10, viewportH - ViewportPadding * 2);

        double scale = Math.Min(availW / _frameWidth, availH / _frameHeight);
        double drawW = _frameWidth * scale;
        double drawH = _frameHeight * scale;
        double left = (viewportW - drawW) * 0.5;
        double top = (viewportH - drawH) * 0.5;

        return new Rect(left, top, drawW, drawH);
    }

    private Rect CropToScreenRect(CropRegion crop)
    {
        double sx = _imageRect.Width / _frameWidth;
        double sy = _imageRect.Height / _frameHeight;

        return new Rect(
            _imageRect.X + crop.X * sx,
            _imageRect.Y + crop.Y * sy,
            Math.Max(2, crop.Width * sx),
            Math.Max(2, crop.Height * sy));
    }

    private Point ScreenToFramePixel(Point screenPt)
    {
        if (_imageRect.Width <= 0 || _imageRect.Height <= 0)
            return new Point(0, 0);

        double px = (screenPt.X - _imageRect.X) / _imageRect.Width * _frameWidth;
        double py = (screenPt.Y - _imageRect.Y) / _imageRect.Height * _frameHeight;
        return new Point(Math.Clamp(px, 0, _frameWidth), Math.Clamp(py, 0, _frameHeight));
    }

    private static void DrawScrimOutside(DrawingContext dc, Rect bounds, Rect crop)
    {
        double topH = Math.Max(0, crop.Top - bounds.Top);
        if (topH > 0)
            dc.DrawRectangle(ScrimBrush, null, new Rect(bounds.Left, bounds.Top, bounds.Width, topH));

        double bottomH = Math.Max(0, bounds.Bottom - crop.Bottom);
        if (bottomH > 0)
            dc.DrawRectangle(ScrimBrush, null, new Rect(bounds.Left, crop.Bottom, bounds.Width, bottomH));

        double leftW = Math.Max(0, crop.Left - bounds.Left);
        if (leftW > 0)
            dc.DrawRectangle(ScrimBrush, null, new Rect(bounds.Left, crop.Top, leftW, crop.Height));

        double rightW = Math.Max(0, bounds.Right - crop.Right);
        if (rightW > 0)
            dc.DrawRectangle(ScrimBrush, null, new Rect(crop.Right, crop.Top, rightW, crop.Height));
    }

    private static void DrawRuleOfThirds(DrawingContext dc, Rect crop)
    {
        if (crop.Width < 36 || crop.Height < 36)
            return;

        double x1 = crop.Left + crop.Width / 3.0;
        double x2 = crop.Left + crop.Width * 2.0 / 3.0;
        double y1 = crop.Top + crop.Height / 3.0;
        double y2 = crop.Top + crop.Height * 2.0 / 3.0;

        dc.DrawLine(GridPen, new Point(x1, crop.Top), new Point(x1, crop.Bottom));
        dc.DrawLine(GridPen, new Point(x2, crop.Top), new Point(x2, crop.Bottom));
        dc.DrawLine(GridPen, new Point(crop.Left, y1), new Point(crop.Right, y1));
        dc.DrawLine(GridPen, new Point(crop.Left, y2), new Point(crop.Right, y2));
    }

    private static void DrawHandles(DrawingContext dc, Rect crop)
    {
        double halfCorner = CornerHandleSize * 0.5;
        Point[] corners =
        [
            crop.TopLeft,
            crop.TopRight,
            crop.BottomLeft,
            crop.BottomRight
        ];

        foreach (Point pt in corners)
        {
            dc.DrawRoundedRectangle(
                HandleFillBrush,
                HandleStrokePen,
                new Rect(pt.X - halfCorner, pt.Y - halfCorner, CornerHandleSize, CornerHandleSize),
                2, 2);
        }

        if (crop.Width >= 52)
        {
            double midX = crop.Left + crop.Width * 0.5;
            dc.DrawRoundedRectangle(HandleFillBrush, HandleStrokePen,
                new Rect(midX - EdgeHandleLength * 0.5, crop.Top - EdgeHandleThickness * 0.5, EdgeHandleLength, EdgeHandleThickness), 2, 2);
            dc.DrawRoundedRectangle(HandleFillBrush, HandleStrokePen,
                new Rect(midX - EdgeHandleLength * 0.5, crop.Bottom - EdgeHandleThickness * 0.5, EdgeHandleLength, EdgeHandleThickness), 2, 2);
        }

        if (crop.Height >= 52)
        {
            double midY = crop.Top + crop.Height * 0.5;
            dc.DrawRoundedRectangle(HandleFillBrush, HandleStrokePen,
                new Rect(crop.Left - EdgeHandleThickness * 0.5, midY - EdgeHandleLength * 0.5, EdgeHandleThickness, EdgeHandleLength), 2, 2);
            dc.DrawRoundedRectangle(HandleFillBrush, HandleStrokePen,
                new Rect(crop.Right - EdgeHandleThickness * 0.5, midY - EdgeHandleLength * 0.5, EdgeHandleThickness, EdgeHandleLength), 2, 2);
        }
    }

    private void DrawDimensionBadge(DrawingContext dc, Rect crop)
    {
        double dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        string text = $"{_crop.Width} × {_crop.Height}   ({_crop.X}, {_crop.Y})";
        var formatted = new FormattedText(
            text,
            CultureInfo.InvariantCulture,
            FlowDirection.LeftToRight,
            MonoTypeface,
            11,
            HandleFillBrush,
            dpi);

        double padX = 8;
        double padY = 4;
        double badgeW = formatted.Width + padX * 2;
        double badgeH = formatted.Height + padY * 2;

        double bx = Math.Clamp(crop.Left + 8, 6, Math.Max(6, ActualWidth - badgeW - 6));
        double by = crop.Top >= badgeH + 10 ? crop.Top - badgeH - 6 : crop.Top + 8;

        dc.DrawRoundedRectangle(BadgeBgBrush, HandleStrokePen, new Rect(bx, by, badgeW, badgeH), 5, 5);
        dc.DrawText(formatted, new Point(bx + padX, by + padY));
    }

    private DragMode HitTest(Point mousePos)
    {
        if (_sourceImage is null || _imageRect.Width <= 0)
            return DragMode.None;

        Rect crop = CropToScreenRect(_crop);

        if (Near(mousePos, crop.TopLeft)) return DragMode.ResizeNW;
        if (Near(mousePos, crop.TopRight)) return DragMode.ResizeNE;
        if (Near(mousePos, crop.BottomLeft)) return DragMode.ResizeSW;
        if (Near(mousePos, crop.BottomRight)) return DragMode.ResizeSE;

        double midX = crop.Left + crop.Width * 0.5;
        double midY = crop.Top + crop.Height * 0.5;

        if (Math.Abs(mousePos.Y - crop.Top) <= HandleHitRadius && mousePos.X >= crop.Left && mousePos.X <= crop.Right)
            return DragMode.ResizeN;
        if (Math.Abs(mousePos.Y - crop.Bottom) <= HandleHitRadius && mousePos.X >= crop.Left && mousePos.X <= crop.Right)
            return DragMode.ResizeS;
        if (Math.Abs(mousePos.X - crop.Left) <= HandleHitRadius && mousePos.Y >= crop.Top && mousePos.Y <= crop.Bottom)
            return DragMode.ResizeW;
        if (Math.Abs(mousePos.X - crop.Right) <= HandleHitRadius && mousePos.Y >= crop.Top && mousePos.Y <= crop.Bottom)
            return DragMode.ResizeE;

        if (crop.Contains(mousePos))
            return DragMode.Move;

        if (_imageRect.Contains(mousePos))
            return DragMode.NewSelection;

        return DragMode.None;
    }

    private static bool Near(Point a, Point b)
        => Math.Abs(a.X - b.X) <= HandleHitRadius && Math.Abs(a.Y - b.Y) <= HandleHitRadius;

    private static Cursor GetCursorForMode(DragMode mode) => mode switch
    {
        DragMode.ResizeNW or DragMode.ResizeSE => Cursors.SizeNWSE,
        DragMode.ResizeNE or DragMode.ResizeSW => Cursors.SizeNESW,
        DragMode.ResizeN or DragMode.ResizeS => Cursors.SizeNS,
        DragMode.ResizeE or DragMode.ResizeW => Cursors.SizeWE,
        DragMode.Move => Cursors.SizeAll,
        DragMode.NewSelection => Cursors.Cross,
        _ => Cursors.Arrow
    };

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonDown(e);

        if (_sourceImage is null)
            return;

        Point pos = e.GetPosition(this);
        DragMode hit = HitTest(pos);
        if (hit == DragMode.None)
            return;

        _dragMode = hit;
        _dragStartMouse = pos;
        _dragStartCrop = _crop;

        if (hit == DragMode.NewSelection)
        {
            _newSelectionAnchorPx = ScreenToFramePixel(pos);
        }

        CaptureMouse();
        e.Handled = true;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);

        Point pos = e.GetPosition(this);

        if (_dragMode == DragMode.None)
        {
            Cursor = GetCursorForMode(HitTest(pos));
            return;
        }

        if (_imageRect.Width <= 0 || _imageRect.Height <= 0)
            return;

        double dxPx = (pos.X - _dragStartMouse.X) / _imageRect.Width * _frameWidth;
        double dyPx = (pos.Y - _dragStartMouse.Y) / _imageRect.Height * _frameHeight;

        CropRegion updated = _dragMode switch
        {
            DragMode.Move => HandleMove(dxPx, dyPx),
            DragMode.NewSelection => HandleNewSelection(ScreenToFramePixel(pos)),
            _ => HandleResize(_dragMode, dxPx, dyPx)
        };

        CropRegion normalized = updated.NormalizeForFrame(_frameWidth, _frameHeight);
        if (normalized != _crop)
        {
            _crop = normalized;
            InvalidateVisual();
            CropChanged?.Invoke(this, _crop);
        }
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonUp(e);
        if (_dragMode != DragMode.None)
        {
            _dragMode = DragMode.None;
            ReleaseMouseCapture();
            Cursor = GetCursorForMode(HitTest(e.GetPosition(this)));
        }
    }

    private CropRegion HandleMove(double dxPx, double dyPx)
    {
        int x = (int)Math.Round(_dragStartCrop.X + dxPx);
        int y = (int)Math.Round(_dragStartCrop.Y + dyPx);
        x = Math.Clamp(x, 0, Math.Max(0, _frameWidth - _dragStartCrop.Width));
        y = Math.Clamp(y, 0, Math.Max(0, _frameHeight - _dragStartCrop.Height));
        return new CropRegion(x, y, _dragStartCrop.Width, _dragStartCrop.Height);
    }

    private CropRegion HandleNewSelection(Point currentPx)
    {
        double ax = _newSelectionAnchorPx.X;
        double ay = _newSelectionAnchorPx.Y;
        double dx = currentPx.X - ax;
        double dy = currentPx.Y - ay;

        if (_lockedAspectRatio is double ratio)
        {
            double absW = Math.Max(16, Math.Abs(dx));
            double absH = Math.Max(16, absW / ratio);

            if (ay + (dy >= 0 ? absH : -absH) > _frameHeight || ay + (dy >= 0 ? absH : -absH) < 0)
            {
                double maxH = dy >= 0 ? (_frameHeight - ay) : ay;
                absH = Math.Max(16, Math.Min(absH, maxH));
                absW = absH * ratio;
            }

            double x0 = dx >= 0 ? ax : ax - absW;
            double y0 = dy >= 0 ? ay : ay - absH;
            return new CropRegion((int)Math.Round(x0), (int)Math.Round(y0), (int)Math.Round(absW), (int)Math.Round(absH));
        }

        double left = Math.Min(ax, currentPx.X);
        double top = Math.Min(ay, currentPx.Y);
        double width = Math.Max(16, Math.Abs(dx));
        double height = Math.Max(16, Math.Abs(dy));
        return new CropRegion((int)Math.Round(left), (int)Math.Round(top), (int)Math.Round(width), (int)Math.Round(height));
    }

    private CropRegion HandleResize(DragMode mode, double dxPx, double dyPx)
    {
        double left = _dragStartCrop.X;
        double top = _dragStartCrop.Y;
        double right = _dragStartCrop.X + _dragStartCrop.Width;
        double bottom = _dragStartCrop.Y + _dragStartCrop.Height;

        const double minSize = 16.0;

        switch (mode)
        {
            case DragMode.ResizeW:
                left = Math.Clamp(left + dxPx, 0, right - minSize);
                break;
            case DragMode.ResizeE:
                right = Math.Clamp(right + dxPx, left + minSize, _frameWidth);
                break;
            case DragMode.ResizeN:
                top = Math.Clamp(top + dyPx, 0, bottom - minSize);
                break;
            case DragMode.ResizeS:
                bottom = Math.Clamp(bottom + dyPx, top + minSize, _frameHeight);
                break;
            case DragMode.ResizeNW:
                left = Math.Clamp(left + dxPx, 0, right - minSize);
                top = Math.Clamp(top + dyPx, 0, bottom - minSize);
                break;
            case DragMode.ResizeNE:
                right = Math.Clamp(right + dxPx, left + minSize, _frameWidth);
                top = Math.Clamp(top + dyPx, 0, bottom - minSize);
                break;
            case DragMode.ResizeSW:
                left = Math.Clamp(left + dxPx, 0, right - minSize);
                bottom = Math.Clamp(bottom + dyPx, top + minSize, _frameHeight);
                break;
            case DragMode.ResizeSE:
                right = Math.Clamp(right + dxPx, left + minSize, _frameWidth);
                bottom = Math.Clamp(bottom + dyPx, top + minSize, _frameHeight);
                break;
        }

        if (_lockedAspectRatio is double ratio)
        {
            double w = right - left;
            double h = bottom - top;

            if (mode is DragMode.ResizeN or DragMode.ResizeS)
            {
                w = h * ratio;
                double cx = (_dragStartCrop.X + _dragStartCrop.Width * 0.5);
                left = Math.Clamp(cx - w * 0.5, 0, Math.Max(0, _frameWidth - w));
                right = left + w;
                if (right > _frameWidth)
                {
                    w = _frameWidth;
                    h = w / ratio;
                    left = 0;
                    right = w;
                    if (mode == DragMode.ResizeN) top = bottom - h;
                    else bottom = top + h;
                }
            }
            else if (mode is DragMode.ResizeW or DragMode.ResizeE)
            {
                h = w / ratio;
                double cy = (_dragStartCrop.Y + _dragStartCrop.Height * 0.5);
                top = Math.Clamp(cy - h * 0.5, 0, Math.Max(0, _frameHeight - h));
                bottom = top + h;
                if (bottom > _frameHeight)
                {
                    h = _frameHeight;
                    w = h * ratio;
                    top = 0;
                    bottom = h;
                    if (mode == DragMode.ResizeW) left = right - w;
                    else right = left + w;
                }
            }
            else
            {
                h = w / ratio;
                bool anchorTop = mode is DragMode.ResizeSE or DragMode.ResizeSW;
                bool anchorLeft = mode is DragMode.ResizeNE or DragMode.ResizeSE;

                if (anchorTop)
                {
                    if (top + h > _frameHeight)
                    {
                        h = _frameHeight - top;
                        w = h * ratio;
                    }
                    bottom = top + h;
                }
                else
                {
                    if (bottom - h < 0)
                    {
                        h = bottom;
                        w = h * ratio;
                    }
                    top = bottom - h;
                }

                if (anchorLeft)
                {
                    if (left + w > _frameWidth)
                    {
                        w = _frameWidth - left;
                        h = w / ratio;
                        if (anchorTop) bottom = top + h;
                        else top = bottom - h;
                    }
                    right = left + w;
                }
                else
                {
                    if (right - w < 0)
                    {
                        w = right;
                        h = w / ratio;
                        if (anchorTop) bottom = top + h;
                        else top = bottom - h;
                    }
                    left = right - w;
                }
            }
        }

        return new CropRegion(
            (int)Math.Round(left),
            (int)Math.Round(top),
            Math.Max(16, (int)Math.Round(right - left)),
            Math.Max(16, (int)Math.Round(bottom - top)));
    }

    private static T Freeze<T>(T freezable) where T : Freezable
    {
        freezable.Freeze();
        return freezable;
    }
}
