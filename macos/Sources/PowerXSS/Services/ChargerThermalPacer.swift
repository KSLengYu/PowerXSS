import Foundation

/// Pure, deterministic thermal-budget & load-shedding pacer for third-party USB-PD chargers.
/// Prevents sustained I^2*R heating from pushing compact chargers into permanent thermal drop (e.g. 100W -> 34W) or OTP shutdown.
public final class ChargerThermalPacer {
    public static let baseThermalBudgetW2S: Double = 400_000.0
    public static let coolGain: Double = 1.0
    public static let zeroLoadCoolGain: Double = 3.0
    public static let unpluggedCoolGain: Double = 2.0
    public static let resumeHeatRatio: Double = 0.35
    public static let minPhaseDwellSeconds: TimeInterval = 45.0
    public static let loadShedExitHysteresisW: Double = 8.0
    public static let throttleDropThresholdRatio: Double = 0.72
    public static let throttleRecoveryRatio: Double = 0.90
    public static let minPeakWattsForThrottleDetect: Int = 55
    public static let emergencyBatteryFloorPercent: Int = 20
    public static let adapterRestMinBatteryPercent: Int = 50
    public static let adapterRestAbortBatteryPercent: Int = 45
    public static let adapterRestMinSeconds: TimeInterval = 45.0
    public static let adapterRestMaxSeconds: TimeInterval = 60.0
    public static let adapterRestResumeHeatRatio: Double = 0.45
    public static let adapterRestCooldownSeconds: TimeInterval = 120.0
    public static let adapterRestStuckBypassWaitSeconds: TimeInterval = 24.0

    public struct Input: Equatable, Sendable {
        public var config: ChargePolicyConfig
        public var cableAttached: Bool
        public var isThirdParty: Bool
        public var adapterID: Int
        public var adapterRatedWatts: Int
        public var pdProfiles: [PDProfileOption]
        public var adapterInputW: Double
        public var systemLoadW: Double
        public var percent: Int
        public var isClamshell: Bool
        public var now: Date

        public init(
            config: ChargePolicyConfig,
            cableAttached: Bool,
            isThirdParty: Bool,
            adapterID: Int,
            adapterRatedWatts: Int,
            pdProfiles: [PDProfileOption],
            adapterInputW: Double,
            systemLoadW: Double,
            percent: Int,
            isClamshell: Bool = false,
            now: Date = Date()
        ) {
            self.config = config
            self.cableAttached = cableAttached
            self.isThirdParty = isThirdParty
            self.adapterID = adapterID
            self.adapterRatedWatts = adapterRatedWatts
            self.pdProfiles = pdProfiles
            self.adapterInputW = adapterInputW
            self.systemLoadW = systemLoadW
            self.percent = percent
            self.isClamshell = isClamshell
            self.now = now
        }
    }

    public struct StepResult: Equatable, Sendable {
        public var state: ChargerPacerRuntimeState
        public var learnedThrottleEvent: LearnedChargerProfile?
        public var profilesDidChange: Bool
    }

    public private(set) var profiles: [String: LearnedChargerProfile]

    private var heat: Double = 0
    private var isCooling: Bool = false
    private var coolingReason: ChargerCoolingReason = .none
    private var phaseEnteredAt: Date? = nil
    private var lastTickAt: Date? = nil
    private var wasCableAttached: Bool = false
    private var sessionPeakWatts: Int = 0
    private var sessionAdapterKey: String = ""
    private var throttleConfirmCount: Int = 0
    private var sessionThrottleRecorded: Bool = false
    private var isAdapterResting: Bool = false
    private var restEnteredAt: Date? = nil
    private var lastRestEndedAt: Date? = nil
    private var stuckHotSince: Date? = nil

    public init(profiles: [String: LearnedChargerProfile] = [:]) {
        self.profiles = profiles
    }

    public func resetLearnedProfiles() {
        profiles.removeAll()
        sessionThrottleRecorded = false
        throttleConfirmCount = 0
    }

