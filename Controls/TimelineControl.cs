using System.Globalization;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;

namespace VideoTools.Controls;

public sealed class TimelineSegment
{
    public Guid Id { get; } = Guid.NewGuid();
    public double StartSeconds { get; set; }
    public double EndSeconds { get; set; }

    public double DurationSeconds => Math.Max(0, EndSeconds - StartSeconds);

    public TimelineSegment(double startSeconds, double endSeconds)
    {
        StartSeconds = Math.Min(startSeconds, endSeconds);
        EndSeconds = Math.Max(startSeconds, endSeconds);
    }
}

public sealed class TimelineControl : FrameworkElement
{
    private const double RulerHeight = 24.0;
    private const double ScrollbarHeight = 6.0;
    private const double HandleHitRadius = 8.0;
    private const double MinSegmentDuration = 0.05;
    private const double MinZoom = 1.0;
    private const double MaxZoom = 40.0;

    private static readonly Brush BgBrush = Freeze(new SolidColorBrush(Color.FromRgb(0x0F, 0x0F, 0x12)));
    private static readonly Brush RulerBgBrush = Freeze(new SolidColorBrush(Color.FromRgb(0x18, 0x18, 0x1C)));
    private static readonly Brush BorderBrush = Freeze(new SolidColorBrush(Color.FromRgb(0x27, 0x27, 0x2E)));
    private static readonly Brush TickBrush = Freeze(new SolidColorBrush(Color.FromRgb(0x52, 0x52, 0x5B)));
    private static readonly Brush LabelBrush = Freeze(new SolidColorBrush(Color.FromRgb(0xA1, 0xA1, 0xAA)));
    private static readonly Brush WaveformBrush = Freeze(new SolidColorBrush(Color.FromArgb(0x66, 0x3B, 0x82, 0xF6)));
    private static readonly Brush WaveformActiveBrush = Freeze(new SolidColorBrush(Color.FromArgb(0xB8, 0x3B, 0x82, 0xF6)));
    private static readonly Brush CenterLineBrush = Freeze(new SolidColorBrush(Color.FromArgb(0x33, 0xA1, 0xA1, 0xAA)));
    private static readonly Brush KeyframeBrush = Freeze(new SolidColorBrush(Color.FromRgb(0x10, 0xB9, 0x81)));
    private static readonly Brush SegmentSelectedFill = Freeze(new SolidColorBrush(Color.FromArgb(0x30, 0xF5, 0x9E, 0x0B)));
    private static readonly Brush SegmentSelectedBorder = Freeze(new SolidColorBrush(Color.FromRgb(0xF5, 0x9E, 0x0B)));
    private static readonly Brush SegmentFill = Freeze(new SolidColorBrush(Color.FromArgb(0x24, 0x10, 0xB9, 0x81)));
    private static readonly Brush SegmentBorder = Freeze(new SolidColorBrush(Color.FromRgb(0x10, 0xB9, 0x81)));
    private static readonly Brush SegmentTagBg = Freeze(new SolidColorBrush(Color.FromArgb(0xDD, 0x18, 0x18, 0x1C)));
    private static readonly Brush PlayheadBrush = Freeze(new SolidColorBrush(Color.FromRgb(0xF4, 0xF4, 0xF5)));
    private static readonly Brush PlayheadCapBrush = Freeze(new SolidColorBrush(Color.FromRgb(0x3B, 0x82, 0xF6)));
    private static readonly Brush ScrollTrackBrush = Freeze(new SolidColorBrush(Color.FromRgb(0x18, 0x18, 0x1C)));
    private static readonly Brush ScrollThumbBrush = Freeze(new SolidColorBrush(Color.FromRgb(0x3F, 0x3F, 0x4A)));

