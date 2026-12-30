import AppKit
import Combine
import CoreGraphics
import Foundation
import IOKit.pwr_mgt
import ServiceManagement

// MARK: - Pure Testable Charge Policy Decision Engine
public struct PolicyDecisionInput: Equatable, Sendable {
    public var config: ChargePolicyConfig
    public var percent: Int
    public var tempC: Double
    public var cableAttached: Bool
    public var isClamshell: Bool
    public var wasHoldingAtLimit: Bool
    public var wasHeatPaused: Bool
    public var manualTopUp: Bool
    public var manualForceDischarge: Bool
    public var chargerPacerCooling: Bool
    public var chargerPacerLoadShed: Bool
    public var chargerPacerAdapterRest: Bool
    public var chargerPacerHeatPercent: Int
    public var chargerPacerEtaSeconds: Int?
    public var adapterRatedWatts: Int
    public var calibrationStep: CalibrationStep?
    public var now: Date

    public init(
        config: ChargePolicyConfig,
        percent: Int,
        tempC: Double,
        cableAttached: Bool,
        isClamshell: Bool = false,
        wasHoldingAtLimit: Bool = false,
        wasHeatPaused: Bool = false,
        manualTopUp: Bool = false,
        manualForceDischarge: Bool = false,
        chargerPacerCooling: Bool = false,
        chargerPacerLoadShed: Bool = false,
        chargerPacerAdapterRest: Bool = false,
        chargerPacerHeatPercent: Int = 0,
        chargerPacerEtaSeconds: Int? = nil,
        adapterRatedWatts: Int = 0,
        calibrationStep: CalibrationStep? = nil,
        now: Date = Date()
    ) {
        self.config = config
        self.percent = percent
        self.tempC = tempC
        self.cableAttached = cableAttached
        self.isClamshell = isClamshell
        self.wasHoldingAtLimit = wasHoldingAtLimit
        self.wasHeatPaused = wasHeatPaused
        self.manualTopUp = manualTopUp
        self.manualForceDischarge = manualForceDischarge
        self.chargerPacerCooling = chargerPacerCooling
        self.chargerPacerLoadShed = chargerPacerLoadShed
        self.chargerPacerAdapterRest = chargerPacerAdapterRest
        self.chargerPacerHeatPercent = chargerPacerHeatPercent
        self.chargerPacerEtaSeconds = chargerPacerEtaSeconds
        self.adapterRatedWatts = adapterRatedWatts
        self.calibrationStep = calibrationStep
        self.now = now
    }
}

public struct PolicyDecisionOutput: Equatable, Sendable {
    public var action: ActivePowerAction
    public var inhibitCharge: Bool
    public var inhibitAdapter: Bool
    public var magSafeLED: Int          // 0=auto, 1=off, 2=green, 3=amber, 4=blink
    public var preventIdleSleep: Bool
    public var nextHoldingLatch: Bool
    public var nextHeatLatch: Bool
    public var clearManualTopUp: Bool
    public var clearManualForceDischarge: Bool
    public var nextCalibrationStep: CalibrationStep?
    public var calibrationCompleted: Bool
}

public enum ChargeDecisionEngine {
    public static let forceDischargeFloor = 15
    public static let chargerPacerEmergencyFloor = ChargerThermalPacer.emergencyBatteryFloorPercent

