import AppKit
import SwiftUI

/// Menu bar readout toggles, startup behavior, SMC register capability transparency, and clean helper uninstaller.
public struct SettingsTabView: View {
    @ObservedObject public var coordinator: ChargeCoordinator

    public init(coordinator: ChargeCoordinator) {
        self.coordinator = coordinator
    }

    public var body: some View {
        VStack(alignment: .leading, spacing: 11) {
            // 1. Menu Bar Readout Customization
            VStack(alignment: .leading, spacing: 6) {
                Text("菜单栏显示项")
                    .font(.system(size: 12, weight: .semibold))
                HStack(spacing: 14) {
                    Toggle("电量 (%)", isOn: $coordinator.config.menuShowPercent)
                        .toggleStyle(.checkbox)
                        .font(.system(size: 12))
                    Toggle("实时瓦数 (W)", isOn: $coordinator.config.menuShowWatts)
                        .toggleStyle(.checkbox)
                        .font(.system(size: 12))
                    Toggle("温度 (°C)", isOn: $coordinator.config.menuShowTemp)
                        .toggleStyle(.checkbox)
                        .font(.system(size: 12))
                }
            }

            Divider().opacity(0.5)

            // 2. Lifecycle & Safety Behavior
            VStack(alignment: .leading, spacing: 6) {
                HStack {
                    Toggle(
                        "登录时自动启动 PowerXSS",
                        isOn: Binding(
                            get: { coordinator.launchAtLoginEnabled },
                            set: { coordinator.setLaunchAtLogin($0) }
                        )
                    )
                    .toggleStyle(.checkbox)
                    .font(.system(size: 12))
                    Spacer()
                }

                HStack {
                    Toggle("退出应用时自动解除硬件限充锁定", isOn: $coordinator.config.releaseOnQuit)
                        .toggleStyle(.checkbox)
                        .font(.system(size: 12))
                    Spacer()
                }
            }

            Divider().opacity(0.5)

            // 3. Hardware & Privileged Helper Diagnostics (SF Mono strictly for technical registers)
            VStack(alignment: .leading, spacing: 5) {
                HStack {
                    Text("底层驱动通道诊断")
                        .font(.system(size: 12, weight: .semibold))
                    Spacer()
                    let hs = coordinator.helperStatus
                    Circle()
                        .fill(hs.needsUpgrade ? Color.orange : (hs.isInstalledAndRunning ? Color.green : Color.secondary.opacity(0.45)))
                        .frame(width: 7, height: 7)
                    Text(hs.usingLegacyPowerVeinHelper ? "旧版 PowerVein Helper" : (hs.needsUpgrade ? "Helper 需更新 (v1)" : (hs.isInstalledAndRunning ? "Helper 运行中 (\(hs.version))" : "Helper 未安装")))
                        .font(.system(size: 11))
                        .foregroundStyle(.secondary)
                }

                let hs = coordinator.helperStatus
                let nat = coordinator.nativeChargeStatus
                Text(
                    "CHTE:\(hs.chargeCap)  CHIE:\(hs.adapterCap)  ACLC:\(hs.ledCap)  PowerUI:\(nat.supported ? "\(nat.limit)%" : "n/a")"
                )
                .font(.system(size: 10.5, design: .monospaced))
                .foregroundStyle(.secondary)

                HStack(spacing: 8) {
                    if hs.needsUpgrade {
                        Button(hs.usingLegacyPowerVeinHelper ? "一键迁移" : "一键更新 (v2)") {
                            coordinator.installHelper()
                        }
                        .buttonStyle(.borderedProminent)
                        .controlSize(.small)
                        Button("重置并卸载") {
                            coordinator.uninstallHelperAndReset()
                        }
                        .controlSize(.small)
                    } else if hs.isInstalledAndRunning {
                        Button("重置并卸载特权组件") {
                            coordinator.uninstallHelperAndReset()
                        }
                        .controlSize(.small)
                    } else {
                        Button("安装特权守护组件") {
                            coordinator.installHelper()
                        }
                        .controlSize(.small)
                    }

                    Spacer()

                    Button("退出 PowerXSS") {
                        NSApplication.shared.terminate(nil)
                    }
                    .controlSize(.small)
                }
                .padding(.top, 2)
            }
        }
    }
}