    private static readonly Pen BorderPen = Freeze(new Pen(BorderBrush, 1.0));
    private static readonly Pen TickPen = Freeze(new Pen(TickBrush, 1.0));
    private static readonly Pen CenterLinePen = Freeze(new Pen(CenterLineBrush, 1.0));
    private static readonly Pen KeyframePen = Freeze(new Pen(KeyframeBrush, 1.25));
    private static readonly Pen PlayheadPen = Freeze(new Pen(PlayheadBrush, 1.5));
    private static readonly Pen SelectedSegmentPen = Freeze(new Pen(SegmentSelectedBorder, 1.5));
    private static readonly Pen SegmentPen = Freeze(new Pen(SegmentBorder, 1.25));

    private static readonly Typeface MonoTypeface = new(
        new FontFamily("Cascadia Mono, Consolas, Courier New"),
        FontStyles.Normal,
        FontWeights.Normal,
        FontStretches.Normal);

    private static readonly Typeface MonoBoldTypeface = new(
        new FontFamily("Cascadia Mono, Consolas, Courier New"),
        FontStyles.Normal,
        FontWeights.SemiBold,
        FontStretches.Normal);

    private enum DragMode
    {
        None,
        ScrubPlayhead,
        ResizeStart,
        ResizeEnd,
        PanViewport
    }

    private readonly List<TimelineSegment> _segments = [];
    private IReadOnlyList<double> _keyframes = [];
    private float[] _waveformPeaks = [];

    private double _duration;
    private double _currentPosition;
    private double _zoomLevel = 1.0;
    private double _viewportStartSeconds;
    private TimelineSegment? _selectedSegment;

    private DragMode _dragMode = DragMode.None;
    private TimelineSegment? _dragSegment;
    private double _panAnchorX;
    private double _panAnchorStartSeconds;

    public bool SnapToKeyframes { get; set; } = true;

    public double Duration
    {
        get => _duration;
        set
        {
            double clamped = Math.Max(0, value);
            if (Math.Abs(_duration - clamped) < 0.0001) return;
            _duration = clamped;
            ClampViewport();
            InvalidateVisual();
        }
    }

    public double CurrentPosition
    {
        get => _currentPosition;
        set
        {
            double clamped = _duration > 0 ? Math.Clamp(value, 0, _duration) : Math.Max(0, value);
            if (Math.Abs(_currentPosition - clamped) < 0.001) return;
            _currentPosition = clamped;

            if (_zoomLevel > 1.0 && _dragMode == DragMode.None)
            {
                double visibleSpan = VisibleDuration;
                if (_currentPosition < _viewportStartSeconds || _currentPosition > _viewportStartSeconds + visibleSpan)
                {
                    _viewportStartSeconds = Math.Clamp(_currentPosition - visibleSpan * 0.15, 0, Math.Max(0, _duration - visibleSpan));
                }
            }

            InvalidateVisual();
        }
    }

    public double ZoomLevel => _zoomLevel;

    public IReadOnlyList<TimelineSegment> Segments => _segments;

    public TimelineSegment? SelectedSegment => _selectedSegment;

    private double VisibleDuration => _duration > 0 ? _duration / _zoomLevel : 0;

    public event EventHandler<double>? SeekRequested;
    public event EventHandler? SegmentsChanged;
    public event EventHandler<TimelineSegment?>? SelectedSegmentChanged;
    public event EventHandler<double>? ZoomChanged;

    public TimelineControl()
    {
        ClipToBounds = true;
        Focusable = true;
    }

    public void Reset(double duration = 0)
    {
        _duration = Math.Max(0, duration);
        _currentPosition = 0;
        _zoomLevel = 1.0;
        _viewportStartSeconds = 0;
        _keyframes = [];
        _waveformPeaks = [];
        _segments.Clear();
        _selectedSegment = null;

        InvalidateVisual();
        ZoomChanged?.Invoke(this, _zoomLevel);
        SelectedSegmentChanged?.Invoke(this, null);
        SegmentsChanged?.Invoke(this, EventArgs.Empty);
    }

    public void SetKeyframes(IReadOnlyList<double> keyframes)
    {
        _keyframes = keyframes ?? [];
        InvalidateVisual();
    }

    public void SetWaveformPeaks(float[] peaks)
    {
        _waveformPeaks = peaks ?? [];
        InvalidateVisual();
    }