    public static func decide(_ input: PolicyDecisionInput) -> PolicyDecisionOutput {
        let cfg = input.config

        // Unplugged -> passive monitoring, clear transient adapter states
        if !input.cableAttached {
            return PolicyDecisionOutput(
                action: .onBattery,
                inhibitCharge: false,
                inhibitAdapter: false,
                magSafeLED: 0,
                preventIdleSleep: false,
                nextHoldingLatch: false,
                nextHeatLatch: false,
                clearManualTopUp: true,
                clearManualForceDischarge: true,
                nextCalibrationStep: input.calibrationStep,
                calibrationCompleted: false
            )
        }

        // Helper for MagSafe LED selection
        func resolveLED(isPausedAtTarget: Bool, isOverheated: Bool) -> Int {
            switch cfg.magSafePolicy {
            case .systemAuto: return 0
            case .alwaysOff:  return 1
            case .reflectLimit:
                if isOverheated { return 4 }
                return isPausedAtTarget ? 2 : 3
            }
        }

        // 0. Thermal protection check (applies across normal modes & calibration charging phases)
        let heatResumeBelow = cfg.heatPauseTempC - max(1.0, cfg.heatResumeHysteresisC)
        let overheated: Bool
        if cfg.heatProtectionEnabled && cfg.engineMode == .hardwareSMC {
            if input.wasHeatPaused {
                overheated = input.tempC > heatResumeBelow
            } else {
                overheated = input.tempC >= cfg.heatPauseTempC
            }
        } else {
            overheated = false
        }

        // 1. Calibration 5-Stage State Machine (highest operational priority)
        if let step = input.calibrationStep, cfg.engineMode == .hardwareSMC {
            if overheated {
                return PolicyDecisionOutput(
                    action: .heatPaused(tempC: input.tempC, resumeBelowC: heatResumeBelow),
                    inhibitCharge: true,
                    inhibitAdapter: false,
                    magSafeLED: resolveLED(isPausedAtTarget: false, isOverheated: true),
                    preventIdleSleep: true,
                    nextHoldingLatch: false,
                    nextHeatLatch: true,
                    clearManualTopUp: false,
                    clearManualForceDischarge: false,
                    nextCalibrationStep: step,
                    calibrationCompleted: false
                )
            }

            switch step {
            case .chargeToFull:
                if input.percent >= 100 {
                    let next = CalibrationStep.soakAtFull(until: input.now.addingTimeInterval(45 * 60))
                    return PolicyDecisionOutput(
                        action: .calibrating(step: next),
                        inhibitCharge: false,
                        inhibitAdapter: false,
                        magSafeLED: resolveLED(isPausedAtTarget: true, isOverheated: false),
                        preventIdleSleep: true,
                        nextHoldingLatch: false,
                        nextHeatLatch: false,
                        clearManualTopUp: false,
                        clearManualForceDischarge: false,
                        nextCalibrationStep: next,
                        calibrationCompleted: false
                    )
                }
                return PolicyDecisionOutput(
                    action: .calibrating(step: step),
                    inhibitCharge: false,
                    inhibitAdapter: false,
                    magSafeLED: resolveLED(isPausedAtTarget: false, isOverheated: false),
                    preventIdleSleep: true,
                    nextHoldingLatch: false,
                    nextHeatLatch: false,
                    clearManualTopUp: false,
                    clearManualForceDischarge: false,
                    nextCalibrationStep: step,
                    calibrationCompleted: false
                )

            case .soakAtFull(let until):
                if input.now >= until {
                    let next = CalibrationStep.dischargeToLow(targetPercent: 15)
                    return PolicyDecisionOutput(
                        action: .calibrating(step: next),
                        inhibitCharge: true,
                        inhibitAdapter: true,
                        magSafeLED: resolveLED(isPausedAtTarget: true, isOverheated: false),
                        preventIdleSleep: true,
                        nextHoldingLatch: false,
                        nextHeatLatch: false,
                        clearManualTopUp: false,
                        clearManualForceDischarge: false,
                        nextCalibrationStep: next,
                        calibrationCompleted: false
                    )
                }
                return PolicyDecisionOutput(
                    action: .calibrating(step: step),
                    inhibitCharge: false,
                    inhibitAdapter: false,
                    magSafeLED: resolveLED(isPausedAtTarget: true, isOverheated: false),
                    preventIdleSleep: true,
                    nextHoldingLatch: false,
                    nextHeatLatch: false,
                    clearManualTopUp: false,
                    clearManualForceDischarge: false,
                    nextCalibrationStep: step,
                    calibrationCompleted: false
                )

            case .dischargeToLow(let lowTarget):
                if input.percent <= lowTarget {
                    let next = CalibrationStep.restAtLow(until: input.now.addingTimeInterval(15 * 60))
                    return PolicyDecisionOutput(
                        action: .calibrating(step: next),
                        inhibitCharge: true,
                        inhibitAdapter: false,
                        magSafeLED: resolveLED(isPausedAtTarget: true, isOverheated: false),
                        preventIdleSleep: true,
                        nextHoldingLatch: false,
                        nextHeatLatch: false,
                        clearManualTopUp: false,
                        clearManualForceDischarge: false,
                        nextCalibrationStep: next,
                        calibrationCompleted: false
                    )
                }
                return PolicyDecisionOutput(
                    action: .calibrating(step: step),
                    inhibitCharge: true,
                    inhibitAdapter: true,
                    magSafeLED: resolveLED(isPausedAtTarget: true, isOverheated: false),
                    preventIdleSleep: true,
                    nextHoldingLatch: false,
                    nextHeatLatch: false,
                    clearManualTopUp: false,
                    clearManualForceDischarge: false,
                    nextCalibrationStep: step,
                    calibrationCompleted: false
                )

            case .restAtLow(let until):
                if input.now >= until {
                    let finalTarget = max(20, min(100, cfg.targetLimit))
                    let next = CalibrationStep.rechargeToLimit(targetPercent: finalTarget)
                    return PolicyDecisionOutput(
                        action: .calibrating(step: next),
                        inhibitCharge: false,
                        inhibitAdapter: false,
                        magSafeLED: resolveLED(isPausedAtTarget: false, isOverheated: false),
                        preventIdleSleep: true,
                        nextHoldingLatch: false,
                        nextHeatLatch: false,
                        clearManualTopUp: false,
                        clearManualForceDischarge: false,
                        nextCalibrationStep: next,
                        calibrationCompleted: false
                    )
                }
                return PolicyDecisionOutput(
                    action: .calibrating(step: step),
                    inhibitCharge: true,
                    inhibitAdapter: false,
                    magSafeLED: resolveLED(isPausedAtTarget: true, isOverheated: false),
                    preventIdleSleep: true,
                    nextHoldingLatch: false,
                    nextHeatLatch: false,
                    clearManualTopUp: false,
                    clearManualForceDischarge: false,
                    nextCalibrationStep: step,
                    calibrationCompleted: false
                )

            case .rechargeToLimit(let finalTarget):
                if input.percent >= finalTarget {
                    return PolicyDecisionOutput(
                        action: .holdingAtLimit(target: finalTarget, resumeAt: cfg.resumeThreshold),
                        inhibitCharge: finalTarget < 100,
                        inhibitAdapter: false,
                        magSafeLED: resolveLED(isPausedAtTarget: true, isOverheated: false),
                        preventIdleSleep: false,
                        nextHoldingLatch: true,
                        nextHeatLatch: false,
                        clearManualTopUp: false,
                        clearManualForceDischarge: false,
                        nextCalibrationStep: nil,
                        calibrationCompleted: true
                    )
                }
                return PolicyDecisionOutput(
                    action: .calibrating(step: step),
                    inhibitCharge: false,
                    inhibitAdapter: false,
                    magSafeLED: resolveLED(isPausedAtTarget: false, isOverheated: false),
                    preventIdleSleep: true,
                    nextHoldingLatch: false,
                    nextHeatLatch: false,
                    clearManualTopUp: false,
                    clearManualForceDischarge: false,
                    nextCalibrationStep: step,
                    calibrationCompleted: false
                )
            }
        }

        // 2. Manual Force Discharge
        if input.manualForceDischarge && cfg.engineMode == .hardwareSMC {
            if input.percent <= forceDischargeFloor {
                // Reached safe floor -> exit force discharge automatically
                return PolicyDecisionOutput(
                    action: .chargingToLimit(target: cfg.targetLimit),
                    inhibitCharge: false,
                    inhibitAdapter: false,
                    magSafeLED: resolveLED(isPausedAtTarget: false, isOverheated: false),
                    preventIdleSleep: false,
                    nextHoldingLatch: false,
                    nextHeatLatch: overheated,
                    clearManualTopUp: false,
                    clearManualForceDischarge: true,
                    nextCalibrationStep: nil,
                    calibrationCompleted: false
                )
            }
            let canDischargeInCurrentLidState = !input.isClamshell || cfg.allowClamshellDischarge
            if canDischargeInCurrentLidState {
                return PolicyDecisionOutput(
                    action: .manualForceDischarge(floor: forceDischargeFloor),
                    inhibitCharge: true,
                    inhibitAdapter: true,
                    magSafeLED: resolveLED(isPausedAtTarget: true, isOverheated: false),
                    preventIdleSleep: input.isClamshell,
                    nextHoldingLatch: false,
                    nextHeatLatch: overheated,
                    clearManualTopUp: true,
                    clearManualForceDischarge: false,
                    nextCalibrationStep: nil,
                    calibrationCompleted: false
                )
            }
        }

        let canRestAdapter = input.chargerPacerAdapterRest
            && input.percent > ChargerThermalPacer.adapterRestAbortBatteryPercent
            && (!input.isClamshell || cfg.allowClamshellDischarge)

        // 3. Manual Top Up to 100%
        if input.manualTopUp {
            if overheated {
                return PolicyDecisionOutput(
                    action: .heatPaused(tempC: input.tempC, resumeBelowC: heatResumeBelow),
                    inhibitCharge: true,
                    inhibitAdapter: false,
                    magSafeLED: resolveLED(isPausedAtTarget: false, isOverheated: true),
                    preventIdleSleep: cfg.preventSleepUntilLimit,
                    nextHoldingLatch: false,
                    nextHeatLatch: true,
                    clearManualTopUp: false,
                    clearManualForceDischarge: false,
                    nextCalibrationStep: nil,
                    calibrationCompleted: false
                )
            }
            if input.percent >= 100 {
                // Top-up finished -> remain at 100% passthrough; keep flag while autoDischargeAboveLimit is on so next tick won't reverse-discharge
                let keepTopUp = cfg.enabled && cfg.autoDischargeAboveLimit && cfg.targetLimit < 100
                return PolicyDecisionOutput(
                    action: .holdingAtLimit(target: 100, resumeAt: 95),
                    inhibitCharge: false,
                    inhibitAdapter: false,
                    magSafeLED: resolveLED(isPausedAtTarget: true, isOverheated: false),
                    preventIdleSleep: false,
                    nextHoldingLatch: true,
                    nextHeatLatch: false,
                    clearManualTopUp: !keepTopUp,
                    clearManualForceDischarge: false,
                    nextCalibrationStep: nil,
                    calibrationCompleted: false
                )
            }
            if cfg.engineMode == .hardwareSMC && canRestAdapter {
                return PolicyDecisionOutput(
                    action: .chargerThermalCooling(
                        ratedW: input.adapterRatedWatts,
                        heatPercent: input.chargerPacerHeatPercent,
                        loadShed: false,
                        adapterRest: true,
                        etaSeconds: input.chargerPacerEtaSeconds
                    ),
                    inhibitCharge: true,
                    inhibitAdapter: true,
                    magSafeLED: resolveLED(isPausedAtTarget: false, isOverheated: false),
                    preventIdleSleep: input.isClamshell || cfg.preventSleepUntilLimit,
                    nextHoldingLatch: false,
                    nextHeatLatch: false,
                    clearManualTopUp: false,
                    clearManualForceDischarge: false,
                    nextCalibrationStep: nil,
                    calibrationCompleted: false
                )
            }
            if cfg.engineMode == .hardwareSMC && input.chargerPacerCooling && input.percent > chargerPacerEmergencyFloor {
                return PolicyDecisionOutput(
                    action: .chargerThermalCooling(
                        ratedW: input.adapterRatedWatts,
                        heatPercent: input.chargerPacerHeatPercent,
                        loadShed: input.chargerPacerLoadShed,
                        adapterRest: false,
                        etaSeconds: input.chargerPacerEtaSeconds
                    ),
                    inhibitCharge: true,
                    inhibitAdapter: false,
                    magSafeLED: resolveLED(isPausedAtTarget: false, isOverheated: false),
                    preventIdleSleep: cfg.preventSleepUntilLimit,
                    nextHoldingLatch: false,
                    nextHeatLatch: false,
                    clearManualTopUp: false,
                    clearManualForceDischarge: false,
                    nextCalibrationStep: nil,
                    calibrationCompleted: false
                )
            }
            return PolicyDecisionOutput(
                action: .manualTopUpToFull,
                inhibitCharge: false,
                inhibitAdapter: false,
                magSafeLED: resolveLED(isPausedAtTarget: false, isOverheated: false),
                preventIdleSleep: cfg.preventSleepUntilLimit,
                nextHoldingLatch: false,
                nextHeatLatch: false,
                clearManualTopUp: false,
                clearManualForceDischarge: false,
                nextCalibrationStep: nil,
                calibrationCompleted: false
            )
        }

        // 4. Master charge limit disabled -> keep hardware thermal protections active, otherwise passive monitoring
        if !cfg.enabled {
            if cfg.engineMode == .hardwareSMC {
                if overheated {
                    return PolicyDecisionOutput(
                        action: .heatPaused(tempC: input.tempC, resumeBelowC: heatResumeBelow),
                        inhibitCharge: true,
                        inhibitAdapter: false,
                        magSafeLED: resolveLED(isPausedAtTarget: false, isOverheated: true),
                        preventIdleSleep: false,
                        nextHoldingLatch: false,
                        nextHeatLatch: true,
                        clearManualTopUp: false,
                        clearManualForceDischarge: false,
                        nextCalibrationStep: nil,
                        calibrationCompleted: false
                    )
                }
                if canRestAdapter {
                    return PolicyDecisionOutput(
                        action: .chargerThermalCooling(
                            ratedW: input.adapterRatedWatts,
                            heatPercent: input.chargerPacerHeatPercent,
                            loadShed: false,
                            adapterRest: true,
                            etaSeconds: input.chargerPacerEtaSeconds
                        ),
                        inhibitCharge: true,
                        inhibitAdapter: true,
                        magSafeLED: resolveLED(isPausedAtTarget: false, isOverheated: false),
                        preventIdleSleep: input.isClamshell,
                        nextHoldingLatch: false,
                        nextHeatLatch: false,
                        clearManualTopUp: false,
                        clearManualForceDischarge: false,
                        nextCalibrationStep: nil,
                        calibrationCompleted: false
                    )
                }
                if input.percent < 100 && input.chargerPacerCooling && input.percent > chargerPacerEmergencyFloor {
                    return PolicyDecisionOutput(
                        action: .chargerThermalCooling(
                            ratedW: input.adapterRatedWatts,
                            heatPercent: input.chargerPacerHeatPercent,
                            loadShed: input.chargerPacerLoadShed,
                            adapterRest: false,
                            etaSeconds: input.chargerPacerEtaSeconds
                        ),
                        inhibitCharge: true,
                        inhibitAdapter: false,
                        magSafeLED: resolveLED(isPausedAtTarget: false, isOverheated: false),
                        preventIdleSleep: false,
                        nextHoldingLatch: false,
                        nextHeatLatch: false,
                        clearManualTopUp: false,
                        clearManualForceDischarge: false,
                        nextCalibrationStep: nil,
                        calibrationCompleted: false
                    )
                }
            }
            return PolicyDecisionOutput(
                action: .monitoringOnly,
                inhibitCharge: false,
                inhibitAdapter: false,
                magSafeLED: 0,
                preventIdleSleep: false,
                nextHoldingLatch: false,
                nextHeatLatch: false,
                clearManualTopUp: false,
                clearManualForceDischarge: false,
                nextCalibrationStep: nil,
                calibrationCompleted: false
            )
        }

        // 5. Native macOS 26.4+ System Limit Engine (80..100%)
        if cfg.engineMode == .nativeSystem {
            let nativeLim = max(80, min(100, ((cfg.targetLimit + 2) / 5) * 5))
            return PolicyDecisionOutput(
                action: .nativeSystemManaged(limit: nativeLim),
                inhibitCharge: false,
                inhibitAdapter: false,
                magSafeLED: 0,
                preventIdleSleep: false,
                nextHoldingLatch: false,
                nextHeatLatch: false,
                clearManualTopUp: false,
                clearManualForceDischarge: false,
                nextCalibrationStep: nil,
                calibrationCompleted: false
            )
        }

        // 6. Hardware SMC Engine (20..100%)
        if overheated {
            return PolicyDecisionOutput(
                action: .heatPaused(tempC: input.tempC, resumeBelowC: heatResumeBelow),
                inhibitCharge: true,
                inhibitAdapter: false,
                magSafeLED: resolveLED(isPausedAtTarget: false, isOverheated: true),
                preventIdleSleep: false,
                nextHoldingLatch: input.wasHoldingAtLimit,
                nextHeatLatch: true,
                clearManualTopUp: false,
                clearManualForceDischarge: false,
                nextCalibrationStep: nil,
                calibrationCompleted: false
            )
        }

        let target = max(20, min(100, cfg.targetLimit))
        let willAutoDischarge = target < 100 && cfg.autoDischargeAboveLimit && input.percent > target && (!input.isClamshell || cfg.allowClamshellDischarge)
        if canRestAdapter && !willAutoDischarge {
            return PolicyDecisionOutput(
                action: .chargerThermalCooling(
                    ratedW: input.adapterRatedWatts,
                    heatPercent: input.chargerPacerHeatPercent,
                    loadShed: false,
                    adapterRest: true,
                    etaSeconds: input.chargerPacerEtaSeconds
                ),
                inhibitCharge: true,
                inhibitAdapter: true,
                magSafeLED: resolveLED(isPausedAtTarget: input.wasHoldingAtLimit, isOverheated: false),
                preventIdleSleep: input.isClamshell,
                nextHoldingLatch: input.wasHoldingAtLimit,
                nextHeatLatch: false,
                clearManualTopUp: false,
                clearManualForceDischarge: false,
                nextCalibrationStep: nil,
                calibrationCompleted: false
            )
        }
        if target >= 100 {
            if input.percent < 100 && input.chargerPacerCooling && input.percent > chargerPacerEmergencyFloor {
                return PolicyDecisionOutput(
                    action: .chargerThermalCooling(
                        ratedW: input.adapterRatedWatts,
                        heatPercent: input.chargerPacerHeatPercent,
                        loadShed: input.chargerPacerLoadShed,
                        adapterRest: false,
                        etaSeconds: input.chargerPacerEtaSeconds
                    ),
                    inhibitCharge: true,
                    inhibitAdapter: false,
                    magSafeLED: resolveLED(isPausedAtTarget: false, isOverheated: false),
                    preventIdleSleep: cfg.preventSleepUntilLimit,
                    nextHoldingLatch: false,
                    nextHeatLatch: false,
                    clearManualTopUp: false,
                    clearManualForceDischarge: false,
                    nextCalibrationStep: nil,
                    calibrationCompleted: false
                )
            }
            return PolicyDecisionOutput(
                action: input.percent >= 100 ? .holdingAtLimit(target: 100, resumeAt: 98) : .chargingToLimit(target: 100),
                inhibitCharge: false,
                inhibitAdapter: false,
                magSafeLED: resolveLED(isPausedAtTarget: input.percent >= 100, isOverheated: false),
                preventIdleSleep: cfg.preventSleepUntilLimit && input.percent < 100,
                nextHoldingLatch: input.percent >= 100,
                nextHeatLatch: false,
                clearManualTopUp: false,
                clearManualForceDischarge: false,
                nextCalibrationStep: nil,
                calibrationCompleted: false
            )
        }

        // Auto-discharge when strictly above target limit (with +1% tolerance to avoid oscillation)
        if cfg.autoDischargeAboveLimit && input.percent > target {
            let lidAllowed = !input.isClamshell || cfg.allowClamshellDischarge
            if lidAllowed {
                return PolicyDecisionOutput(
                    action: .autoDischargingToLimit(target: target),
                    inhibitCharge: true,
                    inhibitAdapter: true,
                    magSafeLED: resolveLED(isPausedAtTarget: true, isOverheated: false),
                    preventIdleSleep: input.isClamshell,
                    nextHoldingLatch: true,
                    nextHeatLatch: false,
                    clearManualTopUp: false,
                    clearManualForceDischarge: false,
                    nextCalibrationStep: nil,
                    calibrationCompleted: false
                )
            }
        }

        // Sailing hysteresis window: [resumeThreshold, target]
        let resumeAt = cfg.resumeThreshold
        let shouldHold: Bool
        if input.percent >= target {
            shouldHold = true
        } else if input.wasHoldingAtLimit && input.percent > resumeAt {
            shouldHold = true
        } else {
            shouldHold = false
        }

        if shouldHold {
            return PolicyDecisionOutput(
                action: .holdingAtLimit(target: target, resumeAt: resumeAt),
                inhibitCharge: true,
                inhibitAdapter: false,
                magSafeLED: resolveLED(isPausedAtTarget: true, isOverheated: false),
                preventIdleSleep: false,
                nextHoldingLatch: true,
                nextHeatLatch: false,
                clearManualTopUp: false,
                clearManualForceDischarge: false,
                nextCalibrationStep: nil,
                calibrationCompleted: false
            )
        } else {
            if input.chargerPacerCooling && input.percent > chargerPacerEmergencyFloor {
                return PolicyDecisionOutput(
                    action: .chargerThermalCooling(
                        ratedW: input.adapterRatedWatts,
                        heatPercent: input.chargerPacerHeatPercent,
                        loadShed: input.chargerPacerLoadShed,
                        adapterRest: false,
                        etaSeconds: input.chargerPacerEtaSeconds
                    ),
                    inhibitCharge: true,
                    inhibitAdapter: false,
                    magSafeLED: resolveLED(isPausedAtTarget: false, isOverheated: false),
                    preventIdleSleep: cfg.preventSleepUntilLimit,
                    nextHoldingLatch: false,
                    nextHeatLatch: false,
                    clearManualTopUp: false,
                    clearManualForceDischarge: false,
                    nextCalibrationStep: nil,
                    calibrationCompleted: false
                )
            }
            return PolicyDecisionOutput(
                action: .chargingToLimit(target: target),
                inhibitCharge: false,
                inhibitAdapter: false,
                magSafeLED: resolveLED(isPausedAtTarget: false, isOverheated: false),
                preventIdleSleep: cfg.preventSleepUntilLimit,
                nextHoldingLatch: false,
                nextHeatLatch: false,
                clearManualTopUp: false,
                clearManualForceDischarge: false,
                nextCalibrationStep: nil,
                calibrationCompleted: false
            )
        }
    }
}

