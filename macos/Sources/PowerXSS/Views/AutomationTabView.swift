import AppKit
import SwiftUI

/// 5-Stage Automatic Battery Calibration State Machine + Scheduled Automations + Apple Shortcuts integration info.
public struct AutomationTabView: View {
    @ObservedObject public var coordinator: ChargeCoordinator

    @State private var newHour: Int = 8
    @State private var newMinute: Int = 30
    @State private var newAction: ScheduleActionType = .setLimit
    @State private var newLimit: Int = 80
    @State private var newWeekdays: Set<Int> = [1, 2, 3, 4, 5]
    @State private var isAddingSchedule: Bool = false
    private let weekdayLabels: [(Int, String)] = [
        (1, "一"), (2, "二"), (3, "三"), (4, "四"), (5, "五"), (6, "六"), (7, "日")
    ]

    public init(coordinator: ChargeCoordinator) {
        self.coordinator = coordinator
    }

    public var body: some View {
        VStack(alignment: .leading, spacing: 12) {
            // 1. 5-Stage Battery Calibration
            VStack(alignment: .leading, spacing: 6) {
                HStack {
                    Text("自动电量计校准")
                        .font(.system(size: 12.5, weight: .semibold))
                    Spacer()
                    if coordinator.calibrationStep == nil {
                        Button("开始校准") {
                            coordinator.startCalibration()
                        }
                        .controlSize(.small)
                    } else {
                        HStack(spacing: 6) {
                            Button("跳过当前步") {
                                coordinator.skipCalibrationStep()
                            }
                            .controlSize(.small)
                            Button("停止") {
                                coordinator.cancelCalibration()
                            }
                            .controlSize(.small)
                        }
                    }
                }

                if let step = coordinator.calibrationStep {
                    Text(step.title)
                        .font(.system(size: 11.5, weight: .medium))
                        .foregroundStyle(.orange)
                    ProgressView(value: Double(step.stepIndex), total: 5.0)
                        .controlSize(.small)
                } else {
                    Text("自动执行：充满 100% → 恒压保持 45m → 插电放至 15% → 静置 15m → 回充至日常上限。")
                        .font(.system(size: 11))
                        .foregroundStyle(.secondary)
                        .fixedSize(horizontal: false, vertical: true)
                }
            }

            Divider().opacity(0.5)

            // 2. Scheduled Rules
            VStack(alignment: .leading, spacing: 8) {
                HStack {
                    Text("定时计划")
                        .font(.system(size: 12.5, weight: .semibold))
                    Spacer()
                    Button(isAddingSchedule ? "收起" : "添加计划") {
                        isAddingSchedule.toggle()
                    }
                    .controlSize(.small)
                }

                if isAddingSchedule {
                    scheduleCreatorRow
                }

                if coordinator.schedules.isEmpty && !isAddingSchedule {
                    Text("暂无定时规则。例如可设工作日 09:00 锁 75%，周五 17:00 自动充满。")
                        .font(.system(size: 11))
                        .foregroundStyle(.secondary)
                } else {
                    ForEach($coordinator.schedules) { $rule in
                        HStack(spacing: 8) {
                            Toggle("", isOn: $rule.enabled)
                                .labelsHidden()
                                .toggleStyle(.switch)
                                .controlSize(.mini)

                            Text(rule.timeString)
                                .font(.system(size: 12.5, weight: .semibold).monospacedDigit())

                            Text(ruleSummary(rule))
                                .font(.system(size: 11.5))
                                .foregroundStyle(.secondary)
                                .lineLimit(1)

                            Spacer()

                            Button {
                                let targetID = rule.id
                                coordinator.schedules.removeAll { $0.id == targetID }
                            } label: {
                                Image(systemName: "trash")
                                    .font(.system(size: 11))
                                    .foregroundStyle(.secondary)
                            }
                            .buttonStyle(.plain)
                            .accessibilityLabel("删除定时计划")
                        }
                        .padding(.vertical, 2)
                    }
                }
            }

            Divider().opacity(0.5)

            // 3. Shortcuts URL Scheme Actions
            VStack(alignment: .leading, spacing: 6) {
                HStack(spacing: 6) {
                    Image(systemName: "link")
                        .font(.system(size: 11.5))
                        .foregroundStyle(.secondary)
                    Text("在「快捷指令」中用「打开 URL」即可联动 Wi-Fi / 日程自动触发：")
                        .font(.system(size: 11))
                        .foregroundStyle(.secondary)
                        .fixedSize(horizontal: false, vertical: true)
                }

                HStack(spacing: 6) {
                    Button("复制设上限 URL") {
                        copyURL("powerxss://limit?value=80")
                    }
                    .controlSize(.small)

                    Button("复制充满 URL") {
                        copyURL("powerxss://topup?on=1")
                    }
                    .controlSize(.small)
                }
            }
        }
    }