    public void SelectSegment(TimelineSegment? segment)
    {
        if (segment is not null && !_segments.Contains(segment))
            return;

        if (_selectedSegment == segment)
            return;

        _selectedSegment = segment;
        InvalidateVisual();
        SelectedSegmentChanged?.Invoke(this, _selectedSegment);
    }

    public void SetInPoint(double seconds)
    {
        if (_duration <= 0) return;
        double target = ApplyKeyframeSnap(Math.Clamp(seconds, 0, _duration));

        if (_selectedSegment is null)
        {
            double end = Math.Min(_duration, Math.Max(target + MinSegmentDuration, _duration));
            var seg = new TimelineSegment(target, end);
            _segments.Add(seg);
            _selectedSegment = seg;
            SelectedSegmentChanged?.Invoke(this, seg);
        }
        else
        {
            if (target >= _selectedSegment.EndSeconds - MinSegmentDuration)
            {
                _selectedSegment.StartSeconds = target;
                _selectedSegment.EndSeconds = Math.Min(_duration, target + Math.Max(1.0, _duration * 0.1));
            }
            else
            {
                _selectedSegment.StartSeconds = target;
            }
        }

        SortSegments();
        InvalidateVisual();
        SegmentsChanged?.Invoke(this, EventArgs.Empty);
    }

    public void SetOutPoint(double seconds)
    {
        if (_duration <= 0) return;
        double target = ApplyKeyframeSnap(Math.Clamp(seconds, 0, _duration));

        if (_selectedSegment is null)
        {
            double start = Math.Max(0, Math.Min(target - MinSegmentDuration, 0));
            var seg = new TimelineSegment(start, Math.Max(target, MinSegmentDuration));
            _segments.Add(seg);
            _selectedSegment = seg;
            SelectedSegmentChanged?.Invoke(this, seg);
        }
        else
        {
            if (target <= _selectedSegment.StartSeconds + MinSegmentDuration)
            {
                _selectedSegment.EndSeconds = Math.Max(target, MinSegmentDuration);
                _selectedSegment.StartSeconds = Math.Max(0, target - Math.Max(1.0, _duration * 0.1));
            }
            else
            {
                _selectedSegment.EndSeconds = target;
            }
        }

        SortSegments();
        InvalidateVisual();
        SegmentsChanged?.Invoke(this, EventArgs.Empty);
    }

    public TimelineSegment? AddSegmentAtPlayhead()
    {
        if (_duration <= 0) return null;

        double defaultSpan = Math.Clamp(_duration * 0.15, 2.0, Math.Min(30.0, _duration));
        double start = ApplyKeyframeSnap(Math.Clamp(_currentPosition, 0, Math.Max(0, _duration - MinSegmentDuration)));
        double end = ApplyKeyframeSnap(Math.Min(_duration, start + defaultSpan));

        if (end - start < MinSegmentDuration)
        {
            start = Math.Max(0, _duration - defaultSpan);
            end = _duration;
        }

        var seg = new TimelineSegment(start, end);
        _segments.Add(seg);
        _selectedSegment = seg;
        SortSegments();
        InvalidateVisual();

        SelectedSegmentChanged?.Invoke(this, seg);
        SegmentsChanged?.Invoke(this, EventArgs.Empty);
        return seg;
    }

    public void RemoveSelectedSegment()
    {
        if (_selectedSegment is null) return;

        int idx = _segments.IndexOf(_selectedSegment);
        if (idx >= 0)
            _segments.RemoveAt(idx);

        _selectedSegment = _segments.Count > 0 ? _segments[Math.Min(idx, _segments.Count - 1)] : null;
        InvalidateVisual();

        SelectedSegmentChanged?.Invoke(this, _selectedSegment);
        SegmentsChanged?.Invoke(this, EventArgs.Empty);
    }

    public void ClearSegments()
    {
        if (_segments.Count == 0) return;

        _segments.Clear();
        _selectedSegment = null;
        InvalidateVisual();

        SelectedSegmentChanged?.Invoke(this, null);
        SegmentsChanged?.Invoke(this, EventArgs.Empty);
    }

