using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Avalonia;
using Avalonia.Animation;
using Avalonia.Animation.Easings;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;

namespace NetControl.Usage
{
    /// <summary>What the chart draws. Focus arrays are null unless one device is picked out.</summary>
    public class UsageChartData
    {
        public IReadOnlyList<UsageBucket> Buckets { get; init; } = Array.Empty<UsageBucket>();
        public long[] Down { get; init; } = Array.Empty<long>();
        public long[] Up { get; init; } = Array.Empty<long>();
        public long[] FocusDown { get; init; }
        public long[] FocusUp { get; init; }
        /// <summary>Name of the device that used the most in each bucket (null when idle).</summary>
        public string[] TopDevice { get; init; } = Array.Empty<string>();
    }

    /// <summary>
    /// Mirrored bars: downloads rise above the baseline, uploads hang below it, on one scale.
    /// The chart is also the date control: drag across it to pick days, click a bar to look closer.
    /// </summary>
    public class UsageChart : Control
    {
        public static readonly IBrush DownBrush = new SolidColorBrush(Color.Parse("#2EA043")).ToImmutable();
        public static readonly IBrush UpBrush = new SolidColorBrush(Color.Parse("#388BFD")).ToImmutable();
        private static readonly IBrush ShadowBrush = new SolidColorBrush(Color.Parse("#30363D")).ToImmutable();
        private static readonly IBrush HoverBrush = new SolidColorBrush(Color.Parse("#14F0F6FC")).ToImmutable();
        private static readonly IBrush SelectBrush = new SolidColorBrush(Color.Parse("#26F0F6FC")).ToImmutable();
        private static readonly IBrush PrimaryText = new SolidColorBrush(Color.Parse("#F0F6FC")).ToImmutable();
        private static readonly IBrush SecondaryText = new SolidColorBrush(Color.Parse("#8B949E")).ToImmutable();
        private static readonly IBrush TooltipBrush = new SolidColorBrush(Color.Parse("#21262D")).ToImmutable();
        private static readonly IPen GridPen = new Pen(new SolidColorBrush(Color.Parse("#21262D"))).ToImmutable();
        private static readonly IPen BasePen = new Pen(new SolidColorBrush(Color.Parse("#484F58"))).ToImmutable();
        private static readonly IPen TooltipPen = new Pen(new SolidColorBrush(Color.Parse("#484F58"))).ToImmutable();

        private const double AxisWidth = 60, AxisHeight = 24, TopPad = 8, DragThreshold = 5;

        /// <summary>0 to 1: how far the bars have grown, animated when a new period is shown.</summary>
        public static readonly StyledProperty<double> RevealProperty =
            AvaloniaProperty.Register<UsageChart, double>(nameof(Reveal), 1.0);
        public double Reveal { get => GetValue(RevealProperty); set => SetValue(RevealProperty, value); }

        /// <summary>A bar was clicked (index of its bucket).</summary>
        public event Action<int> BucketClicked;
        /// <summary>The user dragged across these buckets (first, last).</summary>
        public event Action<int, int> RangeDragged;

        private UsageChartData _data = new();
        private int _hover = -1;
        private int _pressed = -1;
        private double _pressedX;
        private bool _dragging;
        private Point _pointer;

        static UsageChart() => AffectsRender<UsageChart>(RevealProperty);

        public UsageChart() => ClipToBounds = true;

        public bool IsDragging => _pressed >= 0;

        public void Show(UsageChartData data, bool animate)
        {
            if (data.Buckets.Count != _data.Buckets.Count) { _hover = -1; _pressed = -1; _dragging = false; }
            _data = data;
            Cursor = CanDrill ? new Cursor(StandardCursorType.Hand) : Cursor.Default;
            if (animate)
            {
                Transitions = null;
                Reveal = 0;
                Transitions = new Transitions
                {
                    new DoubleTransition { Property = RevealProperty, Duration = TimeSpan.FromMilliseconds(320), Easing = new CubicEaseOut() }
                };
                Reveal = 1;
            }
            InvalidateVisual();
        }

