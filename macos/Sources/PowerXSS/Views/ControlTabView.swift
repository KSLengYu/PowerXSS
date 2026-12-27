import SwiftUI

/// Primary Charge Limit, Sailing Mode, Discharge, Heat Protection, MagSafe LED, and Energy Mode controls.
public struct ControlTabView: View {
    @ObservedObject public var coordinator: ChargeCoordinator

    public init(coordinator: ChargeCoordinator) {
        self.coordinator = coordinator
    }

    private var isHardwareEngine: Bool {
        coordinator.config.engineMode == .hardwareSMC
    }

    public var body: some View {
        VStack(alignment: .leading, spacing: 11) {
            // 1. Engine Mode Selector (compact neutral pills — zero clipping, zero loud blue)
            HStack {
                Text("控制引擎")
                    .font(.system(size: 12, weight: .medium))
                    .foregroundStyle(.secondary)
                Spacer()
                NeutralSegmentedControl(
                    options: [
                        (.hardwareSMC, "硬件 SMC"),
                        (.nativeSystem, "系统原生")
                    ],
                    selection: $coordinator.config.engineMode,
                    compact: true
                )
                .frame(width: 162)
            }

            // Show helper install / legacy migration prompt when Hardware SMC engine lacks an up-to-date daemon
            if isHardwareEngine && (!coordinator.helperStatus.isInstalledAndRunning || coordinator.helperStatus.needsUpgrade) {
                let legacy = coordinator.helperStatus.usingLegacyPowerVeinHelper
                let upgrading = coordinator.helperStatus.needsUpgrade
                let message = legacy
                    ? "检测到旧版 PowerVein 守护进程，点此一键迁移至 PowerXSS"
                    : (upgrading ? "检测到旧版守护组件 (v1)，请更新以修复 SMC 通信" : "需安装特权守护组件以写入 SMC 限充与放电键")
                let btnTitle = legacy ? "一键迁移" : (upgrading ? "一键更新 (v2)" : "一键启用")
                HStack(spacing: 8) {
                    Image(systemName: upgrading ? "arrow.triangle.2.circlepath.circle" : "lock.shield")
                        .font(.system(size: 13))
                        .foregroundStyle(.orange)
                    Text(message)
                        .font(.system(size: 11))
                        .foregroundStyle(.secondary)
                        .lineLimit(2)
                    Spacer(minLength: 4)
                    Button(btnTitle) {
                        coordinator.installHelper()
                    }
                    .buttonStyle(.borderedProminent)
                    .controlSize(.small)
                }
                .padding(.horizontal, 10)
                .padding(.vertical, 7)
                .background(
                    RoundedRectangle(cornerRadius: 8, style: .continuous)
                        .fill(Color.orange.opacity(0.12))
                )
            }

            Divider().opacity(0.5)

            // 2. Charge Limit Control
            VStack(alignment: .leading, spacing: 6) {
                HStack {
                    Toggle("启用充电上限", isOn: $coordinator.config.enabled)
                        .toggleStyle(.switch)
                        .controlSize(.small)
                        .font(.system(size: 12.5, weight: .medium))

                    Text(isHardwareEngine ? "20–100%" : "80–100%")
                        .font(.system(size: 10.5).monospacedDigit())
                        .foregroundStyle(.secondary)

                    Spacer()

                    Text("\(effectiveTargetDisplay)%")
                        .font(.system(size: 15, weight: .semibold).monospacedDigit())
                        .foregroundStyle(coordinator.config.enabled ? .primary : .secondary)
                }

                if isHardwareEngine {
                    Slider(
                        value: Binding(
                            get: { Double(coordinator.config.targetLimit) },
                            set: { coordinator.config.targetLimit = Int($0.rounded()) }
                        ),
                        in: 20...100,
                        step: 1
                    )
                    .disabled(!coordinator.config.enabled)

                    HStack(spacing: 5) {
                        ForEach([50, 60, 70, 80, 90, 100], id: \.self) { preset in
                            presetPill(preset)
                        }
                    }
                } else {
                    HStack(spacing: 5) {
                        ForEach(coordinator.nativeChargeStatus.steps, id: \.self) { step in
                            presetPill(step)
                        }
                    }
                    if !coordinator.nativeChargeStatus.supported {
                        Text(coordinator.nativeChargeStatus.error ?? "当前系统不支持原生充电上限，请在上方切至硬件 SMC 引擎。")
                            .font(.system(size: 11))
                            .foregroundStyle(.red)
                    }
                }
            }

            // 3. Hardware SMC Protection Features
            if isHardwareEngine {
                Divider().opacity(0.5)

                VStack(spacing: 7) {
                    HStack {
                        Toggle("航行模式", isOn: $coordinator.config.sailingEnabled)
                            .toggleStyle(.checkbox)
                            .font(.system(size: 12))
                        Spacer()
                        Stepper(value: $coordinator.config.sailingDropPercent, in: 2...15) {
                            Text("回充点 \(coordinator.config.resumeThreshold)% (-\(coordinator.config.sailingDropPercent)%)")
                                .font(.system(size: 11.5).monospacedDigit())
                                .foregroundStyle(coordinator.config.sailingEnabled ? .primary : .secondary)
                        }
                        .controlSize(.small)
                        .disabled(!coordinator.config.sailingEnabled)
                    }

                    HStack {
                        Toggle("高于上限自动放电", isOn: $coordinator.config.autoDischargeAboveLimit)
                            .toggleStyle(.checkbox)
                            .font(.system(size: 12))
                        Spacer()
                        if coordinator.config.autoDischargeAboveLimit {
                            Toggle("允许合盖放电", isOn: $coordinator.config.allowClamshellDischarge)
                                .toggleStyle(.checkbox)
                                .font(.system(size: 11.5))
                                .foregroundStyle(.secondary)
                        }
                    }

                    HStack {
                        Toggle("高温停充保护", isOn: $coordinator.config.heatProtectionEnabled)
                            .toggleStyle(.checkbox)
                            .font(.system(size: 12))
                        Spacer()
                        Stepper(value: $coordinator.config.heatPauseTempC, in: 33...46, step: 1) {
                            Text(String(format: "≥ %.0f°C 停充", coordinator.config.heatPauseTempC))
                                .font(.system(size: 11.5).monospacedDigit())
                                .foregroundStyle(coordinator.config.heatProtectionEnabled ? .primary : .secondary)
                        }
                        .controlSize(.small)
                        .disabled(!coordinator.config.heatProtectionEnabled)
                    }

                    HStack {
                        Toggle("达上限前防休眠", isOn: $coordinator.config.preventSleepUntilLimit)
                            .toggleStyle(.checkbox)
                            .font(.system(size: 12))
                        Spacer()
                        Toggle("按硬件真实电量", isOn: $coordinator.config.useHardwarePercent)
                            .toggleStyle(.checkbox)
                            .font(.system(size: 12))
                    }
                }

                Divider().opacity(0.5)

                // 4. MagSafe LED & System Energy Mode
                VStack(spacing: 7) {
                    HStack {
                        Text("MagSafe 指示灯")
                            .font(.system(size: 12))
                            .foregroundStyle(.secondary)
                        Spacer()
                        Picker("MagSafe 指示灯", selection: $coordinator.config.magSafePolicy) {
                            Text("跟随上限(绿/橙)").tag(MagSafeLEDPolicy.reflectLimit)
                            Text("系统默认").tag(MagSafeLEDPolicy.systemAuto)
                            Text("常灭").tag(MagSafeLEDPolicy.alwaysOff)
                        }
                        .labelsHidden()
                        .controlSize(.small)
                        .frame(width: 150)
                    }

                    HStack {
                        let modes: [SystemEnergyMode] = coordinator.supportsHighPowerMode ? SystemEnergyMode.allCases : [.lowPower, .automatic]
                        Text("系统电源模式")
                            .font(.system(size: 12))
                            .foregroundStyle(.secondary)
                        Spacer()
                        NeutralSegmentedControl(
                            options: modes.map { ($0, $0.title) },
                            selection: Binding(
                                get: { coordinator.energyMode },
                                set: { coordinator.applyEnergyMode($0) }
                            ),
                            compact: true
                        )
                        .frame(width: coordinator.supportsHighPowerMode ? 176 : 124)
                    }
                }
            }
        }
    }

    private var effectiveTargetDisplay: Int {
        if isHardwareEngine {
            return coordinator.config.targetLimit
        }
        return max(80, min(100, ((coordinator.config.targetLimit + 2) / 5) * 5))
    }

    private func presetPill(_ value: Int) -> some View {
        let active = effectiveTargetDisplay == value && coordinator.config.enabled
        return Button {
            coordinator.config.enabled = true
            coordinator.config.targetLimit = value
        } label: {
            Text("\(value)%")
                .font(.system(size: 11, weight: active ? .semibold : .regular).monospacedDigit())
                .foregroundStyle(active ? Color.accentColor : .secondary)
                .frame(maxWidth: .infinity)
                .padding(.vertical, 4)
                .background(
                    RoundedRectangle(cornerRadius: 6, style: .continuous)
                        .fill(active ? Color.accentColor.opacity(0.16) : Color.primary.opacity(0.05))
                )
        }
        .buttonStyle(.plain)
    }
}
