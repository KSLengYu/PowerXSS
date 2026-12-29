import SwiftUI

/// Long-term battery capacity/cycle health telemetry, 3-cell balance, SQLite trend line, and Top Energy Processes killer.
public struct HealthProcessTabView: View {
    @ObservedObject public var coordinator: ChargeCoordinator

    public init(coordinator: ChargeCoordinator) {
        self.coordinator = coordinator
    }

    public var body: some View {
        let s = coordinator.snapshot
        VStack(alignment: .leading, spacing: 11) {
            // 1. Key Hardware Health Readouts (Tabular numerals, no nested cards)
            HStack(spacing: 14) {
                statBlock(title: "真实健康度", value: String(format: "%.1f%%", s.healthPercent))
                statBlock(
                    title: "满充 / 设计容量",
                    value: "\(s.rawMaxMAH > 0 ? s.rawMaxMAH : s.nominalMaxMAH) / \(s.designCapacityMAH) mAh"
                )
                Spacer()
                statBlock(title: "循环次数", value: "\(s.cycleCount) 次", alignTrailing: true)
            }

            if s.cellVoltagesMV.count >= 2 {
                let cells = s.cellVoltagesMV.map { String(format: "%.3fV", Double($0) / 1000.0) }.joined(separator: " · ")
                HStack {
                    Text("电芯组：\(cells)")
                        .font(.system(size: 11).monospacedDigit())
                        .foregroundStyle(.secondary)
                    Spacer()
                    if let d = s.cellDeltaMV {
                        Text("压差 Δ\(d) mV")
                            .font(.system(size: 11, weight: .medium).monospacedDigit())
                            .foregroundStyle(d > 35 ? .orange : .secondary)
                    }
                }
            }

            // 2. Clean Health History Trend Line (when >= 2 SQLite points exist)
            if coordinator.healthHistory.count >= 2 {
                VStack(alignment: .leading, spacing: 4) {
                    Text("健康度历史记录（\(coordinator.healthHistory.count) 次采样）")
                        .font(.system(size: 11))
                        .foregroundStyle(.secondary)
                    healthSparkPlot(records: coordinator.healthHistory)
                        .frame(height: 38)
                }
            }

            Divider().opacity(0.5)

            // 3. Top Energy Impact Processes (Estimated from CPU + Package Idle Wakeups)
            VStack(alignment: .leading, spacing: 6) {
                HStack {
                    Text("高能耗进程（CPU + 唤醒估算）")
                        .font(.system(size: 12, weight: .semibold))
                    Spacer()
                    Text("点击右侧退出")
                        .font(.system(size: 10.5))
                        .foregroundStyle(.secondary)
                }

                if coordinator.topProcesses.isEmpty {
                    Text("正在采样进程能耗增量…")
                        .font(.system(size: 11))
                        .foregroundStyle(.secondary)
                        .padding(.vertical, 4)
                } else {
                    ForEach(coordinator.topProcesses) { item in
                        HStack(spacing: 8) {
                            Image(systemName: item.isAppBundle ? "app.badge" : "terminal")
                                .font(.system(size: 11))
                                .foregroundStyle(.secondary)
                                .frame(width: 14)

                            Text(item.name)
                                .font(.system(size: 11.5))
                                .lineLimit(1)

                            Spacer()

                            Text(String(format: "CPU %.1f%%", item.cpuPercent))
                                .font(.system(size: 11).monospacedDigit())
                                .foregroundStyle(.secondary)

                            Button {
                                coordinator.quitProcess(item)
                            } label: {
                                Image(systemName: "xmark.circle")
                                    .font(.system(size: 12))
                                    .foregroundStyle(.secondary)
                            }
                            .buttonStyle(.plain)
                            .help("请求退出 \(item.name) (PID \(item.pid))")
                            .accessibilityLabel("退出 \(item.name)")
                        }
                        .padding(.vertical, 1.5)
                    }
                }
            }
        }
        .onAppear { coordinator.setProcessTabVisible(true) }
        .onDisappear { coordinator.setProcessTabVisible(false) }
    }

    private func statBlock(title: String, value: String, alignTrailing: Bool = false) -> some View {
        VStack(alignment: alignTrailing ? .trailing : .leading, spacing: 2) {
            Text(title)
                .font(.system(size: 10.5))
                .foregroundStyle(.secondary)
            Text(value)
                .font(.system(size: 12.5, weight: .semibold).monospacedDigit())
        }
    }

    private func healthSparkPlot(records: [BatteryHealthRecord]) -> some View {
        GeometryReader { geo in
            let vals = records.map(\.healthPercent)
            let minV = max(50, (vals.min() ?? 90) - 1.5)
            let maxV = min(110, (vals.max() ?? 100) + 1.5)
            let span = max(1.0, maxV - minV)

            Canvas { ctx, size in
                guard records.count >= 2 else { return }
                var line = Path()
                for (i, rec) in records.enumerated() {
                    let x = size.width * CGFloat(i) / CGFloat(records.count - 1)
                    let norm = (rec.healthPercent - minV) / span
                    let y = size.height - (CGFloat(norm) * (size.height - 6) + 3)
                    if i == 0 { line.move(to: CGPoint(x: x, y: y)) }
                    else { line.addLine(to: CGPoint(x: x, y: y)) }
                }
                ctx.stroke(line, with: .color(.green.opacity(0.85)), lineWidth: 1.5)
            }
        }
    }
}
