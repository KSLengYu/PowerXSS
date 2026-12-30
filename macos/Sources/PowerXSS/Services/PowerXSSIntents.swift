import AppIntents
import Foundation

public struct SetPowerXSSLimitIntent: AppIntent {
    public static let title: LocalizedStringResource = "设置充电上限"
    public static let description = IntentDescription("将 PowerXSS 的电池充电上限设置为指定百分比（20%–100%）。")

    @Parameter(title: "充电上限 (%)", default: 80, controlStyle: .field, inclusiveRange: (20, 100))
    public var limit: Int

    public init() {}

    @MainActor
    public func perform() async throws -> some IntentResult & ProvidesDialog {
        let clamped = max(20, min(100, limit))
        let coord = ChargeCoordinator.shared
        coord.config.enabled = true
        coord.config.targetLimit = clamped
        return .result(dialog: "已将 PowerXSS 充电上限设为 \(clamped)%。")
    }
}

public struct TogglePowerXSSTopUpIntent: AppIntent {
    public static let title: LocalizedStringResource = "切换临时充满 100%"
    public static let description = IntentDescription("开启或关闭一次性的「临时充满至 100%」模式。")

    @Parameter(title: "开启临时充满", default: true)
    public var enable: Bool

    public init() {}

    @MainActor
    public func perform() async throws -> some IntentResult & ProvidesDialog {
        let coord = ChargeCoordinator.shared
        if coord.manualTopUpActive != enable {
            coord.toggleTopUp()
        }
        let msg = coord.manualTopUpActive ? "已开启临时充满至 100%。" : "已恢复日常充电上限保护。"
        return .result(dialog: IntentDialog(stringLiteral: msg))
    }
}

public struct TogglePowerXSSDischargeIntent: AppIntent {
    public static let title: LocalizedStringResource = "切换强制电池供电"
    public static let description = IntentDescription("在插电状态下强制改用电池放电（低至 15% 安全底线自动恢复）。")

    @Parameter(title: "开启强制放电", default: true)
    public var enable: Bool

    public init() {}

    @MainActor
    public func perform() async throws -> some IntentResult & ProvidesDialog {
        let coord = ChargeCoordinator.shared
        if coord.manualForceDischargeActive != enable {
            coord.toggleForceDischarge()
        }
        let msg = coord.manualForceDischargeActive ? "已切换为强制电池放电模式。" : "已停止强制放电并恢复适配器供电。"
        return .result(dialog: IntentDialog(stringLiteral: msg))
    }
}

public struct GetPowerXSSStatusIntent: AppIntent {
    public static let title: LocalizedStringResource = "获取实时功耗与电池状态"
    public static let description = IntentDescription("读取当前 Mac 的电量、适配器输入功率、系统总功耗、芯片/屏幕分流及电池温度。")

    public init() {}

    @MainActor
    public func perform() async throws -> some IntentResult & ReturnsValue<String> & ProvidesDialog {
        let coord = ChargeCoordinator.shared
        await coord.refreshNowAsync(fullTelemetry: true)
        let s = coord.snapshot
        let summary = String(
            format: "电量 %d%% (硬件 %.1f%%) · 状态：%@ · 输入 %.1fW · 系统 %.1fW (芯片 %.1fW / 屏幕 %.1fW) · 温度 %.1f°C",
            s.uiPercent,
            s.hardwarePercent,
            coord.activeAction.shortLabel,
            s.adapterInputW,
            s.systemLoadW,
            s.soc.effectiveChipW,
            s.displayW,
            s.batteryTempC
        )
        return .result(value: summary, dialog: IntentDialog(stringLiteral: summary))
    }
}

public struct PowerXSSShortcutsProvider: AppShortcutsProvider {
    public static var appShortcuts: [AppShortcut] {
        AppShortcut(
            intent: SetPowerXSSLimitIntent(),
            phrases: [
                "用 \(.applicationName) 设置充电上限",
                "修改 \(.applicationName) 电池上限"
            ],
            shortTitle: "设置充电上限",
            systemImageName: "battery.75percent"
        )
        AppShortcut(
            intent: TogglePowerXSSTopUpIntent(),
            phrases: [
                "用 \(.applicationName) 临时充满电池"
            ],
            shortTitle: "临时充满 100%",
            systemImageName: "bolt.batteryblock"
        )
        AppShortcut(
            intent: GetPowerXSSStatusIntent(),
            phrases: [
                "查看 \(.applicationName) 实时功率分流"
            ],
            shortTitle: "查看实时功率分流",
            systemImageName: "point.3.connected.trianglepath.dotted"
        )
    }
}