// MARK: - Schedule Evaluation Helper
public enum ScheduleEvaluator {
    public static func dayMinuteKey(for date: Date, calendar: Calendar = .current) -> (isoWeekday: Int, hour: Int, minute: Int, dayKey: String) {
        let comps = calendar.dateComponents([.year, .month, .day, .weekday, .hour, .minute], from: date)
        let appleWeekday = comps.weekday ?? 2 // 1=Sun, 2=Mon...7=Sat
        let isoWeekday = appleWeekday == 1 ? 7 : (appleWeekday - 1)
        let y = comps.year ?? 2026
        let m = comps.month ?? 1
        let d = comps.day ?? 1
        let dayKey = String(format: "%04d-%02d-%02d", y, m, d)
        return (isoWeekday, comps.hour ?? 0, comps.minute ?? 0, dayKey)
    }

    public static func shouldFire(rule: ChargeScheduleRule, at date: Date, calendar: Calendar = .current) -> String? {
        guard rule.enabled else { return nil }
        let info = dayMinuteKey(for: date, calendar: calendar)
        guard rule.weekdays.contains(info.isoWeekday) else { return nil }
        guard rule.hour == info.hour && rule.minute == info.minute else { return nil }
        guard rule.lastTriggeredDayKey != info.dayKey else { return nil }
        return info.dayKey
    }
}