    public void ZoomIn() => SetZoom(_zoomLevel * 1.35, ActualWidth * 0.5);

    public void ZoomOut() => SetZoom(_zoomLevel / 1.35, ActualWidth * 0.5);

    public void ResetZoom()
    {
        _zoomLevel = 1.0;
        _viewportStartSeconds = 0;
        InvalidateVisual();
        ZoomChanged?.Invoke(this, _zoomLevel);
    }

    public double FindNearestKeyframe(double seconds)
    {
        if (_keyframes.Count == 0) return seconds;

        int lo = 0;
        int hi = _keyframes.Count - 1;
        while (lo < hi)
        {
            int mid = (lo + hi) / 2;
            if (_keyframes[mid] < seconds)
                lo = mid + 1;
            else
                hi = mid;
        }

        double best = _keyframes[lo];
        if (lo > 0 && Math.Abs(_keyframes[lo - 1] - seconds) < Math.Abs(best - seconds))
            best = _keyframes[lo - 1];

        return best;
    }

    private double ApplyKeyframeSnap(double seconds, double? maxPixelDistance = null)
    {
        if (!SnapToKeyframes || _keyframes.Count == 0 || _duration <= 0)
            return seconds;

        double nearest = FindNearestKeyframe(seconds);
        if (maxPixelDistance.HasValue && ActualWidth > 1)
        {
            double pxDiff = Math.Abs(TimeToX(nearest) - TimeToX(seconds));
            return pxDiff <= maxPixelDistance.Value ? nearest : seconds;
        }

        return nearest;
    }

    private void SetZoom(double newZoom, double anchorX)
    {
        if (_duration <= 0 || ActualWidth <= 1) return;

        double clampedZoom = Math.Clamp(newZoom, MinZoom, MaxZoom);
        if (Math.Abs(clampedZoom - _zoomLevel) < 0.001) return;

        double anchorTime = XToTime(anchorX);
        double anchorRatio = Math.Clamp(anchorX / ActualWidth, 0, 1);

        _zoomLevel = clampedZoom;
        double newVisible = VisibleDuration;
        _viewportStartSeconds = anchorTime - anchorRatio * newVisible;
        ClampViewport();

        InvalidateVisual();
        ZoomChanged?.Invoke(this, _zoomLevel);
    }

    private void ClampViewport()
    {
        if (_duration <= 0)
        {
            _viewportStartSeconds = 0;
            return;
        }

        double maxStart = Math.Max(0, _duration - VisibleDuration);
        _viewportStartSeconds = Math.Clamp(_viewportStartSeconds, 0, maxStart);
    }

    private double TimeToX(double seconds)
    {
        double visible = VisibleDuration;
        if (visible <= 0 || ActualWidth <= 0) return 0;
        return ((seconds - _viewportStartSeconds) / visible) * ActualWidth;
    }

    private double XToTime(double x)
    {
        double visible = VisibleDuration;
        if (visible <= 0 || ActualWidth <= 0) return 0;
        return Math.Clamp(_viewportStartSeconds + (x / ActualWidth) * visible, 0, _duration);
    }

    private void SortSegments()
    {
        _segments.Sort((a, b) => a.StartSeconds.CompareTo(b.StartSeconds));
    }

