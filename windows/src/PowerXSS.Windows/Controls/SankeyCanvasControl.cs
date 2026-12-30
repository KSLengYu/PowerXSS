using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using PowerXSS.Core.Models;

namespace PowerXSS.Windows.Controls;

public sealed class SankeyCanvasControl : Control
{
    private readonly record struct NodeLayout(
        SankeyNodeID Id, string Title, double Watts, Rect BarRect, Rect HitRect, bool IsLeft, Color Color);

    private SankeyGraphModel _graph = SankeyGraphBuilder.Build(new PowerSnapshot());
    private PowerSnapshot _snapshot = new();
    private SankeyNodeID? _selectedNode;
    private List<NodeLayout> _lastLayouts = new();

    public event Action<SankeyNodeID?>? SelectionChanged;

    public SankeyNodeID? SelectedNode
    {
        get => _selectedNode;
        set
        {
            if (_selectedNode == value) return;
            _selectedNode = value;
            InvalidateVisual();
            SelectionChanged?.Invoke(_selectedNode);
        }
    }

    public SankeyCanvasControl()
    {
        Height = 170;
        Cursor = new Cursor(StandardCursorType.Hand);
    }

    public void UpdateData(PowerSnapshot snapshot, SankeyGraphModel graph)
    {
        _snapshot = snapshot;
        _graph = graph;
        InvalidateVisual();
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        var pt = e.GetPosition(this);
        foreach (var layout in _lastLayouts)
        {
            if (layout.HitRect.Contains(pt) || layout.BarRect.Inflate(4).Contains(pt))
            {
                SelectedNode = _selectedNode == layout.Id ? null : layout.Id;
                e.Handled = true;
                return;
            }
        }
        if (_selectedNode is not null)
        {
            SelectedNode = null;
            e.Handled = true;
        }
    }