// MARK: - Main Coordinator
@MainActor
public final class ChargeCoordinator: ObservableObject {
    public static let shared = ChargeCoordinator()

    @Published public private(set) var snapshot = PowerSnapshot()
    @Published public private(set) var sankey = SankeyGraphModel.build(from: PowerSnapshot())
    @Published public var config: ChargePolicyConfig {
        didSet {
            guard !isApplyingInitialDefaults else { return }
            saveConfig()
            evaluateAndApplyPolicy(forceSend: true)
            onStatusBarNeedsUpdate?()
        }
    }
    @Published public private(set) var activeAction: ActivePowerAction = .monitoringOnly
    @Published public private(set) var helperStatus = HelperStatusSnapshot()
    @Published public private(set) var nativeChargeStatus = HelperClient.NativeChargeStatus()

    @Published public private(set) var manualTopUpActive: Bool = false
    @Published public private(set) var manualForceDischargeActive: Bool = false
    @Published public private(set) var chargerPacerState = ChargerPacerRuntimeState()
    @Published public private(set) var learnedChargerProfileCount: Int = 0
    @Published public private(set) var calibrationStep: CalibrationStep? = nil
    @Published public var schedules: [ChargeScheduleRule] = [] {
        didSet { saveSchedules() }
    }
    @Published public private(set) var topProcesses: [ProcessEnergyItem] = []
    @Published public private(set) var healthHistory: [BatteryHealthRecord] = []
    @Published public var statusBannerMessage: String? = nil
    @Published public private(set) var energyMode: SystemEnergyMode = .automatic
    @Published public private(set) var supportsHighPowerMode: Bool = false
    @Published public private(set) var launchAtLoginEnabled: Bool = false

    public var onStatusBarNeedsUpdate: (() -> Void)?

    public let platformMode: PlatformHardwareMode = .current
    public let legionService = LegionPlatformService()
    private let smcService = SMCService()
    private let ioReportService = IOReportService()
    private let batteryIOService = BatteryIOService()
    public let helperClient = HelperClient()
    private let healthStore = HealthStore()
    private let processService = ProcessEnergyService()
    private let chargerPacer: ChargerThermalPacer
    private var wakeObserver: NSObjectProtocol?

    private var timer: Timer?
    private var isPopoverOpen: Bool = false
    private var isProcessTabVisible: Bool = false

    private struct AppliedHardwareState: Equatable {
        let inhibitCharge: Bool
        let inhibitAdapter: Bool
        let magSafeLED: Int
        let allowSleepDischarge: Bool
        let targetLimit: Int
    }

    private let ioQueue = DispatchQueue(label: "com.powerxss.hw.io", qos: .userInitiated)
    private var isSamplingInFlight: Bool = false
    private var refreshWaiters: [CheckedContinuation<Void, Never>] = []
    private var isStatusProbeInFlight: Bool = false

    private var holdingLatch: Bool = false
    private var heatLatch: Bool = false
    private var lastAppliedState: AppliedHardwareState? = nil
    private var pendingHardwareState: AppliedHardwareState? = nil
    private var lastAppliedNativeLimit: Int? = nil
    private var pendingNativeLimit: Int? = nil
    private var sleepAssertionID: IOPMAssertionID = 0
    private var isApplyingInitialDefaults: Bool = false

    private let configKey = "com.powerxss.config.v1"
    private let schedulesKey = "com.powerxss.schedules.v1"
    private let chargerProfilesKey = "com.powerxss.chargerProfiles.v1"

    private init() {
        let hasSavedConfig: Bool
        if let data = UserDefaults.standard.data(forKey: configKey),
           let decoded = try? JSONDecoder().decode(ChargePolicyConfig.self, from: data) {
            self.config = decoded
            hasSavedConfig = true
        } else {
            self.config = ChargePolicyConfig()
            hasSavedConfig = false
        }

        if let sData = UserDefaults.standard.data(forKey: schedulesKey),
           let decodedS = try? JSONDecoder().decode([ChargeScheduleRule].self, from: sData) {
            self.schedules = decodedS
        }

        let loadedProfiles: [String: LearnedChargerProfile]
        if let pData = UserDefaults.standard.data(forKey: chargerProfilesKey),
           let decodedP = try? JSONDecoder().decode([String: LearnedChargerProfile].self, from: pData) {
            loadedProfiles = decodedP
        } else {
            loadedProfiles = [:]
        }
        self.chargerPacer = ChargerThermalPacer(profiles: loadedProfiles)
        self.learnedChargerProfileCount = loadedProfiles.count

        self.launchAtLoginEnabled = Self.checkLaunchAtLogin()

        let helper = helperClient
        let hStore = healthStore
        let mode = platformMode
        if mode.usesAppleSMCHelper {
            if mode == .intelMac {
                self.isApplyingInitialDefaults = true
                self.config.engineMode = .hardwareSMC
                self.isApplyingInitialDefaults = false
            }
            ioQueue.async { [weak self] in
                let hStat = helper.ping()
                let natStat = (mode == .appleSilicon) ? helper.readNativeChargeLimit() : HelperClient.NativeChargeStatus()
                let history = hStore.recentRecords()
                let supportsHigh = (mode == .appleSilicon) ? Self.detectHighPowerModeSupport() : false
                Task { @MainActor [weak self] in
                    guard let self else { return }
                    self.helperStatus = hStat
                    self.nativeChargeStatus = natStat
                    self.healthHistory = history
                    self.supportsHighPowerMode = supportsHigh
                    if mode == .appleSilicon && !hasSavedConfig && !hStat.isInstalledAndRunning && natStat.supported {
                        self.isApplyingInitialDefaults = true
                        self.config.engineMode = .nativeSystem
                        self.config.targetLimit = natStat.limit < 100 ? natStat.limit : 80
                        self.isApplyingInitialDefaults = false
                    }
                    self.evaluateAndApplyPolicy(forceSend: false)
                    self.onStatusBarNeedsUpdate?()
                }
            }
        } else {
            ioQueue.async { [weak self] in
                let history = hStore.recentRecords()
                Task { @MainActor [weak self] in
                    guard let self else { return }
                    self.healthHistory = history
                }
            }
            wakeObserver = NSWorkspace.shared.notificationCenter.addObserver(
                forName: NSWorkspace.didWakeNotification,
                object: nil,
                queue: .main
            ) { [weak self] _ in
                Task { @MainActor [weak self] in
                    guard let self,
                          !self.legionService.hasConservationDaemon,
                          self.config.legionWantedConservation == true else { return }
                    DispatchQueue.main.asyncAfter(deadline: .now() + 3.0) { [weak self] in
                        guard let self,
                              !self.legionService.hasConservationDaemon,
                              self.config.legionWantedConservation == true else { return }
                        self.setLegionConservation(true)
                    }
                }
            }
        }

        refreshNow(fullTelemetry: true)
        rescheduleTimer()
    }

