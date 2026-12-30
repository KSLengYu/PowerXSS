import Foundation

public enum ChargeControlEngineMode: String, Codable, CaseIterable, Sendable {
    /// Uses privileged SMC daemon (CHTE / CHIE / ACLC) for 20–100% custom limit, sailing, auto-discharge, heat protection, MagSafe LED.
    case hardwareSMC
    /// Uses zero-privilege macOS 26.4+ PowerUI native charge limit (80–100% in 5% steps).
    case nativeSystem
}

public enum MagSafeLEDPolicy: String, Codable, CaseIterable, Sendable {
    case systemAuto      // Do not touch ACLC (or reset to 0x00)
    case reflectLimit    // Green when paused at limit, Amber when actively charging, Blink on overheat
    case alwaysOff       // Stealth mode (0x01)
}

public enum SystemEnergyMode: String, Codable, CaseIterable, Sendable {
    case lowPower = "low"
    case automatic = "auto"
    case highPower = "high"

    public var title: String {
        switch self {
        case .lowPower: return "低电量"
        case .automatic: return "自动"
        case .highPower: return "高性能"
        }
    }
}

public struct ChargePolicyConfig: Codable, Equatable, Sendable {
    public var enabled: Bool = true
    public var engineMode: ChargeControlEngineMode = .hardwareSMC
    public var targetLimit: Int = 80                // 20...100 (or 80...100 for nativeSystem)
    public var sailingEnabled: Bool = true
    public var sailingDropPercent: Int = 5          // 2...15% hysteresis below targetLimit
    public var autoDischargeAboveLimit: Bool = false
    public var allowClamshellDischarge: Bool = false
    public var preventSleepUntilLimit: Bool = false

    public var heatProtectionEnabled: Bool = true
    public var heatPauseTempC: Double = 39.0        // 32...48°C
    public var heatResumeHysteresisC: Double = 3.0

    // Third-party adapter thermal pacer (bypass cooling + load-aware shedding + auto throttle learning)
    public var chargerThermalPacerEnabled: Bool = false
    public var chargerPacerThirdPartyOnly: Bool = true
    public var chargerPacerSafeWatts: Int = 45      // 30...70W sustained safe steady-state wattage
    public var chargerPacerAllowAdapterRest: Bool = false

    public var useHardwarePercent: Bool = false
    public var magSafePolicy: MagSafeLEDPolicy = .reflectLimit
    public var releaseOnQuit: Bool = false

    // Menu bar display customization
    public var menuShowPercent: Bool = true
    public var menuShowWatts: Bool = true
    public var menuShowTemp: Bool = false
    public var menuShowECMode: Bool = false

    // Persisted Legion fallback intent (only used if com.kslengyu.legion-conservation daemon is absent)
    public var legionWantedConservation: Bool? = nil

    public init() {}