    public override void Render(DrawingContext ctx)
    {
        base.Render(ctx);
        var size = Bounds.Size;
        if (size.Width < 120 || size.Height < 80) return;

        bool isDark = Application.Current?.ActualThemeVariant == Avalonia.Styling.ThemeVariant.Dark;
        var primaryText = isDark ? Color.FromRgb(242, 245, 248) : Color.FromRgb(20, 24, 30);
        var secondaryText = isDark ? Color.FromArgb(180, 210, 218, 226) : Color.FromArgb(170, 50, 58, 68);

        var green = Color.FromRgb(34, 197, 94);
        var orange = Color.FromRgb(245, 158, 11);
        var blue = Color.FromRgb(59, 130, 246);
        var violet = Color.FromRgb(139, 92, 246);
        var cyan = Color.FromRgb(6, 182, 212);
        var slate = isDark ? Color.FromRgb(148, 163, 184) : Color.FromRgb(100, 116, 139);

        if (_graph.Edges.Count == 0)
        {
            _lastLayouts = new List<NodeLayout>();
            var emptyTitle = _snapshot.PhysicalCableAttached
                ? "外接电源直供 · 电池旁路 (0 W)"
                : "等待功耗采样…";
            var emptySub = _snapshot.PlatformKind != WindowsPlatformKind.AppleSiliconSmc
                ? "未检测到独立功耗传感器（可开启 HWiNFO 共享内存）"
                : "连接硬件驱动后显示实时能量流";
            var ft1 = new FormattedText(emptyTitle, CultureInfo.CurrentCulture, FlowDirection.LeftToRight,
                new Typeface(FontFamily.Default, FontStyle.Normal, FontWeight.SemiBold), 12, new SolidColorBrush(primaryText));
            var ft2 = new FormattedText(emptySub, CultureInfo.CurrentCulture, FlowDirection.LeftToRight,
                new Typeface(FontFamily.Default, FontStyle.Normal, FontWeight.Normal), 10.5, new SolidColorBrush(secondaryText));
            double totalH = ft1.Height + 4 + ft2.Height;
            double topY = (size.Height - totalH) * 0.5;
            ctx.DrawText(ft1, new Point((size.Width - ft1.Width) * 0.5, topY));
            ctx.DrawText(ft2, new Point((size.Width - ft2.Width) * 0.5, topY + ft1.Height + 4));
            return;
        }

        var layouts = ComputeLayouts(size, green, orange, blue, violet, cyan, slate);
        _lastLayouts = layouts;
        var map = layouts.ToDictionary(l => l.Id);

        var srcTotals = new Dictionary<SankeyNodeID, double>();
        var dstTotals = new Dictionary<SankeyNodeID, double>();
        foreach (var edge in _graph.Edges)
        {
            srcTotals[edge.From] = srcTotals.GetValueOrDefault(edge.From) + edge.Watts;
            dstTotals[edge.To] = dstTotals.GetValueOrDefault(edge.To) + edge.Watts;
        }

        var srcCursors = layouts.ToDictionary(l => l.Id, l => l.BarRect.Top);
        var dstCursors = layouts.ToDictionary(l => l.Id, l => l.BarRect.Top);

        foreach (var edge in _graph.Edges)
        {
            if (!map.TryGetValue(edge.From, out var src) || !map.TryGetValue(edge.To, out var dst)) continue;
            var sThick = Math.Max(2.0, src.BarRect.Height * (edge.Watts / Math.Max(0.01, srcTotals.GetValueOrDefault(edge.From, edge.Watts))));
            var dThick = Math.Max(2.0, dst.BarRect.Height * (edge.Watts / Math.Max(0.01, dstTotals.GetValueOrDefault(edge.To, edge.Watts))));
            var y0Top = srcCursors[edge.From];
            var y0Bot = Math.Min(src.BarRect.Bottom, y0Top + sThick);
            var y1Top = dstCursors[edge.To];
            var y1Bot = Math.Min(dst.BarRect.Bottom, y1Top + dThick);
            srcCursors[edge.From] = y0Bot;
            dstCursors[edge.To] = y1Bot;

            bool dimmed = _selectedNode is not null && edge.From != _selectedNode && edge.To != _selectedNode;
            DrawRibbon(ctx, src.BarRect.Right, y0Top, y0Bot, dst.BarRect.Left, y1Top, y1Bot, src.Color, dst.Color, dimmed, isDark);
        }

        foreach (var item in layouts)
        {
            bool isSelected = _selectedNode == item.Id;
            bool connected = _selectedNode is null || isSelected ||
                             _graph.Edges.Any(e => (e.From == _selectedNode && e.To == item.Id) || (e.To == _selectedNode && e.From == item.Id));

            byte alpha = (byte)(connected ? 236 : 82);
            ctx.DrawRectangle(new SolidColorBrush(Color.FromArgb(alpha, item.Color.R, item.Color.G, item.Color.B)), null, item.BarRect, 3.5, 3.5);

            if (isSelected)
            {
                var ringPen = new Pen(new SolidColorBrush(Color.FromArgb(190, primaryText.R, primaryText.G, primaryText.B)), 1.0);
                ctx.DrawRectangle(null, ringPen, item.BarRect.Inflate(1.5), 4.5, 4.5);
                var pillBrush = new SolidColorBrush(Color.FromArgb((byte)(isDark ? 30 : 20), primaryText.R, primaryText.G, primaryText.B));
                ctx.DrawRectangle(pillBrush, null, item.HitRect, 6, 6);
            }

            var ftTitle = new FormattedText(item.Title, CultureInfo.CurrentCulture, FlowDirection.LeftToRight,
                new Typeface(FontFamily.Default, FontStyle.Normal, isSelected ? FontWeight.SemiBold : FontWeight.Medium),
                10.5, new SolidColorBrush(isSelected ? primaryText : secondaryText));
            var ftWatt = new FormattedText($"{item.Watts:F1} W", CultureInfo.CurrentCulture, FlowDirection.LeftToRight,
                new Typeface(FontFamily.Default, FontStyle.Normal, FontWeight.SemiBold),
                11.5, new SolidColorBrush(primaryText));

            double tx1 = item.IsLeft ? item.HitRect.Right - 5 - ftTitle.Width : item.HitRect.Left + 5;
            double tx2 = item.IsLeft ? item.HitRect.Right - 5 - ftWatt.Width : item.HitRect.Left + 5;
            double ty = item.HitRect.Center.Y - (ftTitle.Height + ftWatt.Height - 1) * 0.5;
            ctx.DrawText(ftTitle, new Point(tx1, ty));
            ctx.DrawText(ftWatt, new Point(tx2, ty + ftTitle.Height - 1));
        }
    }