        // Hours are the deepest level, so there is nothing to drill into or to pick dates from.
        private bool CanDrill => _data.Buckets.Count > 0 && _data.Buckets[0].Hour == null;

        /// <summary>Rounds up to 1, 2 or 5 times a power of ten in the fitting unit (B, KB, MB…).</summary>
        public static long NiceCeiling(long bytes)
        {
            if (bytes <= 0) return 1024;
            long unit = 1;
            while (bytes > unit * 1000 && unit <= long.MaxValue / 1024 / 1024) unit *= 1024;
            foreach (long step in new long[] { 1, 2, 5, 10, 20, 50, 100, 200, 500 })
            {
                if (bytes <= step * unit) return step * unit;
            }
            // Past the last step the unit was capped against overflow, so 1024*unit can land below
            // bytes (only at absurd, exabyte magnitudes). Never return a ceiling under the input.
            long capped = 1024 * unit;
            return capped >= bytes ? capped : bytes;
        }

        // ── Pointer ──

        private double SlotWidth => Math.Max(0, Bounds.Width - AxisWidth) / Math.Max(1, _data.Buckets.Count);

        private int BucketAt(double x)
        {
            if (_data.Buckets.Count == 0 || SlotWidth <= 0) return -1;
            return Math.Clamp((int)((x - AxisWidth) / SlotWidth), 0, _data.Buckets.Count - 1);
        }

        protected override void OnPointerMoved(PointerEventArgs e)
        {
            base.OnPointerMoved(e);
            _pointer = e.GetPosition(this);
            _hover = _pressed < 0 && _pointer.X < AxisWidth ? -1 : BucketAt(_pointer.X);
            if (_pressed >= 0 && Math.Abs(_pointer.X - _pressedX) > DragThreshold) _dragging = true;
            InvalidateVisual();
        }

        protected override void OnPointerExited(PointerEventArgs e)
        {
            base.OnPointerExited(e);
            if (_pressed < 0) _hover = -1;
            InvalidateVisual();
        }

