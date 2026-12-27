using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using PowerXSS.Core.Hardware;
using PowerXSS.Core.Models;

namespace PowerXSS.Windows.Views;

public sealed class HealthProcessTabView : UserControl
{
    private readonly ChargeCoordinator _coordinator;
    private readonly TextBlock _healthVal = new() { FontSize = 12.5, FontWeight = FontWeight.SemiBold };
    private readonly TextBlock _capVal = new() { FontSize = 12.5, FontWeight = FontWeight.SemiBold };
    private readonly TextBlock _cycleVal = new() { FontSize = 12.5, FontWeight = FontWeight.SemiBold };
    private readonly SparklineControl _spark = new() { Height = 36 };
    private readonly TextBlock _sparkCaption = new() { FontSize = 11, Opacity = 0.65 };
    private readonly StackPanel _procList = new() { Spacing = 4 };
    private readonly TextBlock _procEmpty = new() { Text = "正在采样进程 CPU 增量…", FontSize = 11, Opacity = 0.65 };

    public HealthProcessTabView(ChargeCoordinator coordinator)
    {
        _coordinator = coordinator;
        Content = new StackPanel
        {
            Spacing = 10,
            Children =
            {
                new DockPanel
                {
                    Children =
                    {
                        DockRight(StatBlock("循环次数", _cycleVal, Avalonia.Layout.HorizontalAlignment.Right)),
                        new StackPanel { Orientation = Orientation.Horizontal, Spacing = 16, Children = { StatBlock("真实健康度", _healthVal, Avalonia.Layout.HorizontalAlignment.Left), StatBlock("满充 / 设计容量", _capVal, Avalonia.Layout.HorizontalAlignment.Left) } }
                    }
                },
                _sparkCaption, _spark,
                new Border { Height = 0.5, Background = new SolidColorBrush(Color.FromArgb(40, 128, 128, 128)) },
                new DockPanel { Children = { DockRight(new TextBlock { Text = "点击右侧退出", FontSize = 10.5, Opacity = 0.6, VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center }), new TextBlock { Text = "高能耗进程（CPU 增量）", FontSize = 12, FontWeight = FontWeight.SemiBold } } },
                _procEmpty, _procList
            }
        };
    }

    public void Refresh()
    {
        var s = _coordinator.Snapshot;
        var full = s.RawMaxMah > 0 ? s.RawMaxMah : s.NominalMaxMah;
        _healthVal.Text = s.HealthPercent > 0 ? $"{s.HealthPercent:F1}%" : "—";
        _capVal.Text = s.DesignCapacityMah > 0 ? $"{full} / {s.DesignCapacityMah} mAh" : "—";
        _cycleVal.Text = $"{s.CycleCount} 次";

        var hist = _coordinator.HealthHistory;
        bool showSpark = hist.Count >= 2;
        _spark.IsVisible = showSpark; _sparkCaption.IsVisible = showSpark;
        if (showSpark) { _sparkCaption.Text = $"健康度历史记录（{hist.Count} 次采样）"; _spark.Update(hist); }

        _procList.Children.Clear();
        var procs = _coordinator.TopProcesses;
        _procEmpty.IsVisible = procs.Count == 0;
        foreach (var item in procs)
        {
            var captured = item;
            var quitBtn = new Button { Content = "退出", FontSize = 10.5, Padding = new Thickness(6, 2) };
            quitBtn.Click += (_, _) => _coordinator.QuitProcess(captured);
            _procList.Children.Add(new DockPanel { Children = { DockRight(new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center, Children = { new TextBlock { Text = $"CPU {item.CpuPercent:F1}%", FontSize = 11, Opacity = 0.72, VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center }, quitBtn } }), new TextBlock { Text = item.Name, FontSize = 11.5, VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis } } });
        }
    }

    private static StackPanel StatBlock(string title, TextBlock value, HorizontalAlignment align) => new() { Spacing = 2, HorizontalAlignment = align, Children = { new TextBlock { Text = title, FontSize = 10.5, Opacity = 0.65, HorizontalAlignment = align }, value } };
    private static T DockRight<T>(T c) where T : Control { DockPanel.SetDock(c, Dock.Right); return c; }

    private sealed class SparklineControl : Control
    {
        private List<BatteryHealthRecord> _records = new();
        public void Update(List<BatteryHealthRecord> records) { _records = records; InvalidateVisual(); }
        public override void Render(DrawingContext ctx)
        {
            base.Render(ctx);
            if (_records.Count < 2 || Bounds.Width < 10 || Bounds.Height < 8) return;
            var minV = Math.Max(50, _records.Min(r => r.HealthPercent) - 1.5);
            var maxV = Math.Min(110, _records.Max(r => r.HealthPercent) + 1.5);
            var span = Math.Max(1.0, maxV - minV);
            var geo = new StreamGeometry();
            using (var sg = geo.Open())
            {
                for (int i = 0; i < _records.Count; i++)
                {
                    double x = Bounds.Width * i / (_records.Count - 1);
                    double y = Bounds.Height - (((_records[i].HealthPercent - minV) / span) * (Bounds.Height - 6) + 3);
                    if (i == 0) sg.BeginFigure(new Point(x, y), false); else sg.LineTo(new Point(x, y));
                }
                sg.EndFigure(false);
            }
            ctx.DrawGeometry(null, new Pen(new SolidColorBrush(Color.FromRgb(34, 197, 94)), 1.5), geo);
        }
    }
}