    private List<NodeLayout> ComputeLayouts(Size size, Color green, Color orange, Color blue, Color violet, Color cyan, Color slate)
    {
        const double padTop = 12, padBottom = 12, barW = 7, leftX = 92;
        double rightX = size.Width - 102 - barW;
        double usableH = Math.Max(80, size.Height - padTop - padBottom);
        double totalW = Math.Max(0.5, _graph.TotalBusW);

        var leftSpecs = new List<(SankeyNodeID, string, double, Color)>();
        if (_graph.AdapterInW > 0.05)
        {
            string adapterLabel = _graph.IsPartialAcMetered
                ? "外接电源(已测)"
                : (_snapshot.AdapterRatedWatts > 0 ? $"{_snapshot.AdapterRatedWatts}W 电源" : "外接电源");
            leftSpecs.Add((SankeyNodeID.Adapter, adapterLabel, _graph.AdapterInW, green));
        }
        if (_graph.BatteryDischargeW > 0.15)
            leftSpecs.Add((SankeyNodeID.BatterySource, "电池供电", _graph.BatteryDischargeW, orange));
        if (leftSpecs.Count == 0)
            leftSpecs.Add((SankeyNodeID.BatterySource, "电池供电", totalW, orange));

        var rightSpecs = new List<(SankeyNodeID, string, double, Color)>();
        if (_graph.ChipW > 0.05) rightSpecs.Add((SankeyNodeID.Chip, _graph.ChipLabel, _graph.ChipW, blue));
        if (_graph.DiscreteGpuW > 0.05)
        {
            string gName = _snapshot.DiscreteGpu?.Name ?? "";
            string gpuLabel = gName.Contains("NVIDIA", StringComparison.OrdinalIgnoreCase)
                ? "NVIDIA 独显"
                : (gName.Contains("AMD", StringComparison.OrdinalIgnoreCase) || gName.Contains("Radeon", StringComparison.OrdinalIgnoreCase)
                    ? "AMD 独显"
                    : "独立显卡");
            rightSpecs.Add((SankeyNodeID.DiscreteGpu, gpuLabel, _graph.DiscreteGpuW, violet));
        }
        if (_graph.DisplayW > 0.05) rightSpecs.Add((SankeyNodeID.Display, "内建屏幕", _graph.DisplayW, cyan));
        if (_graph.OtherSystemW > 0.05) rightSpecs.Add((SankeyNodeID.OtherSystem, _graph.OtherSystemLabel, _graph.OtherSystemW, slate));
        if (_graph.BatteryChargeW > 0.15) rightSpecs.Add((SankeyNodeID.BatteryCharge, "充入电池", _graph.BatteryChargeW, green));

        List<NodeLayout> Stack(List<(SankeyNodeID Id, string Title, double Watts, Color Color)> specs, double x, bool isLeft)
        {
            int count = specs.Count;
            if (count == 0) return new List<NodeLayout>();

            double gap = count > 1 ? 14 : 0;
            double totalGaps = gap * Math.Max(0, count - 1);
            const double minBarH = 8;
            double maxBarsBudget = Math.Max(count * minBarH, usableH - totalGaps);
            double targetSpan = Math.Min(maxBarsBudget, usableH * 0.78);
            var heights = specs.Select(s => Math.Max(10.0, (s.Watts / totalW) * targetSpan)).ToList();
            if (heights.Sum() > maxBarsBudget)
            {
                double colTotalW = Math.Max(0.01, specs.Sum(s => Math.Max(0.0, s.Watts)));
                double flexBudget = Math.Max(0.0, maxBarsBudget - count * minBarH);
                heights = specs.Select(s => minBarH + flexBudget * (Math.Max(0.0, s.Watts) / colTotalW)).ToList();
            }

            double colH = heights.Sum() + totalGaps;
            double curY = padTop + Math.Max(0, (usableH - colH) * 0.5);
            var bars = new List<Rect>(count);
            for (int i = 0; i < count; i++)
            {
                bars.Add(new Rect(x, curY, barW, heights[i]));
                curY += heights[i] + gap;
            }

            const double minPitch = 31;
            const double minLabelY = 16;
            double maxLabelY = Math.Max(minLabelY, size.Height - 16);
            var labelYs = bars.Select(b => b.Center.Y).ToList();
            if (count > 1)
            {
                labelYs[0] = Math.Max(minLabelY, labelYs[0]);
                for (int i = 1; i < count; i++)
                    labelYs[i] = Math.Max(labelYs[i], labelYs[i - 1] + minPitch);
                if (labelYs[count - 1] > maxLabelY)
                {
                    labelYs[count - 1] = maxLabelY;
                    for (int i = count - 2; i >= 0; i--)
                        labelYs[i] = Math.Min(labelYs[i], labelYs[i + 1] - minPitch);
                }
                if (labelYs[0] < minLabelY)
                {
                    labelYs[0] = minLabelY;
                    for (int i = 1; i < count; i++)
                        labelYs[i] = Math.Max(labelYs[i], labelYs[i - 1] + minPitch);
                }
            }
            else
            {
                labelYs[0] = Math.Min(maxLabelY, Math.Max(minLabelY, labelYs[0]));
            }

            var list = new List<NodeLayout>(count);
            for (int i = 0; i < count; i++)
            {
                var sp = specs[i];
                var bar = bars[i];
                var hit = isLeft
                    ? new Rect(bar.Left - 89, labelYs[i] - 15, 86, 30)
                    : new Rect(bar.Right + 3, labelYs[i] - 15, 92, 30);
                list.Add(new NodeLayout(sp.Id, sp.Title, sp.Watts, bar, hit, isLeft, sp.Color));
            }
            return list;
        }

        var result = Stack(leftSpecs, leftX, true);
        result.AddRange(Stack(rightSpecs, rightX, false));
        return result;
    }