    protected override void OnRender(DrawingContext dc)
    {
        double w = ActualWidth;
        double h = ActualHeight;
        if (w <= 2 || h <= 2) return;

        double dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;

        // Background
        dc.DrawRectangle(BgBrush, null, new Rect(0, 0, w, h));

        // Ruler bar
        dc.DrawRectangle(RulerBgBrush, null, new Rect(0, 0, w, RulerHeight));
        dc.DrawLine(BorderPen, new Point(0, RulerHeight), new Point(w, RulerHeight));

        double trackTop = RulerHeight;
        double trackBottom = h - (_zoomLevel > 1.01 ? ScrollbarHeight + 2 : 0);
        double trackHeight = Math.Max(10, trackBottom - trackTop);

        if (_duration <= 0)
        {
            var emptyText = new FormattedText(
                "Zaman çizelgesi için bir video dosyası yükleyin",
                CultureInfo.CurrentUICulture,
                FlowDirection.LeftToRight,
                MonoTypeface,
                11,
                TickBrush,
                dpi);
            dc.DrawText(emptyText, new Point((w - emptyText.Width) / 2, trackTop + (trackHeight - emptyText.Height) / 2));
            return;
        }

        DrawRulerTicks(dc, w, dpi);
        DrawWaveform(dc, w, trackTop, trackHeight);
        DrawKeyframes(dc, w, trackTop);
        DrawSegments(dc, w, trackTop, trackHeight, dpi);
        DrawPlayhead(dc, w, h);

        if (_zoomLevel > 1.01)
        {
            DrawZoomScrollbar(dc, w, h);
        }
    }

    private void DrawRulerTicks(DrawingContext dc, double width, double dpi)
    {
        double visible = VisibleDuration;
        if (visible <= 0) return;

        double step = ChooseRulerStep(visible, width);
        double minorStep = step / 5.0;

        double firstMinor = Math.Floor(_viewportStartSeconds / minorStep) * minorStep;
        double endTime = _viewportStartSeconds + visible;

        for (double t = firstMinor; t <= endTime + minorStep; t += minorStep)
        {
            if (t < 0 || t > _duration) continue;
            double x = TimeToX(t);
            if (x < -1 || x > width + 1) continue;

            bool isMajor = Math.Abs(t - Math.Round(t / step) * step) < minorStep * 0.15;
            double tickTop = isMajor ? 12 : 18;
            dc.DrawLine(TickPen, new Point(x, tickTop), new Point(x, RulerHeight));

            if (isMajor)
            {
                string label = FormatRulerLabel(t, step);
                var ft = new FormattedText(
                    label,
                    CultureInfo.InvariantCulture,
                    FlowDirection.LeftToRight,
                    MonoTypeface,
                    9.5,
                    LabelBrush,
                    dpi);

                double textX = Math.Clamp(x + 3, 2, Math.Max(2, width - ft.Width - 2));
                dc.DrawText(ft, new Point(textX, 2));
            }
        }
    }

    private void DrawWaveform(DrawingContext dc, double width, double trackTop, double trackHeight)
    {
        double centerY = trackTop + trackHeight * 0.5;
        dc.DrawLine(CenterLinePen, new Point(0, centerY), new Point(width, centerY));

        if (_waveformPeaks.Length == 0 || _duration <= 0)
            return;

        double maxAmp = Math.Max(4, trackHeight * 0.42);
        int barCount = Math.Min(_waveformPeaks.Length, Math.Max(40, (int)(width / 2.5)));
        double barWidth = width / barCount;
        double visible = VisibleDuration;

        for (int i = 0; i < barCount; i++)
        {
            double t = _viewportStartSeconds + ((i + 0.5) / barCount) * visible;
            if (t < 0 || t > _duration) continue;

            int peakIdx = Math.Clamp((int)((t / _duration) * (_waveformPeaks.Length - 1)), 0, _waveformPeaks.Length - 1);
            float peak = _waveformPeaks[peakIdx];
            double halfH = Math.Max(1.0, peak * maxAmp);

            bool insideSegment = IsInsideAnySegment(t);
            Brush brush = insideSegment ? WaveformActiveBrush : WaveformBrush;

            double x = i * barWidth;
            dc.DrawRectangle(brush, null, new Rect(x, centerY - halfH, Math.Max(1.0, barWidth - 0.8), halfH * 2));
        }
    }

    private void DrawKeyframes(DrawingContext dc, double width, double trackTop)
    {
        if (_keyframes.Count == 0) return;

        double visible = VisibleDuration;
        double endTime = _viewportStartSeconds + visible;

        // Avoid clutter when thousands of keyframes are densely packed
        double minPxSpacing = 4.0;
        double lastX = -100;

        foreach (double kf in _keyframes)
        {
            if (kf < _viewportStartSeconds) continue;
            if (kf > endTime) break;

            double x = TimeToX(kf);
            if (x - lastX < minPxSpacing) continue;
            lastX = x;

            dc.DrawLine(KeyframePen, new Point(x, trackTop), new Point(x, trackTop + 7));
        }
    }