    public func setPopoverOpen(_ open: Bool) {
        guard isPopoverOpen != open else { return }
        isPopoverOpen = open
        if open {
            probeStatusesAsync()
            refreshNow(fullTelemetry: true)
        } else {
            isProcessTabVisible = false
        }
        rescheduleTimer()
    }

    private func probeStatusesAsync() {
        guard platformMode.usesAppleSMCHelper else { return }
        guard !isStatusProbeInFlight else { return }
        isStatusProbeInFlight = true
        let helper = helperClient
        let isArm = platformMode == .appleSilicon
        ioQueue.async { [weak self] in
            let hStat = helper.ping()
            let natStat = isArm ? helper.readNativeChargeLimit() : HelperClient.NativeChargeStatus()
            Task { @MainActor [weak self] in
                guard let self else { return }
                self.isStatusProbeInFlight = false
                self.helperStatus = hStat
                self.nativeChargeStatus = natStat
                self.evaluateAndApplyPolicy(forceSend: false)
            }
        }
    }

    public func setProcessTabVisible(_ visible: Bool) {
        isProcessTabVisible = visible
        if visible {
            let procSvc = processService
            let hStore = healthStore
            ioQueue.async { [weak self] in
                _ = procSvc.sampleTopProcesses()
                let history = hStore.recentRecords()
                Task { @MainActor [weak self] in
                    guard let self, self.isProcessTabVisible else { return }
                    self.healthHistory = history
                }
            }
            DispatchQueue.main.asyncAfter(deadline: .now() + 0.55) { [weak self] in
                guard let self, self.isProcessTabVisible else { return }
                self.ioQueue.async { [weak self] in
                    let items = procSvc.sampleTopProcesses()
                    Task { @MainActor [weak self] in
                        guard let self, self.isProcessTabVisible else { return }
                        self.topProcesses = items
                    }
                }
            }
        }
    }

    private func rescheduleTimer() {
        timer?.invalidate()
        let interval: TimeInterval = isPopoverOpen ? 1.0 : 6.0
        timer = Timer.scheduledTimer(withTimeInterval: interval, repeats: true) { [weak self] _ in
            Task { @MainActor [weak self] in
                guard let self else { return }
                self.refreshNow(fullTelemetry: self.isPopoverOpen)
            }
        }
    }

    private func finishSampling() {
        isSamplingInFlight = false
        let waiters = refreshWaiters
        refreshWaiters.removeAll()
        for waiter in waiters {
            waiter.resume()
        }
    }

    public func refreshNowAsync(fullTelemetry: Bool) async {
        await withCheckedContinuation { continuation in
            refreshWaiters.append(continuation)
            refreshNow(fullTelemetry: fullTelemetry)
        }
    }

    public func refreshNow(fullTelemetry: Bool) {
        guard !isSamplingInFlight else { return }
        isSamplingInFlight = true

        let smcSvc = smcService
        let ioRepSvc = ioReportService
        let bioSvc = batteryIOService
        let legionSvc = legionService
        let mode = platformMode
        let hStore = healthStore
        let procSvc = processService
        let shouldSampleProcs = isPopoverOpen && isProcessTabVisible

        ioQueue.async { [weak self] in
            let smc = smcSvc.sample()
            let bio = bioSvc.sample()

            var snap = PowerSnapshot()
            snap.platformMode = mode
            snap.timestamp = Date()

            if mode == .legionHackintosh {
                let leg = legionSvc.sample(allowActiveDGPUPoll: fullTelemetry)
                var legWithFlag = leg
                let pkgW = smc.cpuPackageW ?? leg.ec.pkgPowerW.map(Double.init) ?? 0
                let coresW = smc.cpuCoresW ?? 0
                let igpuW = smc.iGPUW ?? 0
                let uncoreW = max(0, pkgW - coresW - igpuW)
                legWithFlag.hasRAPL = (smc.cpuPackageW != nil || smc.cpuCoresW != nil || smc.iGPUW != nil)

                snap.uiPercent = bio.uiPercent
                snap.hardwarePercent = (bio.rawMaxMAH > 0 && bio.rawCurrentMAH > 0)
                    ? (Double(bio.rawCurrentMAH) / Double(bio.rawMaxMAH)) * 100.0
                    : Double(bio.uiPercent)

                let batV = Double(bio.voltageMV) / 1000.0
                let batA = Double(bio.amperageMA) / 1000.0
                snap.batteryVoltageV = batV
                snap.batteryCurrentA = batA
                snap.batteryNetW = batV * batA
                snap.adapterRatedWatts = bio.adapterWatts
                snap.adapterDescription = bio.adapterDesc
                snap.cellVoltagesMV = bio.cellVoltagesMV
                snap.batteryTempC = bio.tempC
                snap.cpuPackageTempC = smc.cpuPackageTempC
                snap.cpuCoreTempsC = smc.cpuCoreTempsC
                snap.cpuVcoreV = smc.cpuVcoreV
                snap.rawCurrentMAH = bio.rawCurrentMAH
                snap.rawMaxMAH = bio.rawMaxMAH
                snap.nominalMaxMAH = bio.nominalMaxMAH
                snap.designCapacityMAH = bio.designMAH
                snap.cycleCount = bio.cycleCount
                snap.timeRemainingMinutes = bio.timeRemainingMin
                snap.physicalCableAttached = bio.externalConnected || bio.adapterDictNonEmpty
                snap.externalConnected = bio.externalConnected
                snap.isCharging = bio.isCharging
                snap.isFullyCharged = bio.fullyCharged
                snap.isPartialACMetering = snap.physicalCableAttached
                snap.soc = SoCPowerBreakdown(
                    cpuTotalW: coresW,
                    gpuW: igpuW,
                    uncoreW: uncoreW,
                    packageSMC_W: pkgW
                )
                snap.systemLoadW = snap.physicalCableAttached ? pkgW : max(0.2, abs(snap.batteryNetW), pkgW)
                snap.legion = legWithFlag

                let newSankey = SankeyGraphModel.build(from: snap)
                hStore.recordIfDue(from: snap)
                let sampledProcs = shouldSampleProcs ? procSvc.sampleTopProcesses() : nil

                Task { @MainActor [weak self] in
                    guard let self else { return }
                    self.snapshot = snap
                    self.sankey = newSankey
                    if let sampledProcs, self.isPopoverOpen && self.isProcessTabVisible {
                        self.topProcesses = sampledProcs
                    }
                    self.evaluateAndApplyPolicy(forceSend: false)
                    self.onStatusBarNeedsUpdate?()
                    self.finishSampling()
                }
                return
            }

            snap.uiPercent = smc.uiPercent ?? bio.uiPercent
            if bio.rawMaxMAH > 0 && bio.rawCurrentMAH > 0 {
                snap.hardwarePercent = (Double(bio.rawCurrentMAH) / Double(bio.rawMaxMAH)) * 100.0
            } else if let brsc = smc.hardwarePercent {
                snap.hardwarePercent = Double(brsc)
            } else {
                snap.hardwarePercent = Double(snap.uiPercent)
            }
            snap.systemNativeLimit = smc.nativeLimitPercent

            // Battery V, I, Net Watts
            let batV = (smc.batteryVoltageMV.map { Double($0) / 1000.0 }) ?? (Double(bio.voltageMV) / 1000.0)
            let batA = (smc.batteryCurrentMA.map { Double($0) / 1000.0 }) ?? (Double(bio.amperageMA) / 1000.0)
            snap.batteryVoltageV = batV
            snap.batteryCurrentA = batA
            snap.batteryNetW = batV * batA

            // Adapter & System Load Watts
            let vd0rW: Double? = {
                if let v = smc.adapterV, let a = smc.adapterA, v > 1.0, a >= 0 { return v * a }
                return nil
            }()
            snap.adapterVoltageV = smc.adapterV ?? (Double(bio.adapterVoltageMV) / 1000.0)
            snap.adapterCurrentA = smc.adapterA ?? (Double(bio.adapterCurrentMA) / 1000.0)
            snap.adapterInputW = smc.adapterInW ?? vd0rW ?? bio.adapterPowerTelemetryW ?? 0
            snap.systemLoadW = smc.systemTotalW ?? bio.systemLoadTelemetryW ?? max(0.5, abs(snap.batteryNetW), (smc.cpuPackageW ?? 0))
            snap.displayW = max(0, smc.displayW ?? 0)
            snap.fanW = max(0, smc.fanW ?? 0)
            snap.usbExternalW = bio.usbDownstreamW
            snap.adapterLossW = bio.adapterLossW

            if mode == .intelMac {
                let pkgW = smc.cpuPackageW ?? smc.chipPackageW ?? 0
                let coresW = smc.cpuCoresW ?? 0
                let igpuW = smc.iGPUW ?? 0
                snap.soc = SoCPowerBreakdown(
                    cpuTotalW: coresW,
                    gpuW: igpuW,
                    packageSMC_W: pkgW
                )
                snap.cpuPackageTempC = smc.cpuPackageTempC
                snap.cpuCoreTempsC = smc.cpuCoreTempsC
                snap.cpuVcoreV = smc.cpuVcoreV
            } else if fullTelemetry {
                snap.soc = ioRepSvc.sampleWatts(packageSMCW: smc.chipPackageW ?? 0)
            } else {
                snap.soc = SoCPowerBreakdown(packageSMC_W: smc.chipPackageW ?? 0)
            }

            snap.adapterRatedWatts = bio.adapterWatts
            snap.adapterDescription = bio.adapterDesc
            snap.adapterID = bio.adapterID
            snap.adapterManufacturer = bio.adapterManufacturer
            snap.adapterName = bio.adapterName
            snap.pdProfiles = bio.pdProfiles
            snap.cellVoltagesMV = bio.cellVoltagesMV
            snap.sensorTempsC = smc.tempsC
            snap.batteryTempC = smc.tempsC.max() ?? bio.tempC

            snap.rawCurrentMAH = bio.rawCurrentMAH
            snap.rawMaxMAH = bio.rawMaxMAH
            snap.nominalMaxMAH = bio.nominalMaxMAH
            snap.designCapacityMAH = bio.designMAH
            snap.cycleCount = bio.cycleCount
            snap.timeRemainingMinutes = bio.timeRemainingMin

            snap.physicalCableAttached = (smc.acWirePresent == true) || bio.adapterDictNonEmpty || bio.externalConnected
            snap.externalConnected = bio.externalConnected
            snap.isCharging = bio.isCharging
            snap.isFullyCharged = bio.fullyCharged
            snap.magSafeLEDCode = smc.magSafeLED
            snap.lowPowerModeEnabled = ProcessInfo.processInfo.isLowPowerModeEnabled

            let newSankey = fullTelemetry ? SankeyGraphModel.build(from: snap) : nil
            hStore.recordIfDue(from: snap)
            let sampledProcs = shouldSampleProcs ? procSvc.sampleTopProcesses() : nil

            Task { @MainActor [weak self] in
                guard let self else { return }
                self.isSamplingInFlight = false
                if snap.lowPowerModeEnabled {
                    self.energyMode = .lowPower
                } else if self.energyMode == .lowPower {
                    self.energyMode = .automatic
                }
                self.snapshot = snap
                if let newSankey {
                    self.sankey = newSankey
                }
                if let sampledProcs, self.isPopoverOpen && self.isProcessTabVisible {
                    self.topProcesses = sampledProcs
                }
                self.checkSchedules()
                self.evaluateAndApplyPolicy(forceSend: false)
                self.onStatusBarNeedsUpdate?()
                self.finishSampling()
            }
        }
    }