    private static void DrawRibbon(DrawingContext ctx, double x0, double y0Top, double y0Bot,
        double x1, double y1Top, double y1Bot, Color srcColor, Color dstColor, bool dimmed, bool isDark)
    {
        double midX = (x0 + x1) * 0.5;
        var geo = new StreamGeometry();
        using (var sg = geo.Open())
        {
            sg.BeginFigure(new Point(x0, y0Top), true);
            sg.CubicBezierTo(new Point(midX, y0Top), new Point(midX, y1Top), new Point(x1, y1Top));
            sg.LineTo(new Point(x1, y1Bot));
            sg.CubicBezierTo(new Point(midX, y1Bot), new Point(midX, y0Bot), new Point(x0, y0Bot));
            sg.EndFigure(true);
        }

        IBrush brush = dimmed
            ? new SolidColorBrush(Color.FromArgb(16, dstColor.R, dstColor.G, dstColor.B))
            : new LinearGradientBrush
            {
                StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
                EndPoint = new RelativePoint(1, 0, RelativeUnit.Relative),
                GradientStops =
                {
                    new GradientStop(Color.FromArgb((byte)(isDark ? 78 : 62), srcColor.R, srcColor.G, srcColor.B), 0.0),
                    new GradientStop(Color.FromArgb((byte)(isDark ? 44 : 34), dstColor.R, dstColor.G, dstColor.B), 0.5),
                    new GradientStop(Color.FromArgb((byte)(isDark ? 78 : 62), dstColor.R, dstColor.G, dstColor.B), 1.0)
                }
            };
        ctx.DrawGeometry(brush, null, geo);
    }
}