    private void DrawSegments(DrawingContext dc, double width, double trackTop, double trackHeight, double dpi)
    {
        for (int i = 0; i < _segments.Count; i++)
        {
            TimelineSegment seg = _segments[i];
            double x1 = TimeToX(seg.StartSeconds);
            double x2 = TimeToX(seg.EndSeconds);

            if (x2 < 0 || x1 > width) continue;

            double clampedX1 = Math.Max(0, x1);
            double clampedX2 = Math.Min(width, x2);
            double rectW = Math.Max(2, clampedX2 - clampedX1);
            var rect = new Rect(clampedX1, trackTop + 2, rectW, Math.Max(6, trackHeight - 4));

            bool isSelected = seg == _selectedSegment;
            Brush fill = isSelected ? SegmentSelectedFill : SegmentFill;
            Pen pen = isSelected ? SelectedSegmentPen : SegmentPen;
            Brush handleBrush = isSelected ? SegmentSelectedBorder : SegmentBorder;

            dc.DrawRoundedRectangle(fill, pen, rect, 4, 4);

            // Left & Right trim handles
            if (x1 >= -4 && x1 <= width + 4)
            {
                dc.DrawRoundedRectangle(handleBrush, null, new Rect(x1 - 2.5, rect.Top + 6, 5, Math.Max(10, rect.Height - 12)), 2, 2);
            }

            if (x2 >= -4 && x2 <= width + 4)
            {
                dc.DrawRoundedRectangle(handleBrush, null, new Rect(x2 - 2.5, rect.Top + 6, 5, Math.Max(10, rect.Height - 12)), 2, 2);
            }

            // Segment pill tag (#1 • 00:12.4)
            if (rectW >= 36)
            {
                string tagText = rectW >= 98
                    ? $"#{i + 1} • {FormatShortDuration(seg.DurationSeconds)}"
                    : $"#{i + 1}";

                var ft = new FormattedText(
                    tagText,
                    CultureInfo.InvariantCulture,
                    FlowDirection.LeftToRight,
                    MonoBoldTypeface,
                    9.5,
                    handleBrush,
                    dpi);

                double pillW = ft.Width + 10;
                double pillH = ft.Height + 4;
                if (pillW <= rectW - 8)
                {
                    var pillRect = new Rect(clampedX1 + 6, rect.Top + 6, pillW, pillH);
                    dc.DrawRoundedRectangle(SegmentTagBg, null, pillRect, 3, 3);
                    dc.DrawText(ft, new Point(pillRect.Left + 5, pillRect.Top + 2));
                }
            }
        }
    }

    private void DrawPlayhead(DrawingContext dc, double width, double height)
    {
        double x = TimeToX(_currentPosition);
        if (x < -8 || x > width + 8) return;

        dc.DrawLine(PlayheadPen, new Point(x, 0), new Point(x, height));

        var cap = new StreamGeometry();
        using (StreamGeometryContext ctx = cap.Open())
        {
            ctx.BeginFigure(new Point(x - 6, 0), true, true);
            ctx.LineTo(new Point(x + 6, 0), true, false);
            ctx.LineTo(new Point(x + 6, 7), true, false);
            ctx.LineTo(new Point(x, 13), true, false);
            ctx.LineTo(new Point(x - 6, 7), true, false);
        }
        cap.Freeze();

        dc.DrawGeometry(PlayheadCapBrush, null, cap);
    }

    private void DrawZoomScrollbar(DrawingContext dc, double width, double height)
    {
        double top = height - ScrollbarHeight;
        dc.DrawRectangle(ScrollTrackBrush, null, new Rect(0, top, width, ScrollbarHeight));

        double thumbWidth = Math.Max(24, width / _zoomLevel);
        double ratio = _duration > VisibleDuration ? _viewportStartSeconds / (_duration - VisibleDuration) : 0;
        double thumbLeft = ratio * (width - thumbWidth);

        dc.DrawRoundedRectangle(ScrollThumbBrush, null, new Rect(thumbLeft, top + 1, thumbWidth, ScrollbarHeight - 2), 2, 2);
    }