    // MARK: - Policy Application
    public func evaluateAndApplyPolicy(forceSend: Bool) {
        if platformMode == .legionHackintosh {
            let s = snapshot
            if !s.physicalCableAttached {
                activeAction = .legionBatteryDischarging
                updateSleepAssertion(keepAwake: false, reason: "")
                return
            }
            if s.legion.vpc.conservationMode == true {
                activeAction = (s.isCharging || s.batteryNetW > 0.15)
                    ? .legionConservationCharging
                    : .legionConservationHolding
            } else if s.legion.vpc.rapidChargeMode == true {
                activeAction = .legionRapidCharging
            } else if s.isFullyCharged {
                activeAction = .holdingAtLimit(target: 100, resumeAt: 95)
            } else {
                activeAction = .legionNormalCharging
            }
            let keepAwake = config.preventSleepUntilLimit && (s.isCharging || s.batteryNetW > 0.15)
            updateSleepAssertion(keepAwake: keepAwake, reason: activeAction.shortLabel)
            return
        }

        let pct = snapshot.effectivePercent(useHardware: config.useHardwarePercent)
        let clamshell = Self.isBuiltInDisplayClosedWithExternalActive()
        let now = Date()

        let pacerResult = chargerPacer.step(ChargerThermalPacer.Input(
            config: config,
            cableAttached: snapshot.physicalCableAttached,
            isThirdParty: snapshot.isThirdPartyAdapter,
            adapterID: snapshot.adapterID,
            adapterRatedWatts: snapshot.adapterRatedWatts,
            pdProfiles: snapshot.pdProfiles,
            adapterInputW: snapshot.adapterInputW,
            systemLoadW: snapshot.systemLoadW,
            percent: pct,
            isClamshell: clamshell,
            now: now
        ))
        if chargerPacerState != pacerResult.state {
            chargerPacerState = pacerResult.state
        }
        if pacerResult.profilesDidChange {
            saveChargerProfiles()
            learnedChargerProfileCount = chargerPacer.profiles.count
        }
        if let event = pacerResult.learnedThrottleEvent {
            statusBannerMessage = "充电头从 \(event.peakWatts)W 掉到了 \(event.lastThrottledToWatts)W，已先停充让它降温，下次会更早歇一会儿。"
        } else if !snapshot.physicalCableAttached && statusBannerMessage?.contains("掉到了") == true {
            statusBannerMessage = nil
        }

        let out = ChargeDecisionEngine.decide(PolicyDecisionInput(
            config: config,
            percent: pct,
            tempC: snapshot.batteryTempC,
            cableAttached: snapshot.physicalCableAttached,
            isClamshell: clamshell,
            wasHoldingAtLimit: holdingLatch,
            wasHeatPaused: heatLatch,
            manualTopUp: manualTopUpActive,
            manualForceDischarge: manualForceDischargeActive,
            chargerPacerCooling: pacerResult.state.isCooling,
            chargerPacerLoadShed: pacerResult.state.coolingReason == .loadShed,
            chargerPacerAdapterRest: pacerResult.state.isAdapterResting,
            chargerPacerHeatPercent: pacerResult.state.heatPercent,
            chargerPacerEtaSeconds: pacerResult.state.estimatedSecondsToSwitch,
            adapterRatedWatts: snapshot.adapterRatedWatts,
            calibrationStep: calibrationStep,
            now: now
        ))

        activeAction = out.action
        holdingLatch = out.nextHoldingLatch
        heatLatch = out.nextHeatLatch
        if out.clearManualTopUp { manualTopUpActive = false }
        if out.clearManualForceDischarge { manualForceDischargeActive = false }
        if calibrationStep != out.nextCalibrationStep {
            calibrationStep = out.nextCalibrationStep
        }
        if out.calibrationCompleted {
            statusBannerMessage = "电池全自动校准已完成，已恢复 \(config.targetLimit)% 日常保护。"
        }

        updateSleepAssertion(keepAwake: out.preventIdleSleep, reason: out.action.shortLabel)

        if config.engineMode == .nativeSystem {
            let nativeTarget: Int = (config.enabled && !manualTopUpActive)
                ? max(80, min(100, ((config.targetLimit + 2) / 5) * 5))
                : 100
            let shouldApplyNative = forceSend
                ? (lastAppliedNativeLimit != nativeTarget || nativeChargeStatus.limit != nativeTarget)
                : (lastAppliedNativeLimit != nativeTarget && pendingNativeLimit != nativeTarget)
            let shouldResetHelper = helperStatus.isInstalledAndRunning && (helperStatus.chargeInhibited || helperStatus.adapterInhibited)
            if (shouldApplyNative && nativeChargeStatus.supported) || shouldResetHelper {
                scheduleNativeLimit(shouldApplyNative && nativeChargeStatus.supported ? nativeTarget : nil, resetHelper: shouldResetHelper)
            }
            return
        }

        // Hardware SMC mode: lift macOS native PowerUI limit to 100% if it would block targetLimit / Top Up / Calibration / disabled state
        if nativeChargeStatus.supported && nativeChargeStatus.limit < 100 {
            let needsFullRange = manualTopUpActive || calibrationStep != nil || !config.enabled || config.targetLimit > nativeChargeStatus.limit
            if needsFullRange && pendingNativeLimit != 100 && lastAppliedNativeLimit != 100 {
                scheduleNativeLimit(100, resetHelper: false)
            }
        }

        guard helperStatus.isInstalledAndRunning else { return }
        let desiredState = AppliedHardwareState(
            inhibitCharge: out.inhibitCharge,
            inhibitAdapter: out.inhibitAdapter,
            magSafeLED: out.magSafeLED,
            allowSleepDischarge: config.allowClamshellDischarge,
            targetLimit: config.enabled ? config.targetLimit : 100
        )
        if forceSend || (desiredState != lastAppliedState && desiredState != pendingHardwareState) {
            pendingHardwareState = desiredState
            let helper = helperClient
            ioQueue.async { [weak self] in
                let updated = helper.applyHardwareState(
                    inhibitCharge: desiredState.inhibitCharge,
                    inhibitAdapter: desiredState.inhibitAdapter,
                    magSafeLED: desiredState.magSafeLED,
                    allowSleepDischarge: desiredState.allowSleepDischarge,
                    targetLimit: desiredState.targetLimit
                )
                Task { @MainActor [weak self] in
                    guard let self else { return }
                    if self.pendingHardwareState == desiredState {
                        self.pendingHardwareState = nil
                    }
                    if let updated {
                        self.helperStatus = updated
                        self.lastAppliedState = desiredState
                    }
                }
            }
        }
    }