        protected override void OnPointerPressed(PointerPressedEventArgs e)
        {
            base.OnPointerPressed(e);
            Point p = e.GetPosition(this);
            if (!CanDrill || p.X < AxisWidth || !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
            _pressed = BucketAt(p.X);
            _pressedX = p.X;
            _dragging = false;
            e.Pointer.Capture(this);
        }

        protected override void OnPointerReleased(PointerReleasedEventArgs e)
        {
            base.OnPointerReleased(e);
            if (_pressed < 0) return;
            int from = _pressed, to = BucketAt(e.GetPosition(this).X);
            bool dragged = _dragging;
            _pressed = -1;
            _dragging = false;
            e.Pointer.Capture(null);
            InvalidateVisual();
            if (dragged) RangeDragged?.Invoke(Math.Min(from, to), Math.Max(from, to));
            else BucketClicked?.Invoke(from);
        }

        protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
        {
            base.OnPointerCaptureLost(e);
            _pressed = -1;
            _dragging = false;
            InvalidateVisual();
        }

        // ── Drawing ──

        private static FormattedText Text(string text, double size, IBrush brush, FontWeight weight = FontWeight.Normal) =>
            new(text, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, new Typeface(FontFamily.Default, FontStyle.Normal, weight), size, brush);

        public override void Render(DrawingContext ctx)
        {
            // An invisible fill makes the whole area respond to the pointer.
            ctx.FillRectangle(Brushes.Transparent, new Rect(Bounds.Size));
            int count = _data.Buckets.Count;
            double width = Bounds.Width, plotHeight = Bounds.Height - AxisHeight - TopPad;
            if (count == 0 || width <= AxisWidth || plotHeight <= 0) return;

            long maxDown = _data.Down.Max(), maxUp = _data.Up.Max();
            bool empty = maxDown + maxUp == 0;
            double perByte = empty ? 0 : plotHeight / ((double)maxDown + maxUp);
            double baseline = TopPad + (empty ? plotHeight / 2 : maxDown * perByte);
            double slot = SlotWidth;

            if (!empty) DrawGrid(ctx, width, baseline, perByte, maxDown, maxUp);
            ctx.DrawLine(BasePen, new Point(AxisWidth, baseline), new Point(width, baseline));

            if (_dragging)
            {
                int a = Math.Min(_pressed, _hover), b = Math.Max(_pressed, _hover);
                ctx.FillRectangle(SelectBrush, new Rect(AxisWidth + a * slot, TopPad, (b - a + 1) * slot, plotHeight));
            }
            else if (_hover >= 0)
            {
                ctx.FillRectangle(HoverBrush, new Rect(AxisWidth + _hover * slot, TopPad, slot, plotHeight));
            }

            bool focused = _data.FocusDown != null;
            double bar = Math.Clamp(slot * 0.62, 1.5, 24);
            for (int i = 0; i < count; i++)
            {
                double x = AxisWidth + i * slot + (slot - bar) / 2;
                DrawPair(ctx, x, bar, baseline, perByte, _data.Down[i], _data.Up[i],
                    focused ? ShadowBrush : DownBrush, focused ? ShadowBrush : UpBrush);
                if (focused) DrawPair(ctx, x, bar, baseline, perByte, _data.FocusDown[i], _data.FocusUp[i], DownBrush, UpBrush);
            }

            DrawAxisLabels(ctx, width, slot);
            if (_hover >= 0 && _hover < count) DrawTooltip(ctx, width);
        }

        private void DrawPair(DrawingContext ctx, double x, double bar, double baseline, double perByte,
            long down, long up, IBrush downBrush, IBrush upBrush)
        {
            double r = Math.Min(4, bar / 2);
            // At least a visible sliver, so a little traffic never looks like none.
            double downHeight = down > 0 ? Math.Max(1.5, down * perByte * Reveal - 1) : 0;
            double upHeight = up > 0 ? Math.Max(1.5, up * perByte * Reveal - 1) : 0;
            double rd = Math.Min(r, downHeight), ru = Math.Min(r, upHeight);
            if (downHeight > 0)
                ctx.DrawRectangle(downBrush, null, new RoundedRect(new Rect(x, baseline - 1 - downHeight, bar, downHeight), new CornerRadius(rd, rd, 0, 0)));
            if (upHeight > 0)
                ctx.DrawRectangle(upBrush, null, new RoundedRect(new Rect(x, baseline + 1, bar, upHeight), new CornerRadius(0, 0, ru, ru)));
        }

        private static void DrawGrid(DrawingContext ctx, double width, double baseline, double perByte, long maxDown, long maxUp)
        {
            long step = NiceCeiling(Math.Max(1, Math.Max(maxDown, maxUp) / 4));
            void Line(long value, double y)
            {
                ctx.DrawLine(GridPen, new Point(AxisWidth, y), new Point(width, y));
                FormattedText label = Text(PC.FormatBytes(value), 10.5, SecondaryText);
                ctx.DrawText(label, new Point(AxisWidth - 8 - label.Width, y - label.Height / 2));
            }
            for (long v = step; v <= maxDown; v += step) Line(v, baseline - v * perByte);
            for (long v = step; v <= maxUp; v += step) Line(v, baseline + v * perByte);
            FormattedText zero = Text("0", 10.5, SecondaryText);
            ctx.DrawText(zero, new Point(AxisWidth - 8 - zero.Width, baseline - zero.Height / 2));
        }

        private void DrawAxisLabels(DrawingContext ctx, double width, double slot)
        {
            int every = Math.Max(1, (int)Math.Ceiling(58 / slot));
            double y = Bounds.Height - AxisHeight + 7;
            for (int i = 0; i < _data.Buckets.Count; i += every)
            {
                FormattedText label = Text(_data.Buckets[i].AxisLabel, 10.5, SecondaryText);
                double x = AxisWidth + (i + 0.5) * slot - label.Width / 2;
                if (x + label.Width <= width) ctx.DrawText(label, new Point(Math.Max(AxisWidth, x), y));
            }
        }

        private void DrawTooltip(DrawingContext ctx, double width)
        {
            var lines = new List<(FormattedText text, IBrush key)>();
            if (_dragging)
            {
                int a = Math.Min(_pressed, _hover), b = Math.Max(_pressed, _hover);
                lines.Add((Text(new UsageRange(_data.Buckets[a].From, _data.Buckets[b].To).Caption, 12, PrimaryText, FontWeight.SemiBold), null));
                lines.Add((Text("Release to show these dates", 11, SecondaryText), null));
            }
            else
            {
                long down = (_data.FocusDown ?? _data.Down)[_hover], up = (_data.FocusUp ?? _data.Up)[_hover];
                lines.Add((Text(_data.Buckets[_hover].Caption, 12, PrimaryText, FontWeight.SemiBold), null));
                if (_data.Down[_hover] + _data.Up[_hover] == 0)
                {
                    lines.Add((Text("No usage", 11, SecondaryText), null));
                }
                else
                {
                    lines.Add((Text($"Download  {PC.FormatBytes(down)}", 11, PrimaryText), DownBrush));
                    lines.Add((Text($"Upload  {PC.FormatBytes(up)}", 11, PrimaryText), UpBrush));
                    if (_data.FocusDown != null)
                        lines.Add((Text($"All devices  {PC.FormatBytes(_data.Down[_hover] + _data.Up[_hover])}", 11, SecondaryText), ShadowBrush));
                    else if (_data.TopDevice[_hover] != null)
                        lines.Add((Text($"Most by {_data.TopDevice[_hover]}", 11, SecondaryText), null));
                }
            }

            double boxWidth = lines.Max(l => l.text.Width + (l.key != null ? 14 : 0)) + 20;
            double boxHeight = lines.Sum(l => l.text.Height + 3) + 13;
            double x = _pointer.X + 14;
            if (x + boxWidth > width) x = Math.Max(0, _pointer.X - 14 - boxWidth);
            double y = Math.Clamp(_pointer.Y - boxHeight / 2, 1, Math.Max(1, Bounds.Height - boxHeight - 1));
            ctx.DrawRectangle(TooltipBrush, TooltipPen, new RoundedRect(new Rect(x, y, boxWidth, boxHeight), new CornerRadius(6)));
            double lineY = y + 8;
            foreach ((FormattedText text, IBrush key) in lines)
            {
                if (key != null) ctx.DrawRectangle(key, null, new RoundedRect(new Rect(x + 10, lineY + text.Height / 2 - 4, 8, 8), new CornerRadius(2)));
                ctx.DrawText(text, new Point(x + 10 + (key != null ? 14 : 0), lineY));
                lineY += text.Height + 3;
            }
        }
    }

    /// <summary>Tiny bar pattern showing when a device used data within the period.</summary>
    public class UsageSpark : Control
    {
        private static readonly IBrush BarBrush = new SolidColorBrush(Color.Parse("#6E7681")).ToImmutable();

        public static readonly StyledProperty<long[]> ValuesProperty =
            AvaloniaProperty.Register<UsageSpark, long[]>(nameof(Values));
        public long[] Values { get => GetValue(ValuesProperty); set => SetValue(ValuesProperty, value); }

        static UsageSpark() => AffectsRender<UsageSpark>(ValuesProperty);

        public override void Render(DrawingContext ctx)
        {
            long[] values = Values;
            if (values == null || values.Length == 0) return;
            long max = values.Max();
            if (max <= 0) return;
            double slot = Math.Min(10, Bounds.Width / values.Length), bar = Math.Max(1, slot * 0.7);
            for (int i = 0; i < values.Length; i++)
            {
                if (values[i] <= 0) continue;
                double height = Math.Max(1.5, Bounds.Height * values[i] / max);
                ctx.FillRectangle(BarBrush, new Rect(i * slot, Bounds.Height - height, bar, height));
            }
        }
    }
}