    public init(from decoder: Decoder) throws {
        let c = try decoder.container(keyedBy: CodingKeys.self)
        let d = ChargePolicyConfig()
        enabled = try c.decodeIfPresent(Bool.self, forKey: .enabled) ?? d.enabled
        engineMode = try c.decodeIfPresent(ChargeControlEngineMode.self, forKey: .engineMode) ?? d.engineMode
        targetLimit = try c.decodeIfPresent(Int.self, forKey: .targetLimit) ?? d.targetLimit
        sailingEnabled = try c.decodeIfPresent(Bool.self, forKey: .sailingEnabled) ?? d.sailingEnabled
        sailingDropPercent = try c.decodeIfPresent(Int.self, forKey: .sailingDropPercent) ?? d.sailingDropPercent
        autoDischargeAboveLimit = try c.decodeIfPresent(Bool.self, forKey: .autoDischargeAboveLimit) ?? d.autoDischargeAboveLimit
        allowClamshellDischarge = try c.decodeIfPresent(Bool.self, forKey: .allowClamshellDischarge) ?? d.allowClamshellDischarge
        preventSleepUntilLimit = try c.decodeIfPresent(Bool.self, forKey: .preventSleepUntilLimit) ?? d.preventSleepUntilLimit
        heatProtectionEnabled = try c.decodeIfPresent(Bool.self, forKey: .heatProtectionEnabled) ?? d.heatProtectionEnabled
        heatPauseTempC = try c.decodeIfPresent(Double.self, forKey: .heatPauseTempC) ?? d.heatPauseTempC
        heatResumeHysteresisC = try c.decodeIfPresent(Double.self, forKey: .heatResumeHysteresisC) ?? d.heatResumeHysteresisC
        chargerThermalPacerEnabled = try c.decodeIfPresent(Bool.self, forKey: .chargerThermalPacerEnabled) ?? d.chargerThermalPacerEnabled
        chargerPacerThirdPartyOnly = try c.decodeIfPresent(Bool.self, forKey: .chargerPacerThirdPartyOnly) ?? d.chargerPacerThirdPartyOnly
        chargerPacerSafeWatts = try c.decodeIfPresent(Int.self, forKey: .chargerPacerSafeWatts) ?? d.chargerPacerSafeWatts
        chargerPacerAllowAdapterRest = try c.decodeIfPresent(Bool.self, forKey: .chargerPacerAllowAdapterRest) ?? d.chargerPacerAllowAdapterRest
        useHardwarePercent = try c.decodeIfPresent(Bool.self, forKey: .useHardwarePercent) ?? d.useHardwarePercent
        magSafePolicy = try c.decodeIfPresent(MagSafeLEDPolicy.self, forKey: .magSafePolicy) ?? d.magSafePolicy
        releaseOnQuit = try c.decodeIfPresent(Bool.self, forKey: .releaseOnQuit) ?? d.releaseOnQuit
        menuShowPercent = try c.decodeIfPresent(Bool.self, forKey: .menuShowPercent) ?? d.menuShowPercent
        menuShowWatts = try c.decodeIfPresent(Bool.self, forKey: .menuShowWatts) ?? d.menuShowWatts
        menuShowTemp = try c.decodeIfPresent(Bool.self, forKey: .menuShowTemp) ?? d.menuShowTemp
        menuShowECMode = try c.decodeIfPresent(Bool.self, forKey: .menuShowECMode) ?? d.menuShowECMode
        legionWantedConservation = try c.decodeIfPresent(Bool.self, forKey: .legionWantedConservation)
    }

    public var resumeThreshold: Int {
        let drop = sailingEnabled ? max(1, min(20, sailingDropPercent)) : 1
        return max(15, targetLimit - drop)
    }
}

// MARK: - Active Runtime State of Charge Controller
public enum ActivePowerAction: Equatable, Sendable {
    case monitoringOnly
    case onBattery
    case chargingToLimit(target: Int)
    case holdingAtLimit(target: Int, resumeAt: Int)
    case autoDischargingToLimit(target: Int)
    case manualTopUpToFull
    case manualForceDischarge(floor: Int)
    case heatPaused(tempC: Double, resumeBelowC: Double)
    case chargerThermalCooling(ratedW: Int, heatPercent: Int, loadShed: Bool, adapterRest: Bool, etaSeconds: Int?)
    case calibrating(step: CalibrationStep)
    case nativeSystemManaged(limit: Int)
    case legionConservationHolding
    case legionConservationCharging
    case legionRapidCharging
    case legionNormalCharging
    case legionBatteryDischarging