    protected override void OnMouseWheel(MouseWheelEventArgs e)
    {
        if (_duration <= 0) return;

        Point pos = e.GetPosition(this);
        if ((Keyboard.Modifiers & ModifierKeys.Shift) != 0 && _zoomLevel > 1.0)
        {
            double panDelta = VisibleDuration * 0.15 * (e.Delta > 0 ? -1 : 1);
            _viewportStartSeconds += panDelta;
            ClampViewport();
            InvalidateVisual();
        }
        else
        {
            double factor = e.Delta > 0 ? 1.25 : 0.8;
            SetZoom(_zoomLevel * factor, pos.X);
        }

        e.Handled = true;
    }

    protected override void OnMouseDown(MouseButtonEventArgs e)
    {
        if (_duration <= 0) return;

        Focus();
        Point pos = e.GetPosition(this);

        if (e.ChangedButton == MouseButton.Middle && _zoomLevel > 1.0)
        {
            _dragMode = DragMode.PanViewport;
            _panAnchorX = pos.X;
            _panAnchorStartSeconds = _viewportStartSeconds;
            CaptureMouse();
            e.Handled = true;
            return;
        }

        if (e.ChangedButton != MouseButton.Left) return;

        // Clicking on ruler always scrubs playhead
        if (pos.Y <= RulerHeight)
        {
            StartScrub(pos.X);
            e.Handled = true;
            return;
        }

        // Check segment handles first (selected segment prioritized)
        if (TryHitTestHandle(pos.X, out TimelineSegment? handleSeg, out DragMode handleMode))
        {
            _dragMode = handleMode;
            _dragSegment = handleSeg;
            SelectSegment(handleSeg);
            CaptureMouse();
            e.Handled = true;
            return;
        }

        // Check if user clicked inside a segment body to select it + scrub
        TimelineSegment? clickedSeg = HitTestSegmentBody(pos.X);
        if (clickedSeg is not null)
        {
            SelectSegment(clickedSeg);
        }

        StartScrub(pos.X);
        e.Handled = true;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        if (_duration <= 0) return;

        Point pos = e.GetPosition(this);

        if (_dragMode == DragMode.None)
        {
            bool overHandle = pos.Y > RulerHeight && TryHitTestHandle(pos.X, out _, out _);
            Cursor = overHandle ? Cursors.SizeWE : Cursors.Arrow;
            return;
        }

        switch (_dragMode)
        {
            case DragMode.PanViewport:
                double dx = pos.X - _panAnchorX;
                double deltaSeconds = -(dx / Math.Max(1, ActualWidth)) * VisibleDuration;
                _viewportStartSeconds = _panAnchorStartSeconds + deltaSeconds;
                ClampViewport();
                InvalidateVisual();
                break;

            case DragMode.ScrubPlayhead:
                double scrubTime = XToTime(pos.X);
                _currentPosition = scrubTime;
                InvalidateVisual();
                SeekRequested?.Invoke(this, scrubTime);
                break;

            case DragMode.ResizeStart when _dragSegment is not null:
                double newStart = ApplyKeyframeSnap(XToTime(pos.X), maxPixelDistance: 8.0);
                _dragSegment.StartSeconds = Math.Clamp(newStart, 0, _dragSegment.EndSeconds - MinSegmentDuration);
                _currentPosition = _dragSegment.StartSeconds;
                InvalidateVisual();
                SeekRequested?.Invoke(this, _dragSegment.StartSeconds);
                SegmentsChanged?.Invoke(this, EventArgs.Empty);
                break;

            case DragMode.ResizeEnd when _dragSegment is not null:
                double newEnd = ApplyKeyframeSnap(XToTime(pos.X), maxPixelDistance: 8.0);
                _dragSegment.EndSeconds = Math.Clamp(newEnd, _dragSegment.StartSeconds + MinSegmentDuration, _duration);
                _currentPosition = _dragSegment.EndSeconds;
                InvalidateVisual();
                SeekRequested?.Invoke(this, _dragSegment.EndSeconds);
                SegmentsChanged?.Invoke(this, EventArgs.Empty);
                break;
        }
    }