    private func copyURL(_ urlString: String) {
        NSPasteboard.general.clearContents()
        NSPasteboard.general.setString(urlString, forType: .string)
        coordinator.statusBannerMessage = "已复制 \(urlString)"
    }

    private var scheduleCreatorRow: some View {
        VStack(alignment: .leading, spacing: 7) {
            HStack(spacing: 6) {
                Stepper(value: $newHour, in: 0...23) {
                    Text(String(format: "%02d 时", newHour))
                        .font(.system(size: 11.5).monospacedDigit())
                }
                .controlSize(.small)

                Stepper(value: $newMinute, in: 0...55, step: 5) {
                    Text(String(format: "%02d 分", newMinute))
                        .font(.system(size: 11.5).monospacedDigit())
                }
                .controlSize(.small)

                Spacer()

                Picker("", selection: $newAction) {
                    ForEach(ScheduleActionType.allCases) { act in
                        Text(act.label).tag(act)
                    }
                }
                .labelsHidden()
                .controlSize(.small)
                .frame(width: 118)
            }

            HStack(spacing: 4) {
                ForEach(weekdayLabels, id: \.0) { day, label in
                    let on = newWeekdays.contains(day)
                    Button {
                        if on && newWeekdays.count > 1 {
                            newWeekdays.remove(day)
                        } else {
                            newWeekdays.insert(day)
                        }
                    } label: {
                        Text(label)
                            .font(.system(size: 10.5, weight: on ? .semibold : .regular))
                            .frame(width: 22, height: 20)
                            .background(
                                RoundedRectangle(cornerRadius: 4, style: .continuous)
                                    .fill(on ? Color.accentColor.opacity(0.22) : Color.primary.opacity(0.06))
                            )
                    }
                    .buttonStyle(.plain)
                }

                Spacer()

                if newAction == .setLimit {
                    Stepper(value: $newLimit, in: 20...100, step: 5) {
                        Text("\(newLimit)%")
                            .font(.system(size: 11.5, weight: .medium).monospacedDigit())
                    }
                    .controlSize(.small)
                }

                Button("保存") {
                    let rule = ChargeScheduleRule(
                        enabled: true,
                        hour: newHour,
                        minute: newMinute,
                        weekdays: newWeekdays,
                        action: newAction,
                        limitValue: newLimit
                    )
                    coordinator.schedules.append(rule)
                    isAddingSchedule = false
                }
                .buttonStyle(.borderedProminent)
                .controlSize(.small)
            }
        }
        .padding(8)
        .background(
            RoundedRectangle(cornerRadius: 8, style: .continuous)
                .fill(Color.primary.opacity(0.045))
        )
    }

    private func ruleSummary(_ rule: ChargeScheduleRule) -> String {
        let dayStr: String
        if rule.weekdays == [1, 2, 3, 4, 5] {
            dayStr = "工作日"
        } else if rule.weekdays == [6, 7] {
            dayStr = "周末"
        } else if rule.weekdays.count == 7 {
            dayStr = "每天"
        } else {
            dayStr = "周" + weekdayLabels.filter { rule.weekdays.contains($0.0) }.map(\.1).joined()
        }
        switch rule.action {
        case .setLimit: return "\(dayStr) · 上限 \(rule.limitValue)%"
        case .topUpOnce: return "\(dayStr) · 充满 100%"
        case .startCalibration: return "\(dayStr) · 自动校准"
        }
    }
}