    public var shortLabel: String {
        switch self {
        case .monitoringOnly:
            return "仅监控分流"
        case .onBattery:
            return "电池供电中"
        case .chargingToLimit(let t):
            return "正在充至 \(t)%"
        case .holdingAtLimit(let t, _):
            return "旁路直供 · 维持 \(t)%"
        case .autoDischargingToLimit(let t):
            return "插电放电至 \(t)%"
        case .manualTopUpToFull:
            return "临时充满至 100%"
        case .manualForceDischarge(let f):
            return "强制电池供电 (底线 \(f)%)"
        case .heatPaused(let temp, _):
            return String(format: "过热暂停充电 (%.1f°C)", temp)
        case .chargerThermalCooling(_, _, let loadShed, let adapterRest, let eta):
            if adapterRest {
                if let eta, eta > 0 {
                    return "借电池给充电头降温 · 约 \(eta)s 后切回"
                }
                return "借电池给充电头降温中"
            }
            if loadShed {
                return "电脑高负载 · 暂不充电池"
            }
            if let eta, eta > 0 {
                return "充电头散热中 · 约 \(eta)s 后继续充"
            }
            return "充电头散热中 · 仅主板供电"
        case .calibrating(let step):
            return "电池校准 · \(step.title)"
        case .nativeSystemManaged(let l):
            return l < 100 ? "系统原生上限 \(l)%" : "系统自由充电"
        case .legionConservationHolding:
            return "养护模式 · 旁路停充"
        case .legionConservationCharging:
            return "养护模式 · 充电中"
        case .legionRapidCharging:
            return "快速充电中"
        case .legionNormalCharging:
            return "正常充电中"
        case .legionBatteryDischarging:
            return "电池供电中"
        }
    }
}

// MARK: - Third-Party Charger Thermal Pacer Models
public struct LearnedChargerProfile: Codable, Equatable, Sendable {
    public var key: String
    public var peakWatts: Int
    public var lastThrottledToWatts: Int
    public var throttleCount: Int
    public var budgetMultiplier: Double
    public var safeWattsMultiplier: Double
    public var lastThrottleDate: Date

    public init(
        key: String,
        peakWatts: Int,
        lastThrottledToWatts: Int,
        throttleCount: Int,
        budgetMultiplier: Double = 1.0,
        safeWattsMultiplier: Double = 1.0,
        lastThrottleDate: Date
    ) {
        self.key = key
        self.peakWatts = peakWatts
        self.lastThrottledToWatts = lastThrottledToWatts
        self.throttleCount = throttleCount
        self.budgetMultiplier = max(0.40, min(1.0, budgetMultiplier))
        self.safeWattsMultiplier = max(0.75, min(1.0, safeWattsMultiplier))
        self.lastThrottleDate = lastThrottleDate
    }
}

public enum ChargerCoolingReason: String, Equatable, Sendable {
    case none
    case thermalBudget
    case loadShed
    case adapterThrottled
    case adapterRest
}

public struct ChargerPacerRuntimeState: Equatable, Sendable {
    public var active: Bool = false
    public var isCooling: Bool = false
    public var coolingReason: ChargerCoolingReason = .none
    public var heatRatio: Double = 0
    public var sessionPeakWatts: Int = 0
    public var sessionAdapterKey: String = ""
    public var effectiveSafeWatts: Double = 45.0
    public var effectiveBudgetMultiplier: Double = 1.0
    public var learnedThrottleCount: Int = 0
    public var isAdapterThrottledNow: Bool = false
    public var isHeating: Bool = false
    public var estimatedSecondsToSwitch: Int? = nil
    public var isEmergencyBypass: Bool = false
    public var isAdapterResting: Bool = false

    public init(
        active: Bool = false,
        isCooling: Bool = false,
        coolingReason: ChargerCoolingReason = .none,
        heatRatio: Double = 0,
        sessionPeakWatts: Int = 0,
        sessionAdapterKey: String = "",
        effectiveSafeWatts: Double = 45.0,
        effectiveBudgetMultiplier: Double = 1.0,
        learnedThrottleCount: Int = 0,
        isAdapterThrottledNow: Bool = false,
        isHeating: Bool = false,
        estimatedSecondsToSwitch: Int? = nil,
        isEmergencyBypass: Bool = false,
        isAdapterResting: Bool = false
    ) {
        self.active = active
        self.isCooling = isCooling
        self.coolingReason = coolingReason
        self.heatRatio = heatRatio
        self.sessionPeakWatts = sessionPeakWatts
        self.sessionAdapterKey = sessionAdapterKey
        self.effectiveSafeWatts = effectiveSafeWatts
        self.effectiveBudgetMultiplier = effectiveBudgetMultiplier
        self.learnedThrottleCount = learnedThrottleCount
        self.isAdapterThrottledNow = isAdapterThrottledNow
        self.isHeating = isHeating
        self.estimatedSecondsToSwitch = estimatedSecondsToSwitch
        self.isEmergencyBypass = isEmergencyBypass
        self.isAdapterResting = isAdapterResting
    }