    protected override void OnMouseUp(MouseButtonEventArgs e)
    {
        if (_dragMode == DragMode.None) return;

        if (_dragMode is DragMode.ResizeStart or DragMode.ResizeEnd)
        {
            SortSegments();
            SegmentsChanged?.Invoke(this, EventArgs.Empty);
        }

        _dragMode = DragMode.None;
        _dragSegment = null;
        ReleaseMouseCapture();
        InvalidateVisual();
    }

    private void StartScrub(double x)
    {
        _dragMode = DragMode.ScrubPlayhead;
        CaptureMouse();
        double targetTime = XToTime(x);
        _currentPosition = targetTime;
        InvalidateVisual();
        SeekRequested?.Invoke(this, targetTime);
    }

    private bool TryHitTestHandle(double x, out TimelineSegment? segment, out DragMode mode)
    {
        // Check selected segment first so overlapping handles favor active selection
        IEnumerable<TimelineSegment> ordered = _selectedSegment is not null
            ? new[] { _selectedSegment }.Concat(_segments.Where(s => s != _selectedSegment))
            : _segments;

        foreach (TimelineSegment seg in ordered)
        {
            double xStart = TimeToX(seg.StartSeconds);
            double xEnd = TimeToX(seg.EndSeconds);

            if (Math.Abs(x - xStart) <= HandleHitRadius)
            {
                segment = seg;
                mode = DragMode.ResizeStart;
                return true;
            }

            if (Math.Abs(x - xEnd) <= HandleHitRadius)
            {
                segment = seg;
                mode = DragMode.ResizeEnd;
                return true;
            }
        }

        segment = null;
        mode = DragMode.None;
        return false;
    }

    private TimelineSegment? HitTestSegmentBody(double x)
    {
        double time = XToTime(x);
        return _segments.FirstOrDefault(s => time >= s.StartSeconds && time <= s.EndSeconds);
    }

    private bool IsInsideAnySegment(double time)
    {
        for (int i = 0; i < _segments.Count; i++)
        {
            if (time >= _segments[i].StartSeconds && time <= _segments[i].EndSeconds)
                return true;
        }
        return false;
    }

    private static double ChooseRulerStep(double visibleSeconds, double width)
    {
        double targetTickCount = Math.Max(4, width / 95.0);
        double rawStep = visibleSeconds / targetTickCount;

        double[] candidates = [0.5, 1, 2, 5, 10, 15, 30, 60, 120, 300, 600, 1200, 1800, 3600];
        foreach (double c in candidates)
        {
            if (c >= rawStep) return c;
        }

        return 3600;
    }

    private static string FormatRulerLabel(double seconds, double step)
    {
        TimeSpan ts = TimeSpan.FromSeconds(Math.Max(0, seconds));
        if (step < 1.0)
            return $"{(int)ts.TotalMinutes:00}:{ts.Seconds:00}.{ts.Milliseconds / 100}";
        if (ts.TotalHours >= 1)
            return $"{(int)ts.TotalHours:00}:{ts.Minutes:00}:{ts.Seconds:00}";
        return $"{ts.Minutes:00}:{ts.Seconds:00}";
    }

    private static string FormatShortDuration(double seconds)
    {
        TimeSpan ts = TimeSpan.FromSeconds(Math.Max(0, seconds));
        if (ts.TotalHours >= 1)
            return $"{(int)ts.TotalHours:00}:{ts.Minutes:00}:{ts.Seconds:00}";
        return $"{ts.Minutes:00}:{ts.Seconds:00}.{ts.Milliseconds / 100}";
    }

    private static T Freeze<T>(T freezable) where T : Freezable
    {
        freezable.Freeze();
        return freezable;
    }
}