    public func step(_ input: Input) -> StepResult {
        let dt = lastTickAt.map { min(30.0, max(0.0, input.now.timeIntervalSince($0))) } ?? 0
        lastTickAt = input.now

        let safeW = Double(max(30, min(70, input.config.chargerPacerSafeWatts)))

        // 3. Unplugged -> cool down faster and reset per-plug session state
        if !input.cableAttached {
            if dt > 0 {
                heat = max(0.0, heat - (safeW * safeW * Self.unpluggedCoolGain / Self.baseThermalBudgetW2S) * dt)
            }
            wasCableAttached = false
            sessionPeakWatts = 0
            sessionAdapterKey = ""
            throttleConfirmCount = 0
            sessionThrottleRecorded = false
            isCooling = false
            coolingReason = .none
            phaseEnteredAt = nil
            isAdapterResting = false
            restEnteredAt = nil
            lastRestEndedAt = nil
            stuckHotSince = nil
            return StepResult(
                state: ChargerPacerRuntimeState(
                    heatRatio: heat,
                    effectiveSafeWatts: safeW
                ),
                learnedThrottleEvent: nil,
                profilesDidChange: false
            )
        }

        // 4. Track session peak wattage & voltage-suffixed adapter fingerprint
        if input.adapterRatedWatts > sessionPeakWatts {
            sessionPeakWatts = input.adapterRatedWatts
            sessionAdapterKey = PowerSnapshot.makeAdapterProfileKey(
                adapterID: input.adapterID,
                peakWatts: sessionPeakWatts,
                pdProfiles: input.pdProfiles
            )
        } else if sessionAdapterKey.isEmpty && input.adapterRatedWatts > 0 {
            sessionPeakWatts = input.adapterRatedWatts
            sessionAdapterKey = PowerSnapshot.makeAdapterProfileKey(
                adapterID: input.adapterID,
                peakWatts: sessionPeakWatts,
                pdProfiles: input.pdProfiles
            )
        }

        // 5. Lookup learned multipliers & anchor safe-watts below previously hit throttle ceiling
        var profile = profiles[sessionAdapterKey]
        var effectiveSafeW = max(24.0, safeW * (profile?.safeWattsMultiplier ?? 1.0))
        if let profile, profile.throttleCount > 0, profile.lastThrottledToWatts >= 20 {
            let learnedCeiling = max(24.0, Double(profile.lastThrottledToWatts) - 4.0)
            effectiveSafeW = min(effectiveSafeW, learnedCeiling)
        }
        var effectiveBudget = max(140_000.0, Self.baseThermalBudgetW2S * (profile?.budgetMultiplier ?? 1.0))

        // 6. Check applicability (independent of charge limit toggle so users can protect chargers even while charging to 100%)
        let applies = input.config.engineMode == .hardwareSMC
            && input.config.chargerThermalPacerEnabled
            && (!input.config.chargerPacerThirdPartyOnly || input.isThirdParty)

        if !applies {
            if dt > 0 {
                heat = max(0.0, heat - (effectiveSafeW * effectiveSafeW * Self.coolGain / effectiveBudget) * dt)
            }
            isCooling = false
            coolingReason = .none
            phaseEnteredAt = nil
            isAdapterResting = false
            restEnteredAt = nil
            stuckHotSince = nil
            wasCableAttached = true
            return StepResult(
                state: ChargerPacerRuntimeState(
                    active: false,
                    isCooling: false,
                    coolingReason: .none,
                    heatRatio: heat,
                    sessionPeakWatts: sessionPeakWatts,
                    sessionAdapterKey: sessionAdapterKey,
                    effectiveSafeWatts: effectiveSafeW,
                    effectiveBudgetMultiplier: profile?.budgetMultiplier ?? 1.0,
                    learnedThrottleCount: profile?.throttleCount ?? 0,
                    isAdapterThrottledNow: false
                ),
                learnedThrottleEvent: nil,
                profilesDidChange: false
            )
        }

        // 7. Mid-session thermal throttle detection (self-learning; skip while CHIE disconnects adapter)
        let isThrottledNow = !isAdapterResting
            && wasCableAttached
            && sessionPeakWatts >= Self.minPeakWattsForThrottleDetect
            && input.adapterRatedWatts > 0
            && Double(input.adapterRatedWatts) <= Double(sessionPeakWatts) * Self.throttleDropThresholdRatio

        var learnedEvent: LearnedChargerProfile? = nil
        var profilesDidChange = false
        var justForcedThrottle = false

        if isThrottledNow {
            throttleConfirmCount += 1
            if throttleConfirmCount >= 2 && !sessionThrottleRecorded && !sessionAdapterKey.isEmpty {
                sessionThrottleRecorded = true
                let prev = profile ?? LearnedChargerProfile(
                    key: sessionAdapterKey,
                    peakWatts: sessionPeakWatts,
                    lastThrottledToWatts: input.adapterRatedWatts,
                    throttleCount: 0,
                    budgetMultiplier: 1.0,
                    safeWattsMultiplier: 1.0,
                    lastThrottleDate: input.now
                )
                let updated = LearnedChargerProfile(
                    key: sessionAdapterKey,
                    peakWatts: max(prev.peakWatts, sessionPeakWatts),
                    lastThrottledToWatts: input.adapterRatedWatts,
                    throttleCount: prev.throttleCount + 1,
                    budgetMultiplier: max(0.40, prev.budgetMultiplier * 0.85),
                    safeWattsMultiplier: max(0.75, prev.safeWattsMultiplier * 0.94),
                    lastThrottleDate: input.now
                )
                profiles[sessionAdapterKey] = updated
                profile = updated
                effectiveSafeW = max(24.0, safeW * updated.safeWattsMultiplier)
                if updated.lastThrottledToWatts >= 20 {
                    let learnedCeiling = max(24.0, Double(updated.lastThrottledToWatts) - 4.0)
                    effectiveSafeW = min(effectiveSafeW, learnedCeiling)
                }
                effectiveBudget = max(140_000.0, Self.baseThermalBudgetW2S * updated.budgetMultiplier)
                learnedEvent = updated
                profilesDidChange = true

                heat = 1.0
                isCooling = true
                coolingReason = .adapterThrottled
                phaseEnteredAt = input.now
                justForcedThrottle = true
            }
        } else if !isAdapterResting
            && sessionPeakWatts >= Self.minPeakWattsForThrottleDetect
            && Double(input.adapterRatedWatts) >= Double(sessionPeakWatts) * Self.throttleRecoveryRatio {
            throttleConfirmCount = 0
            sessionThrottleRecorded = false
        }

        wasCableAttached = true

        // 8. Heat bucket integration (proportional to I^2*R ~ P_in^2)
        if dt > 0 && !justForcedThrottle {
            let pIn = isAdapterResting ? 0.0 : max(0.0, input.adapterInputW)
            if pIn > effectiveSafeW {
                heat = min(1.0, heat + ((pIn * pIn - effectiveSafeW * effectiveSafeW) / effectiveBudget) * dt)
            } else {
                let gain = isAdapterResting ? Self.zeroLoadCoolGain : Self.coolGain
                heat = max(0.0, heat - ((effectiveSafeW * effectiveSafeW - pIn * pIn) * gain / effectiveBudget) * dt)
            }
        }

        // 9. Cooling & optional CHIE zero-load adapter rest state machine
        let dwell = phaseEnteredAt.map { input.now.timeIntervalSince($0) } ?? Self.minPhaseDwellSeconds
        let loadShedEnterW = effectiveSafeW
        let loadShedExitW = max(24.0, effectiveSafeW - Self.loadShedExitHysteresisW)
        let canAdapterRestByEnv = input.config.chargerPacerAllowAdapterRest
            && (!input.isClamshell || input.config.allowClamshellDischarge)

        if isAdapterResting {
            let restDwell = restEnteredAt.map { input.now.timeIntervalSince($0) } ?? 0
            let shouldExitRest = !canAdapterRestByEnv
                || input.percent <= Self.adapterRestAbortBatteryPercent
                || restDwell >= Self.adapterRestMaxSeconds
                || (restDwell >= Self.adapterRestMinSeconds && heat <= Self.adapterRestResumeHeatRatio)
            if shouldExitRest {
                isAdapterResting = false
                lastRestEndedAt = input.now
                restEnteredAt = nil
                stuckHotSince = nil
                phaseEnteredAt = input.now
                if heat <= Self.resumeHeatRatio && input.systemLoadW <= loadShedExitW {
                    isCooling = false
                    coolingReason = .none
                } else {
                    isCooling = true
                    coolingReason = .thermalBudget
                }
            }
        } else {
            if input.percent <= Self.emergencyBatteryFloorPercent {
                if isCooling || coolingReason != .none {
                    isCooling = false
                    coolingReason = .none
                    phaseEnteredAt = input.now
                }
            } else if isCooling {
                let throttledNeedsHeadroom = isThrottledNow && input.systemLoadW >= Double(input.adapterRatedWatts) * 0.75
                let stillLoadShed = (coolingReason == .loadShed) && (input.systemLoadW > loadShedExitW)
                let stillHot = heat > Self.resumeHeatRatio
                let dwellFloor: TimeInterval = (coolingReason == .loadShed) ? 20.0 : Self.minPhaseDwellSeconds
                if !throttledNeedsHeadroom && !stillLoadShed && !stillHot && dwell >= dwellFloor {
                    isCooling = false
                    coolingReason = .none
                    phaseEnteredAt = input.now
                }
            } else {
                if input.systemLoadW >= loadShedEnterW {
                    isCooling = true
                    coolingReason = .loadShed
                    phaseEnteredAt = input.now
                } else if isThrottledNow && input.systemLoadW >= Double(input.adapterRatedWatts) * 0.80 {
                    isCooling = true
                    coolingReason = .adapterThrottled
                    phaseEnteredAt = input.now
                } else if heat >= 1.0 && dwell >= Self.minPhaseDwellSeconds {
                    isCooling = true
                    coolingReason = .thermalBudget
                    phaseEnteredAt = input.now
                }
            }

            // Track prolonged stuck-hot bypass where motherboard draw alone prevents cooling
            if heat >= 0.98 && max(input.adapterInputW, input.systemLoadW) >= effectiveSafeW * 0.92 {
                stuckHotSince = stuckHotSince ?? input.now
            } else {
                stuckHotSince = nil
            }
            let sinceLastRest = lastRestEndedAt.map { input.now.timeIntervalSince($0) } ?? Self.adapterRestCooldownSeconds
            let stuckDuration = stuckHotSince.map { input.now.timeIntervalSince($0) } ?? 0
            if canAdapterRestByEnv
                && input.percent >= Self.adapterRestMinBatteryPercent
                && stuckDuration >= Self.adapterRestStuckBypassWaitSeconds
                && sinceLastRest >= Self.adapterRestCooldownSeconds {
                isAdapterResting = true
                isCooling = true
                coolingReason = .adapterRest
                restEnteredAt = input.now
                phaseEnteredAt = input.now
                stuckHotSince = nil
            }
        }

        let pInNow = isAdapterResting ? 0.0 : max(0.0, input.adapterInputW)
        let isEmergencyBypass = input.percent <= Self.emergencyBatteryFloorPercent
        let isHeating = !isAdapterResting && !isEmergencyBypass && pInNow > effectiveSafeW
        let postDwell = phaseEnteredAt.map { input.now.timeIntervalSince($0) } ?? Self.minPhaseDwellSeconds
        var etaSeconds: Int? = nil

        if isAdapterResting {
            let restDwell = restEnteredAt.map { input.now.timeIntervalSince($0) } ?? 0
            let coolRate = (effectiveSafeW * effectiveSafeW * Self.zeroLoadCoolGain) / effectiveBudget
            let byHeat = coolRate > 1e-6 ? max(0.0, heat - Self.adapterRestResumeHeatRatio) / coolRate : Self.adapterRestMaxSeconds
            let targetRemaining = min(
                max(0.0, Self.adapterRestMaxSeconds - restDwell),
                max(max(0.0, Self.adapterRestMinSeconds - restDwell), byHeat)
            )
            etaSeconds = max(1, min(999, Int(ceil(targetRemaining))))
        } else if !isEmergencyBypass {
            if isCooling {
                if coolingReason != .loadShed {
                    let throttledNeedsHeadroom = isThrottledNow && input.systemLoadW >= Double(input.adapterRatedWatts) * 0.75
                    if !throttledNeedsHeadroom && pInNow < effectiveSafeW {
                        let coolRate = ((effectiveSafeW * effectiveSafeW - pInNow * pInNow) * Self.coolGain) / effectiveBudget
                        if coolRate > 1e-6 {
                            let remHeat = max(0.0, heat - Self.resumeHeatRatio)
                            let remDwell = max(0.0, Self.minPhaseDwellSeconds - postDwell)
                            let sec = Int(ceil(max(remHeat / coolRate, remDwell)))
                            etaSeconds = max(1, min(999, sec))
                        }
                    }
                }
            } else if pInNow > effectiveSafeW {
                let heatRate = (pInNow * pInNow - effectiveSafeW * effectiveSafeW) / effectiveBudget
                if heatRate > 1e-6 {
                    let remHeat = max(0.0, 1.0 - heat)
                    let remDwell = max(0.0, Self.minPhaseDwellSeconds - postDwell)
                    let sec = Int(ceil(max(remHeat / heatRate, remDwell)))
                    etaSeconds = max(1, min(999, sec))
                }
            }
        }

        return StepResult(
            state: ChargerPacerRuntimeState(
                active: true,
                isCooling: isCooling,
                coolingReason: coolingReason,
                heatRatio: heat,
                sessionPeakWatts: sessionPeakWatts,
                sessionAdapterKey: sessionAdapterKey,
                effectiveSafeWatts: effectiveSafeW,
                effectiveBudgetMultiplier: profile?.budgetMultiplier ?? 1.0,
                learnedThrottleCount: profile?.throttleCount ?? 0,
                isAdapterThrottledNow: isThrottledNow,
                isHeating: isHeating,
                estimatedSecondsToSwitch: etaSeconds,
                isEmergencyBypass: isEmergencyBypass,
                isAdapterResting: isAdapterResting
            ),
            learnedThrottleEvent: learnedEvent,
            profilesDidChange: profilesDidChange
        )
    }
}