    public var heatPercent: Int {
        max(0, min(100, Int((heatRatio * 100.0).rounded())))
    }

    public var loadShedExitWatts: Int {
        max(24, Int((effectiveSafeWatts - 8.0).rounded()))
    }
}

// MARK: - 5-Stage Automatic Battery Calibration State Machine
public enum CalibrationStep: Codable, Equatable, Sendable {
    case chargeToFull
    case soakAtFull(until: Date)
    case dischargeToLow(targetPercent: Int)
    case restAtLow(until: Date)
    case rechargeToLimit(targetPercent: Int)

    public var stepIndex: Int {
        switch self {
        case .chargeToFull: return 1
        case .soakAtFull: return 2
        case .dischargeToLow: return 3
        case .restAtLow: return 4
        case .rechargeToLimit: return 5
        }
    }

    public var title: String {
        switch self {
        case .chargeToFull: return "第 1/5 步：充至 100%"
        case .soakAtFull: return "第 2/5 步：满电恒压保持"
        case .dischargeToLow(let p): return "第 3/5 步：插电放电至 \(p)%"
        case .restAtLow: return "第 4/5 步：低电量静置稳定"
        case .rechargeToLimit(let p): return "第 5/5 步：回充至 \(p)%"
        }
    }
}

// MARK: - Schedules
public enum ScheduleActionType: String, Codable, CaseIterable, Identifiable, Sendable {
    case setLimit
    case topUpOnce
    case startCalibration

    public var id: String { rawValue }
    public var label: String {
        switch self {
        case .setLimit: return "切换充电上限"
        case .topUpOnce: return "临时充满 100%"
        case .startCalibration: return "启动电池校准"
        }
    }
}

public struct ChargeScheduleRule: Codable, Identifiable, Equatable, Sendable {
    public var id: UUID = UUID()
    public var enabled: Bool = true
    public var hour: Int = 8            // 0...23
    public var minute: Int = 30         // 0...59
    /// ISO weekdays: 1 = Monday ... 7 = Sunday
    public var weekdays: Set<Int> = [1, 2, 3, 4, 5]
    public var action: ScheduleActionType = .setLimit
    public var limitValue: Int = 80
    public var lastTriggeredDayKey: String? = nil

    public init(
        id: UUID = UUID(),
        enabled: Bool = true,
        hour: Int = 8,
        minute: Int = 30,
        weekdays: Set<Int> = [1, 2, 3, 4, 5],
        action: ScheduleActionType = .setLimit,
        limitValue: Int = 80
    ) {
        self.id = id
        self.enabled = enabled
        self.hour = hour
        self.minute = minute
        self.weekdays = weekdays
        self.action = action
        self.limitValue = limitValue
    }

    public var timeString: String {
        String(format: "%02d:%02d", hour, minute)
    }
}

// MARK: - Long-Term Health History Record & Process Energy Item
public struct BatteryHealthRecord: Identifiable, Equatable, Sendable {
    public let id: Int64
    public let timestamp: Date
    public let cycleCount: Int
    public let rawMaxMAH: Int
    public let designMAH: Int
    public let healthPercent: Double
    public let maxTempC: Double
}

public struct ProcessEnergyItem: Identifiable, Equatable, Sendable {
    public var id: Int32 { pid }
    public let pid: Int32
    public let name: String
    public let cpuPercent: Double
    public let energyScore: Double
    public let isAppBundle: Bool
}