    private func scheduleNativeLimit(_ nativeTarget: Int?, resetHelper: Bool) {
        if let nativeTarget {
            pendingNativeLimit = nativeTarget
        }
        let helper = helperClient
        ioQueue.async { [weak self] in
            var appliedLimit: Int? = nil
            var updatedNative: HelperClient.NativeChargeStatus? = nil
            if let nativeTarget {
                if case .success(let applied) = helper.applyNativeChargeLimit(nativeTarget) {
                    appliedLimit = applied
                }
                updatedNative = helper.readNativeChargeLimit()
            }
            var updatedHelper: HelperStatusSnapshot? = nil
            if resetHelper {
                helper.resetHardware()
                updatedHelper = helper.ping()
            }
            Task { @MainActor [weak self] in
                guard let self else { return }
                if let nativeTarget, self.pendingNativeLimit == nativeTarget {
                    self.pendingNativeLimit = nil
                }
                if let appliedLimit {
                    self.lastAppliedNativeLimit = appliedLimit
                }
                if let updatedNative {
                    self.nativeChargeStatus = updatedNative
                }
                if let updatedHelper {
                    self.helperStatus = updatedHelper
                    self.lastAppliedState = nil
                }
            }
        }
    }

    nonisolated public static func parseURLQuery(_ url: URL) -> [String: String] {
        let comps = URLComponents(url: url, resolvingAgainstBaseURL: false)
        return Dictionary(
            (comps?.queryItems ?? []).compactMap { item -> (String, String)? in
                guard let v = item.value else { return nil }
                return (item.name.lowercased(), v)
            },
            uniquingKeysWith: { _, last in last }
        )
    }

    @discardableResult
    public func handleURL(_ url: URL) -> Bool {
        guard url.scheme?.lowercased() == "powerxss" else { return false }
        let host = url.host?.lowercased() ?? ""
        let query = Self.parseURLQuery(url)

        switch host {
        case "conservation":
            guard platformMode == .legionHackintosh else { return false }
            let on = (query["on"] ?? "1") != "0"
            setLegionConservation(on)
            return true
        case "rapid":
            guard platformMode == .legionHackintosh else { return false }
            let on = (query["on"] ?? "1") != "0"
            setLegionRapidCharge(on)
            return true
        case "ecmode":
            guard platformMode == .legionHackintosh,
                  let raw = query["mode"] ?? query["value"],
                  let mode = LegionECModeOption.fromQuery(raw) else { return false }
            setLegionECMode(mode)
            return true
        case "limit":
            guard let valStr = query["value"], let val = Int(valStr) else { return false }
            manualTopUpActive = false
            manualForceDischargeActive = false
            config.enabled = true
            config.targetLimit = max(20, min(100, val))
            return true
        case "topup":
            let on = (query["on"] ?? "1") != "0"
            if manualTopUpActive != on { toggleTopUp() }
            return true
        case "discharge":
            let on = (query["on"] ?? "1") != "0"
            if manualForceDischargeActive != on { toggleForceDischarge() }
            return true
        case "calibrate":
            let action = query["action"]?.lowercased() ?? "start"
            if action == "stop" { cancelCalibration() }
            else { startCalibration() }
            return true
        case "pacer":
            if let onVal = query["on"] {
                config.chargerThermalPacerEnabled = (onVal != "0")
            }
            if let wStr = query["watts"], let w = Int(wStr) {
                config.chargerPacerSafeWatts = max(30, min(70, w))
            }
            if query["on"] == nil && query["watts"] == nil {
                config.chargerThermalPacerEnabled.toggle()
            }
            return true
        case "mode":
            guard let raw = query["value"]?.lowercased(), let mode = SystemEnergyMode(rawValue: raw) else { return false }
            applyEnergyMode(mode)
            return true
        default:
            return false
        }
    }

    public func resetLearnedChargerProfiles() {
        chargerPacer.resetLearnedProfiles()
        UserDefaults.standard.removeObject(forKey: chargerProfilesKey)
        learnedChargerProfileCount = 0
        statusBannerMessage = "已恢复默认降温节奏。"
        evaluateAndApplyPolicy(forceSend: true)
    }

    // MARK: - User Actions
    public func toggleTopUp() {
        manualTopUpActive.toggle()
        if manualTopUpActive {
            manualForceDischargeActive = false
        }
        evaluateAndApplyPolicy(forceSend: true)
    }

    public func toggleForceDischarge() {
        if config.engineMode != .hardwareSMC || !helperStatus.isInstalledAndRunning {
            statusBannerMessage = "强制放电需要启用「硬件 SMC 引擎」并安装特权组件。"
            return
        }
        manualForceDischargeActive.toggle()
        if manualForceDischargeActive {
            manualTopUpActive = false
        }
        evaluateAndApplyPolicy(forceSend: true)
    }

    public func startCalibration() {
        guard config.engineMode == .hardwareSMC && helperStatus.isInstalledAndRunning else {
            statusBannerMessage = "全自动校准需要启用「硬件 SMC 引擎」并安装特权组件。"
            return
        }
        guard snapshot.physicalCableAttached else {
            statusBannerMessage = "请先连接电源适配器后再启动自动校准。"
            return
        }
        manualTopUpActive = false
        manualForceDischargeActive = false
        calibrationStep = .chargeToFull
        evaluateAndApplyPolicy(forceSend: true)
    }

    public func skipCalibrationStep() {
        guard let step = calibrationStep else { return }
        switch step {
        case .chargeToFull:
            calibrationStep = .soakAtFull(until: Date().addingTimeInterval(45 * 60))
        case .soakAtFull:
            calibrationStep = .dischargeToLow(targetPercent: 15)
        case .dischargeToLow:
            calibrationStep = .restAtLow(until: Date().addingTimeInterval(15 * 60))
        case .restAtLow:
            calibrationStep = .rechargeToLimit(targetPercent: max(20, min(100, config.targetLimit)))
        case .rechargeToLimit:
            calibrationStep = nil
        }
        evaluateAndApplyPolicy(forceSend: true)
    }

    public func cancelCalibration() {
        calibrationStep = nil
        evaluateAndApplyPolicy(forceSend: true)
    }

    public func installHelper() {
        switch helperClient.installHelperWithAdminPrompt() {
        case .success:
            helperStatus = helperClient.ping()
            if helperStatus.isInstalledAndRunning {
                config.engineMode = .hardwareSMC
                statusBannerMessage = "硬件守护组件已启用（CHTE:\(helperStatus.chargeCap) / CHIE:\(helperStatus.adapterCap)）。"
                evaluateAndApplyPolicy(forceSend: true)
            }
        case .failure(let err):
            statusBannerMessage = err.localizedDescription
        }
    }

    public func uninstallHelperAndReset() {
        switch helperClient.uninstallHelperWithAdminPrompt() {
        case .success:
            helperStatus = HelperStatusSnapshot()
            lastAppliedState = nil
            pendingHardwareState = nil
            if nativeChargeStatus.supported {
                config.engineMode = .nativeSystem
                config.targetLimit = max(80, min(100, ((config.targetLimit + 2) / 5) * 5))
            }
            statusBannerMessage = "已恢复默认硬件充电状态并彻底移除特权组件。"
        case .failure(let err):
            statusBannerMessage = err.localizedDescription
        }
    }

    public func applyEnergyMode(_ mode: SystemEnergyMode) {
        guard helperStatus.isInstalledAndRunning else {
            statusBannerMessage = "切换系统电源模式需要已安装特权守护组件。"
            return
        }
        let helper = helperClient
        ioQueue.async { [weak self] in
            let ok = helper.setSystemEnergyMode(mode)
            Task { @MainActor [weak self] in
                guard let self else { return }
                if ok {
                    self.energyMode = mode
                } else {
                    self.statusBannerMessage = "切换电源模式失败（当前机型可能不支持该档位）。"
                }
            }
        }
    }

