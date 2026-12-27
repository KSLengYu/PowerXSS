using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using PowerXSS.Core.Hardware;
using PowerXSS.Core.Models;

namespace PowerXSS.Windows.Views;

public sealed class AutomationTabView : UserControl
{
    private readonly ChargeCoordinator _coordinator;
    private readonly TextBlock _calDesc = new() { FontSize = 11, TextWrapping = TextWrapping.Wrap, Opacity = 0.72 };
    private readonly ProgressBar _calProgress = new() { Minimum = 0, Maximum = 5, Height = 5, IsVisible = false };
    private readonly Button _calStartBtn = new() { Content = "开始校准", FontSize = 11, Padding = new Thickness(8, 3) };
    private readonly Button _calSkipBtn = new() { Content = "跳过当前步", FontSize = 11, Padding = new Thickness(8, 3), IsVisible = false };
    private readonly Button _calStopBtn = new() { Content = "停止", FontSize = 11, Padding = new Thickness(8, 3), IsVisible = false };
    private readonly StackPanel _rulesList = new() { Spacing = 5 };
    private readonly TextBlock _emptyRules = new() { Text = "暂无定时规则。例如设工作日 09:00 锁 75%。", FontSize = 11, Opacity = 0.65 };
    private readonly NumericUpDown _hourInput = new() { Minimum = 0, Maximum = 23, Value = 9, Width = 78, FontSize = 11 };
    private readonly NumericUpDown _minInput = new() { Minimum = 0, Maximum = 55, Increment = 5, Value = 0, Width = 78, FontSize = 11 };
    private readonly NumericUpDown _limitInput = new() { Minimum = 20, Maximum = 100, Increment = 5, Value = 80, Width = 78, FontSize = 11 };
    private readonly Border _creatorBox;

    public AutomationTabView(ChargeCoordinator coordinator)
    {
        _coordinator = coordinator;
        _calStartBtn.Click += (_, _) => _coordinator.StartCalibration();
        _calSkipBtn.Click += (_, _) => _coordinator.SkipCalibrationStep();
        _calStopBtn.Click += (_, _) => _coordinator.CancelCalibration();

        var addToggle = new Button { Content = "添加计划", FontSize = 11, Padding = new Thickness(8, 3) };
        var saveBtn = new Button { Content = "保存", FontSize = 11, Padding = new Thickness(10, 3) };
        saveBtn.Click += (_, _) =>
        {
            _coordinator.UpdateConfig(c => c.Schedules.Add(new ChargeScheduleRule
            {
                Enabled = true, Hour = (int)(_hourInput.Value ?? 9), Minute = (int)(_minInput.Value ?? 0),
                Weekdays = new List<int> { 1, 2, 3, 4, 5 }, Action = ScheduleActionType.SetLimit, LimitValue = (int)(_limitInput.Value ?? 80)
            }));
            _creatorBox!.IsVisible = false;
        };

        _creatorBox = new Border
        {
            IsVisible = false, CornerRadius = new CornerRadius(8), Padding = new Thickness(8),
            Background = new SolidColorBrush(Color.FromArgb(14, 128, 128, 128)),
            Child = new StackPanel
            {
                Spacing = 6,
                Children =
                {
                    new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Children = { new TextBlock { Text = "时", VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center, FontSize = 11 }, _hourInput, new TextBlock { Text = "分", VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center, FontSize = 11 }, _minInput } },
                    new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Children = { new TextBlock { Text = "工作日上限 %", VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center, FontSize = 11 }, _limitInput, saveBtn } }
                }
            }
        };
        addToggle.Click += (_, _) => _creatorBox.IsVisible = !_creatorBox.IsVisible;

        Content = new StackPanel
        {
            Spacing = 11,
            Children =
            {
                new StackPanel
                {
                    Spacing = 6,
                    Children =
                    {
                        new DockPanel { Children = { DockRight(new StackPanel { Orientation = Orientation.Horizontal, Spacing = 5, Children = { _calStartBtn, _calSkipBtn, _calStopBtn } }), new TextBlock { Text = "自动电量计校准", FontSize = 12.5, FontWeight = FontWeight.SemiBold, VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center } } },
                        _calDesc, _calProgress
                    }
                },
                new Border { Height = 0.5, Background = new SolidColorBrush(Color.FromArgb(40, 128, 128, 128)) },
                new StackPanel
                {
                    Spacing = 6,
                    Children =
                    {
                        new DockPanel { Children = { DockRight(addToggle), new TextBlock { Text = "定时计划", FontSize = 12.5, FontWeight = FontWeight.SemiBold, VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center } } },
                        _creatorBox, _emptyRules, _rulesList
                    }
                }
            }
        };
    }

    public void Refresh()
    {
        var stage = _coordinator.CurrentCalibrationStage;
        bool active = stage != CalibrationStage.None;
        _calStartBtn.IsVisible = !active; _calSkipBtn.IsVisible = active; _calStopBtn.IsVisible = active;
        _calProgress.IsVisible = active; _calProgress.Value = (int)stage;
        _calDesc.Text = active ? _coordinator.ActiveAction.ShortLabel : "自动执行：充满 100% → 恒压保持 45m → 插电放至 15% → 静置 15m → 回充至日常上限（需 v4 CHTE/CHIE 驱动补丁）。";

        _rulesList.Children.Clear();
        var rules = _coordinator.Config.Schedules;
        _emptyRules.IsVisible = rules.Count == 0;
        foreach (var rule in rules)
        {
            var captured = rule;
            var sw = new ToggleSwitch { IsChecked = rule.Enabled, OnContent = "", OffContent = "", Margin = new Thickness(0, 0, 4, 0) };
            sw.IsCheckedChanged += (_, _) => _coordinator.UpdateConfig(_ => captured.Enabled = sw.IsChecked == true);
            var del = new Button { Content = "删除", FontSize = 10.5, Padding = new Thickness(6, 2) };
            del.Click += (_, _) => _coordinator.UpdateConfig(c => c.Schedules.RemoveAll(r => r.Id == captured.Id));
            var label = rule.Action switch { ScheduleActionType.SetLimit => $"工作日 · 上限 {rule.LimitValue}%", ScheduleActionType.TopUpOnce => "工作日 · 充满 100%", _ => "工作日 · 自动校准" };
            _rulesList.Children.Add(new DockPanel { Children = { DockRight(del), new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center, Children = { sw, new TextBlock { Text = rule.TimeString, FontSize = 12, FontWeight = FontWeight.SemiBold, VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center }, new TextBlock { Text = label, FontSize = 11.5, Opacity = 0.72, VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center } } } } });
        }
    }

    private static T DockRight<T>(T c) where T : Control { DockPanel.SetDock(c, Dock.Right); return c; }
}