    public func quitProcess(_ item: ProcessEnergyItem) {
        if processService.quitProcess(pid: item.pid) {
            topProcesses.removeAll { $0.pid == item.pid }
        }
    }

    public func setLaunchAtLogin(_ enabled: Bool) {
        do {
            if enabled {
                try SMAppService.mainApp.register()
            } else {
                try SMAppService.mainApp.unregister()
            }
            launchAtLoginEnabled = Self.checkLaunchAtLogin()
        } catch {
            // Fallback per-user LaunchAgent for local/unsigned builds
            Self.setFallbackLaunchAgent(enabled: enabled)
            launchAtLoginEnabled = Self.checkLaunchAtLogin()
        }
    }

    public func setLegionConservation(_ enabled: Bool) {
        guard platformMode == .legionHackintosh else { return }
        config.legionWantedConservation = enabled
        let svc = legionService
        ioQueue.async { [weak self] in
            let ok = svc.setConservationMode(enabled)
            Task { @MainActor [weak self] in
                guard let self else { return }
                if !ok {
                    self.statusBannerMessage = "设置电池养护模式失败（请确认 IdeaVPC 已加载）。"
                }
                self.refreshNow(fullTelemetry: true)
            }
        }
    }

    public func setLegionRapidCharge(_ enabled: Bool) {
        guard platformMode == .legionHackintosh else { return }
        if enabled {
            config.legionWantedConservation = false
        }
        let svc = legionService
        ioQueue.async { [weak self] in
            let ok = svc.setRapidChargeMode(enabled)
            Task { @MainActor [weak self] in
                guard let self else { return }
                if !ok {
                    self.statusBannerMessage = "设置快速充电失败（请确认 IdeaVPC 已加载）。"
                }
                self.refreshNow(fullTelemetry: true)
            }
        }
    }

    public func setLegionAlwaysOnUSB(_ enabled: Bool) {
        guard platformMode == .legionHackintosh else { return }
        let svc = legionService
        ioQueue.async { [weak self] in
            let ok = svc.setAlwaysOnUSBMode(enabled)
            Task { @MainActor [weak self] in
                guard let self else { return }
                if !ok {
                    self.statusBannerMessage = "设置关机 USB 供电失败。"
                }
                self.refreshNow(fullTelemetry: true)
            }
        }
    }

    public func setLegionFnLock(_ enabled: Bool) {
        guard platformMode == .legionHackintosh else { return }
        let svc = legionService
        ioQueue.async { [weak self] in
            let ok = svc.setFnLockMode(enabled)
            Task { @MainActor [weak self] in
                guard let self else { return }
                if !ok {
                    self.statusBannerMessage = "设置 Fn 键锁定失败。"
                }
                self.refreshNow(fullTelemetry: true)
            }
        }
    }

    public func setLegionECMode(_ mode: LegionECModeOption) {
        guard platformMode == .legionHackintosh else { return }
        let svc = legionService
        ioQueue.async { [weak self] in
            let ok = svc.setECMode(mode)
            Task { @MainActor [weak self] in
                guard let self else { return }
                if !ok {
                    self.statusBannerMessage = "切换 EC 性能模式失败（debug.legionec.mode）。"
                }
                self.refreshNow(fullTelemetry: true)
            }
        }
    }

    public func handleAppWillTerminate() {
        if let wakeObserver {
            NSWorkspace.shared.notificationCenter.removeObserver(wakeObserver)
            self.wakeObserver = nil
        }
        updateSleepAssertion(keepAwake: false, reason: "")
        if platformMode.usesAppleSMCHelper && config.releaseOnQuit && helperStatus.isInstalledAndRunning {
            helperClient.resetHardware()
        }
    }

    // MARK: - Schedules, Sleep & Helpers
    private func checkSchedules() {
        guard !schedules.isEmpty else { return }
        let now = Date()
        var mutated = false
        for idx in schedules.indices {
            if let dayKey = ScheduleEvaluator.shouldFire(rule: schedules[idx], at: now) {
                schedules[idx].lastTriggeredDayKey = dayKey
                mutated = true
                let rule = schedules[idx]
                switch rule.action {
                case .setLimit:
                    manualTopUpActive = false
                    manualForceDischargeActive = false
                    config.enabled = true
                    config.targetLimit = rule.limitValue
                case .topUpOnce:
                    manualForceDischargeActive = false
                    manualTopUpActive = true
                case .startCalibration:
                    startCalibration()
                }
            }
        }
        if mutated { saveSchedules() }
    }

    private func updateSleepAssertion(keepAwake: Bool, reason: String) {
        if keepAwake && sleepAssertionID == 0 {
            var id: IOPMAssertionID = 0
            let kr = IOPMAssertionCreateWithName(
                kIOPMAssertionTypePreventUserIdleSystemSleep as CFString,
                IOPMAssertionLevel(kIOPMAssertionLevelOn),
                ("PowerXSS: " + reason) as CFString,
                &id
            )
            if kr == kIOReturnSuccess {
                sleepAssertionID = id
            }
        } else if !keepAwake && sleepAssertionID != 0 {
            IOPMAssertionRelease(sleepAssertionID)
            sleepAssertionID = 0
        }
    }

    private static func isBuiltInDisplayClosedWithExternalActive() -> Bool {
        var displayCount: UInt32 = 0
        guard CGGetActiveDisplayList(0, nil, &displayCount) == .success, displayCount > 0 else { return false }
        var displays = [CGDirectDisplayID](repeating: 0, count: Int(displayCount))
        guard CGGetActiveDisplayList(displayCount, &displays, &displayCount) == .success else { return false }
        let hasBuiltIn = displays.contains { CGDisplayIsBuiltin($0) != 0 }
        let hasExternal = displays.contains { CGDisplayIsBuiltin($0) == 0 }
        return !hasBuiltIn && hasExternal
    }

    private nonisolated static func detectHighPowerModeSupport() -> Bool {
        let proc = Process()
        proc.executableURL = URL(fileURLWithPath: "/usr/bin/pmset")
        proc.arguments = ["-g"]
        let pipe = Pipe()
        proc.standardOutput = pipe
        proc.standardError = Pipe()
        do {
            try proc.run()
            let data = pipe.fileHandleForReading.readDataToEndOfFile()
            proc.waitUntilExit()
            guard let out = String(data: data, encoding: .utf8) else { return false }
            for line in out.split(separator: "\n") {
                let parts = line.split(whereSeparator: { $0 == " " || $0 == "\t" })
                if let first = parts.first, first == "powermode" {
                    return true
                }
            }
            return false
        } catch {
            return false
        }
    }

    private static var fallbackAgentURL: URL {
        FileManager.default.homeDirectoryForCurrentUser
            .appendingPathComponent("Library/LaunchAgents/com.powerxss.app.plist")
    }

    private static func checkLaunchAtLogin() -> Bool {
        if SMAppService.mainApp.status == .enabled { return true }
        return FileManager.default.fileExists(atPath: fallbackAgentURL.path)
    }

    nonisolated public static func buildLaunchAgentPlistData(executablePath: String) -> Data? {
        let dict: [String: Any] = [
            "Label": "com.powerxss.app",
            "ProgramArguments": [executablePath],
            "RunAtLoad": true
        ]
        return try? PropertyListSerialization.data(fromPropertyList: dict, format: .xml, options: 0)
    }

    private static func setFallbackLaunchAgent(enabled: Bool) {
        let url = fallbackAgentURL
        if !enabled {
            try? FileManager.default.removeItem(at: url)
            return
        }
        let execPath = Bundle.main.executablePath ?? CommandLine.arguments[0]
        guard let data = buildLaunchAgentPlistData(executablePath: execPath) else { return }
        try? FileManager.default.createDirectory(at: url.deletingLastPathComponent(), withIntermediateDirectories: true)
        try? data.write(to: url, options: .atomic)
    }

    private func saveConfig() {
        if let data = try? JSONEncoder().encode(config) {
            UserDefaults.standard.set(data, forKey: configKey)
        }
    }

    private func saveSchedules() {
        if let data = try? JSONEncoder().encode(schedules) {
            UserDefaults.standard.set(data, forKey: schedulesKey)
        }
    }

    private func saveChargerProfiles() {
        if let data = try? JSONEncoder().encode(chargerPacer.profiles) {
            UserDefaults.standard.set(data, forKey: chargerProfilesKey)
        }
    }
}
