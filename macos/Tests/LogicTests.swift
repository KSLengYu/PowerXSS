import Foundation

// Self-contained deterministic regression tests for Sankey energy conservation,
// Sailing hysteresis, Thermal pause/resume hysteresis, 5-Stage Calibration FSM, and Schedules.
@main
struct LogicTestsRunner {
    static func expect(_ cond: Bool, _ msg: String, line: Int = #line) {
        if !cond {
            fputs("[FAIL] line \(line): \(msg)\n", stderr)
            exit(1)
        }
    }

    static func approx(_ a: Double, _ b: Double, eps: Double = 1e-6) -> Bool {
        abs(a - b) <= eps
    }

    static func main() {
        testSankeyConservation()
        testSailingAndAutoDischarge()
        testThermalHysteresis()
        testCalibrationStateMachine()
        testScheduleFiring()
        testLegionDecodersAndParsers()
        testLegionSankeyConservation()
        testIntelMacModeAndDecoders()
        testChargerThermalPacer()
        print("[PASS] Swift Sankey conservation, policy hysteresis, calibration FSM, schedule, Legion, Intel Mac & charger pacer tests")
    }

    static func testSankeyConservation() {
        // Case A: Plugged in, charging battery (Adapter 45W -> System 25W + Battery 20W)
        var snap = PowerSnapshot()
        snap.platformMode = .appleSilicon
        snap.physicalCableAttached = true
        snap.adapterInputW = 45.0
        snap.systemLoadW = 25.0
        snap.batteryNetW = 20.0
        snap.soc = SoCPowerBreakdown(cpuTotalW: 9.0, gpuW: 3.0, aneW: 0.5, dramW: 1.5) // 14W
        snap.displayW = 7.0
        let g1 = SankeyGraphModel.build(from: snap)
        let inSum1 = g1.adapterInW + g1.batteryDischargeW
        let outSum1 = g1.chipW + g1.displayW + g1.otherSystemW + g1.batteryChargeW
        expect(approx(inSum1, outSum1), "Charging Sankey must conserve watts: in=\(inSum1) out=\(outSum1)")
        expect(approx(g1.chipW, 14.0) && approx(g1.displayW, 7.0) && approx(g1.otherSystemW, 4.0), "Component split mismatch")

        // Case B: Underpowered adapter + battery assist (Adapter 20W + Battery Discharge 12W -> System 32W)
        var snap2 = snap
        snap2.adapterInputW = 20.0
        snap2.systemLoadW = 32.0
        snap2.batteryNetW = -12.0
        let g2 = SankeyGraphModel.build(from: snap2)
        expect(approx(g2.adapterInW + g2.batteryDischargeW, g2.chipW + g2.displayW + g2.otherSystemW + g2.batteryChargeW),
               "Hybrid assist Sankey must conserve watts")
        expect(g2.batteryDischargeW == 12.0 && g2.batteryChargeW == 0, "Battery discharge source expected")

        // Case B2: Real-world SMC sampling phase skew (PSTR 34.17W > PDTR 29.61W + BatDis 2.00W)
        var snapSkew = snap
        snapSkew.adapterInputW = 29.61
        snapSkew.batteryNetW = -2.00
        snapSkew.systemLoadW = 34.17
        let gSkew = SankeyGraphModel.build(from: snapSkew)
        expect(approx(gSkew.adapterInW + gSkew.batteryDischargeW, gSkew.totalBusW), "Bus must equal exact measured inputs")
        expect(approx(gSkew.totalBusW, gSkew.chipW + gSkew.displayW + gSkew.otherSystemW + gSkew.batteryChargeW),
               "Phase-skewed Sankey must still strictly conserve watts")

        // Case C: Unplugged battery-only
        var snap3 = snap
        snap3.physicalCableAttached = false
        snap3.adapterInputW = 0
        snap3.systemLoadW = 18.0
        snap3.batteryNetW = -18.0
        let g3 = SankeyGraphModel.build(from: snap3)
        expect(g3.adapterInW == 0 && approx(g3.batteryDischargeW, 18.0), "Unplugged must source 18W from battery")
        expect(approx(g3.totalBusW, g3.chipW + g3.displayW + g3.otherSystemW), "Battery-only must conserve watts")

        let sourceNodes: Set<SankeyNodeID> = [.adapter, .batterySource]
        let sinkNodes: Set<SankeyNodeID> = [.chip, .display, .otherSystem, .batteryCharge]
        for (label, g) in [("charging", g1), ("hybrid", g2), ("battery-only", g3)] {
            let edgeSum = g.edges.map(\.watts).reduce(0, +)
            expect(approx(edgeSum, g.totalBusW, eps: 0.1), "\(label) direct edges must conserve watts: sum=\(edgeSum) bus=\(g.totalBusW)")
            for edge in g.edges {
                expect(sourceNodes.contains(edge.from) && sinkNodes.contains(edge.to),
                       "\(label) edge must connect source directly to sink: \(edge.from)->\(edge.to)")
            }
        }
    }

    static func testSailingAndAutoDischarge() {
        var cfg = ChargePolicyConfig()
        cfg.enabled = true
        cfg.engineMode = .hardwareSMC
        cfg.targetLimit = 80
        cfg.sailingEnabled = true
        cfg.sailingDropPercent = 5 // resume at 75%
        cfg.autoDischargeAboveLimit = false

        // At 72% -> charging toward 80%
        let d1 = ChargeDecisionEngine.decide(PolicyDecisionInput(config: cfg, percent: 72, tempC: 31, cableAttached: true))
        expect(!d1.inhibitCharge && !d1.inhibitAdapter && !d1.nextHoldingLatch, "72% should charge")

        // Reaches 80% -> inhibits charging, latches holding, green LED (2)
        let d2 = ChargeDecisionEngine.decide(PolicyDecisionInput(config: cfg, percent: 80, tempC: 31, cableAttached: true))
        expect(d2.inhibitCharge && !d2.inhibitAdapter && d2.nextHoldingLatch && d2.magSafeLED == 2, "80% should hold")

        // Drifts to 77% while latched -> still holding (sailing)
        let d3 = ChargeDecisionEngine.decide(PolicyDecisionInput(config: cfg, percent: 77, tempC: 31, cableAttached: true, wasHoldingAtLimit: true))
        expect(d3.inhibitCharge && d3.nextHoldingLatch, "77% inside sailing window should remain inhibited")

        // Drops to 75% (resumeThreshold) -> resumes charging
        let d4 = ChargeDecisionEngine.decide(PolicyDecisionInput(config: cfg, percent: 75, tempC: 31, cableAttached: true, wasHoldingAtLimit: true))
        expect(!d4.inhibitCharge && !d4.nextHoldingLatch && d4.magSafeLED == 3, "75% should resume charging")

        // Enable auto-discharge when at 88% -> disconnects adapter (inhibitAdapter = true)
        cfg.autoDischargeAboveLimit = true
        let d5 = ChargeDecisionEngine.decide(PolicyDecisionInput(config: cfg, percent: 88, tempC: 31, cableAttached: true))
        expect(d5.inhibitCharge && d5.inhibitAdapter, "88% > 80% with autoDischarge must disconnect adapter")

        // Clamshell mode blocks auto-discharge unless allowClamshellDischarge = true
        let d6 = ChargeDecisionEngine.decide(PolicyDecisionInput(config: cfg, percent: 88, tempC: 31, cableAttached: true, isClamshell: true))
        expect(!d6.inhibitAdapter, "Clamshell should block adapter disconnect by default")
    }

    static func testThermalHysteresis() {
        var cfg = ChargePolicyConfig()
        cfg.engineMode = .hardwareSMC
        cfg.targetLimit = 80
        cfg.heatProtectionEnabled = true
        cfg.heatPauseTempC = 39.0
        cfg.heatResumeHysteresisC = 3.0 // resume <= 36.0°C

        // 39.5°C while charging at 60% -> pauses charging + blinking LED (4)
        let h1 = ChargeDecisionEngine.decide(PolicyDecisionInput(config: cfg, percent: 60, tempC: 39.5, cableAttached: true))
        expect(h1.inhibitCharge && h1.nextHeatLatch && h1.magSafeLED == 4, "39.5°C should trigger heat pause")

        // Cooled slightly to 37.2°C -> still paused due to 3°C hysteresis
        let h2 = ChargeDecisionEngine.decide(PolicyDecisionInput(config: cfg, percent: 60, tempC: 37.2, cableAttached: true, wasHeatPaused: true))
        expect(h2.inhibitCharge && h2.nextHeatLatch, "37.2°C > 36.0°C should remain heat-paused")

        // Cooled to 35.8°C -> resumes charging
        let h3 = ChargeDecisionEngine.decide(PolicyDecisionInput(config: cfg, percent: 60, tempC: 35.8, cableAttached: true, wasHeatPaused: true))
        expect(!h3.inhibitCharge && !h3.nextHeatLatch, "35.8°C should resume charging")
    }

    static func testCalibrationStateMachine() {
        var cfg = ChargePolicyConfig()
        cfg.engineMode = .hardwareSMC
        cfg.targetLimit = 80
        let t0 = Date(timeIntervalSince1970: 1_800_000_000)

        // Step 1 -> reaches 100% -> transitions to Step 2 (soakAtFull)
        let s1 = ChargeDecisionEngine.decide(PolicyDecisionInput(
            config: cfg, percent: 100, tempC: 30, cableAttached: true, calibrationStep: .chargeToFull, now: t0
        ))
        guard case .soakAtFull(let soakUntil)? = s1.nextCalibrationStep else {
            expect(false, "Expected transition to soakAtFull"); return
        }

        // Step 2 -> soak timer elapsed -> transitions to Step 3 (dischargeToLow 15%)
        let s2 = ChargeDecisionEngine.decide(PolicyDecisionInput(
            config: cfg, percent: 100, tempC: 30, cableAttached: true, calibrationStep: .soakAtFull(until: soakUntil), now: soakUntil.addingTimeInterval(1)
        ))
        expect(s2.inhibitAdapter && s2.inhibitCharge, "Step 3 must actively discharge")
        expect(s2.nextCalibrationStep == .dischargeToLow(targetPercent: 15), "Expected dischargeToLow(15)")

        // Step 3 -> reaches 15% -> transitions to Step 4 (restAtLow) and reconnects adapter
        let s3 = ChargeDecisionEngine.decide(PolicyDecisionInput(
            config: cfg, percent: 15, tempC: 30, cableAttached: true, calibrationStep: .dischargeToLow(targetPercent: 15), now: soakUntil.addingTimeInterval(3600)
        ))
        expect(!s3.inhibitAdapter && s3.inhibitCharge, "Step 4 restAtLow must reconnect adapter while holding charge paused")
        guard case .restAtLow(let restUntil)? = s3.nextCalibrationStep else {
            expect(false, "Expected transition to restAtLow"); return
        }

        // Step 4 -> rest timer elapsed -> transitions to Step 5 (rechargeToLimit 80%)
        let s4 = ChargeDecisionEngine.decide(PolicyDecisionInput(
            config: cfg, percent: 15, tempC: 30, cableAttached: true, calibrationStep: .restAtLow(until: restUntil), now: restUntil.addingTimeInterval(1)
        ))
        expect(!s4.inhibitCharge && s4.nextCalibrationStep == .rechargeToLimit(targetPercent: 80), "Expected rechargeToLimit(80)")

        // Step 5 -> reaches 80% -> completes calibration and returns to holdingAtLimit(80)
        let s5 = ChargeDecisionEngine.decide(PolicyDecisionInput(
            config: cfg, percent: 80, tempC: 30, cableAttached: true, calibrationStep: .rechargeToLimit(targetPercent: 80), now: restUntil.addingTimeInterval(3600)
        ))
        expect(s5.calibrationCompleted && s5.nextCalibrationStep == nil && s5.inhibitCharge, "Calibration should finish cleanly at 80%")
    }

    static func testScheduleFiring() {
        var cal = Calendar(identifier: .gregorian)
        cal.timeZone = TimeZone(secondsFromGMT: 0)!
        // 2026-12-25 is a Friday (ISO weekday 5)
        let friMorning = cal.date(from: DateComponents(year: 2026, month: 12, day: 25, hour: 8, minute: 30))!
        var rule = ChargeScheduleRule(enabled: true, hour: 8, minute: 30, weekdays: [1,2,3,4,5], action: .setLimit, limitValue: 75)
        let key1 = ScheduleEvaluator.shouldFire(rule: rule, at: friMorning, calendar: cal)
        expect(key1 == "2026-12-25", "Friday 08:30 should fire weekday rule")
        rule.lastTriggeredDayKey = key1
        expect(ScheduleEvaluator.shouldFire(rule: rule, at: friMorning, calendar: cal) == nil, "Same day must not double-fire")
    }

    static func testLegionDecodersAndParsers() {
        // Real VirtualSMC captured bytes from Lenovo Legion Pro 5 16IAX10
        expect(approx(SMCService.decodeSP96([0x04, 0x98]) ?? -1, 18.375, eps: 1e-4), "PC0C sp96 decode mismatch")
        expect(approx(SMCService.decodeSP96([0x00, 0xb8]) ?? -1, 2.875, eps: 1e-4), "PCPG sp96 decode mismatch")
        expect(approx(SMCService.decodeSP96([0x07, 0xdd]) ?? -1, 31.453125, eps: 1e-4), "PCPT sp96 decode mismatch")
        expect(approx(SMCService.decodeSP78([0x34, 0x00]) ?? -1, 52.0, eps: 1e-4), "TC5C sp78 decode mismatch")
        expect(approx(SMCService.decodeSP3C([0x11, 0xa4]) ?? -1, 1.1025390625, eps: 1e-4), "VC0C sp3c decode mismatch")

        let ecRaw = "mode 0x2 (balanced), ac 1, pl 1, target 70/125 W, active 70/125 W, tau 56 s, hw_max 145/210 W, guard 1 (cap 0 W), skin 1 (sen1 41 C, cap 0 W), epp 1 (relay 64), pkg 46 C 15 W, mchbar mapped, rewrites 1, wakes 0"
        let ec = LegionPlatformService.parseECStatus(ecRaw)
        expect(ec.available && ec.mode == .balanced && ec.onAC == true && ec.plManaged, "EC mode/ac/pl parse failed")
        expect(ec.activePL1W == 70 && ec.activePL2W == 125 && ec.tauSeconds == 56, "EC PL/tau parse failed")
        expect(ec.skinTempC == 41 && ec.epp == 64 && ec.pkgTempC == 46 && ec.pkgPowerW == 15, "EC temp/epp/pkg parse failed")

        let gpuRaw = "RTX 5070 Laptop | P8 | Core:   0.0% (2835 MHz) | Mem:   0.0% ( 405 MHz) | Vid: 600 MHz | NVDEC:   0.0% | NVENC:   0.0% | VRAM: 0 / 7751 MB | Temp: 46 C"
        let gpu = LegionPlatformService.parseNvGpuStat(gpuRaw)
        expect(gpu != nil && gpu?.pState == "P8" && gpu?.coreClockMHz == 2835 && gpu?.memClockMHz == 405, "nvgpu_stat core/mem parse failed")
        expect(gpu?.vramUsedMB == 0 && gpu?.vramTotalMB == 7751 && gpu?.tempC == 46, "nvgpu_stat vram/temp parse failed")

        // Backwards compatibility: old saved config JSON without new Legion fields must decode cleanly
        let legacyJSON = #"{"enabled":true,"engineMode":"hardwareSMC","targetLimit":85}"#.data(using: .utf8)!
        let decoded = try? JSONDecoder().decode(ChargePolicyConfig.self, from: legacyJSON)
        expect(decoded?.targetLimit == 85 && decoded?.menuShowECMode == false && decoded?.legionWantedConservation == nil,
               "Legacy ChargePolicyConfig JSON must decode with defaults")
    }

    static func testLegionSankeyConservation() {
        // Case A: AC partial metering (no fake wall/board watts)
        var ac = PowerSnapshot()
        ac.platformMode = .legionHackintosh
        ac.physicalCableAttached = true
        ac.externalConnected = true
        ac.isPartialACMetering = true
        ac.batteryNetW = 12.0
        ac.soc = SoCPowerBreakdown(cpuTotalW: 18.0, gpuW: 3.0, uncoreW: 10.0, packageSMC_W: 31.0)
        let gAC = SankeyGraphModel.build(from: ac)
        expect(approx(gAC.adapterInW, 43.0) && approx(gAC.totalBusW, 43.0), "Legion AC should sum measured RAPL + charge only")
        expect(approx(gAC.chipW, 18.0) && approx(gAC.displayW, 3.0) && approx(gAC.otherSystemW, 10.0) && approx(gAC.batteryChargeW, 12.0),
               "Legion AC sink split mismatch")

        // Case B: DC battery-only (strictly energy-conserving with remainder = board + display)
        var dc = PowerSnapshot()
        dc.platformMode = .legionHackintosh
        dc.physicalCableAttached = false
        dc.externalConnected = false
        dc.isPartialACMetering = false
        dc.batteryNetW = -28.0
        dc.soc = SoCPowerBreakdown(cpuTotalW: 9.0, gpuW: 2.0, uncoreW: 4.0, packageSMC_W: 15.0)
        let gDC = SankeyGraphModel.build(from: dc)
        expect(gDC.adapterInW == 0 && approx(gDC.batteryDischargeW, 28.0), "Legion DC discharge mismatch")
        expect(approx(gDC.chipW + gDC.displayW + gDC.otherSystemW, 28.0) && approx(gDC.otherSystemW, 17.0),
               "Legion DC remainder must equal battery - cores - igpu")
    }

    static func testIntelMacModeAndDecoders() {
        expect(PlatformHardwareMode.detectX86Mode(hasVirtualSMC: false, hasIdeaVPC: false) == .intelMac, "Real Intel Mac detection")
        expect(PlatformHardwareMode.detectX86Mode(hasVirtualSMC: true, hasIdeaVPC: false) == .legionHackintosh, "VirtualSMC -> Hackintosh")
        expect(PlatformHardwareMode.detectX86Mode(hasVirtualSMC: false, hasIdeaVPC: true) == .legionHackintosh, "IdeaVPC -> Hackintosh")
        expect(PlatformHardwareMode.intelMac.usesAppleSMCHelper && !PlatformHardwareMode.legionHackintosh.usesAppleSMCHelper, "usesAppleSMCHelper flag")

        expect(approx(SMCService.decodeSP87([0x0A, 0x80]) ?? -1, 21.0, eps: 1e-4), "sp87 decode")
        expect(approx(SMCService.decodeFP88([0x14, 0x80]) ?? -1, 20.5, eps: 1e-4), "fp88 decode")

        var intel = PowerSnapshot()
        intel.platformMode = .intelMac
        intel.physicalCableAttached = true
        intel.adapterInputW = 60.0
        intel.systemLoadW = 30.0
        intel.batteryNetW = 30.0
        intel.soc = SoCPowerBreakdown(cpuTotalW: 12.0, gpuW: 4.0, packageSMC_W: 16.0)
        intel.displayW = 8.0
        let g = SankeyGraphModel.build(from: intel)
        expect(approx(g.adapterInW, 60.0) && approx(g.chipW, 16.0) && approx(g.displayW, 8.0) && approx(g.otherSystemW, 6.0) && approx(g.batteryChargeW, 30.0),
               "Intel Mac Sankey conservation")
    }

    static func testChargerThermalPacer() {
        var cfg = ChargePolicyConfig()
        cfg.enabled = true
        cfg.engineMode = .hardwareSMC
        cfg.targetLimit = 85
        cfg.sailingEnabled = true
        cfg.sailingDropPercent = 5
        cfg.chargerThermalPacerEnabled = true
        cfg.chargerPacerThirdPartyOnly = true
        cfg.chargerPacerSafeWatts = 45

        let pd100: [PDProfileOption] = [
            PDProfileOption(index: 0, voltageMV: 5000, maxCurrentMA: 3000, isSelected: false),
            PDProfileOption(index: 1, voltageMV: 9000, maxCurrentMA: 3000, isSelected: false),
            PDProfileOption(index: 2, voltageMV: 12000, maxCurrentMA: 3000, isSelected: false),
            PDProfileOption(index: 3, voltageMV: 15000, maxCurrentMA: 3000, isSelected: false),
            PDProfileOption(index: 4, voltageMV: 20000, maxCurrentMA: 5000, isSelected: true)
        ]

        let t0 = Date(timeIntervalSince1970: 1_800_000_000)

        // 1. Heat accumulation (~58s at 95W with 45W safe) -> thermalBudget cooling -> ~105s cooling at 28W -> exits
        let pacer = ChargerThermalPacer()
        var now = t0
        var last = pacer.step(ChargerThermalPacer.Input(
            config: cfg, cableAttached: true, isThirdParty: true, adapterID: 0,
            adapterRatedWatts: 100, pdProfiles: pd100, adapterInputW: 95, systemLoadW: 28, percent: 60, now: now
        ))
        expect(last.state.active && !last.state.isCooling, "Initial tick should be active and charging")

        var enteredCoolingAt: Int? = nil
        for sec in 1...80 {
            now = t0.addingTimeInterval(TimeInterval(sec))
            last = pacer.step(ChargerThermalPacer.Input(
                config: cfg, cableAttached: true, isThirdParty: true, adapterID: 0,
                adapterRatedWatts: 100, pdProfiles: pd100, adapterInputW: 95, systemLoadW: 28, percent: 60, now: now
            ))
            if sec == 10 {
                expect(last.state.isHeating, "Expected isHeating true at 95W")
                expect(last.state.estimatedSecondsToSwitch != nil && (40...55).contains(last.state.estimatedSecondsToSwitch!),
                       "Expected heating ETA in 40...55s at sec=10, got \(String(describing: last.state.estimatedSecondsToSwitch))")
            }
            if last.state.isCooling {
                enteredCoolingAt = sec
                break
            }
        }
        expect(enteredCoolingAt != nil && (55...62).contains(enteredCoolingAt!),
               "Expected thermalBudget cooling around 57s, got \(String(describing: enteredCoolingAt))")
        expect(last.state.coolingReason == .thermalBudget && last.state.heatRatio >= 1.0,
               "Cooling reason must be thermalBudget at full heat")

        var exitedCoolingAt: Int? = nil
        let coolStart = enteredCoolingAt!
        for sec in (coolStart + 1)...(coolStart + 250) {
            now = t0.addingTimeInterval(TimeInterval(sec))
            last = pacer.step(ChargerThermalPacer.Input(
                config: cfg, cableAttached: true, isThirdParty: true, adapterID: 0,
                adapterRatedWatts: 100, pdProfiles: pd100, adapterInputW: 28, systemLoadW: 28, percent: 60, now: now
            ))
            if sec == coolStart + 1 {
                expect(last.state.isCooling, "Expected isCooling true immediately after entering thermalBudget")
                expect(last.state.estimatedSecondsToSwitch != nil && (195...225).contains(last.state.estimatedSecondsToSwitch!),
                       "Expected cooling ETA in 195...225s with coolGain=1.0, got \(String(describing: last.state.estimatedSecondsToSwitch))")
            }
            if !last.state.isCooling {
                exitedCoolingAt = sec - coolStart
                break
            }
        }
        expect(exitedCoolingAt != nil && (200...225).contains(exitedCoolingAt!),
               "Expected exit cooling around 210s with coolGain=1.0, got \(String(describing: exitedCoolingAt))")
        expect(last.state.heatRatio <= ChargerThermalPacer.resumeHeatRatio, "Heat must cool below resume ratio")

        // 2. Load-aware shedding with hysteresis (enter >= 45W, hold at 40W, exit at 30W after 20s dwell)
        let loadPacer = ChargerThermalPacer()
        var lt = t0
        let ls1 = loadPacer.step(ChargerThermalPacer.Input(
            config: cfg, cableAttached: true, isThirdParty: true, adapterID: 0,
            adapterRatedWatts: 100, pdProfiles: pd100, adapterInputW: 50, systemLoadW: 50, percent: 70, now: lt
        ))
        expect(ls1.state.isCooling && ls1.state.coolingReason == .loadShed, "SystemLoad 50W >= 45W must trigger loadShed")

        lt = t0.addingTimeInterval(25)
        let ls2 = loadPacer.step(ChargerThermalPacer.Input(
            config: cfg, cableAttached: true, isThirdParty: true, adapterID: 0,
            adapterRatedWatts: 100, pdProfiles: pd100, adapterInputW: 40, systemLoadW: 40, percent: 70, now: lt
        ))
        expect(ls2.state.isCooling && ls2.state.coolingReason == .loadShed, "40W > 37W exit hysteresis must hold loadShed")

        lt = t0.addingTimeInterval(35)
        let ls3 = loadPacer.step(ChargerThermalPacer.Input(
            config: cfg, cableAttached: true, isThirdParty: true, adapterID: 0,
            adapterRatedWatts: 100, pdProfiles: pd100, adapterInputW: 30, systemLoadW: 30, percent: 70, now: lt
        ))
        expect(!ls3.state.isCooling && ls3.state.coolingReason == .none, "30W <= 37W after >= 20s dwell must exit loadShed")

        // 3. Genuine Apple adapter exemption when chargerPacerThirdPartyOnly is true
        let applePacer = ChargerThermalPacer()
        let ap1 = applePacer.step(ChargerThermalPacer.Input(
            config: cfg, cableAttached: true, isThirdParty: false, adapterID: 0x1645,
            adapterRatedWatts: 140, pdProfiles: pd100, adapterInputW: 120, systemLoadW: 80, percent: 50, now: t0
        ))
        expect(!ap1.state.active && !ap1.state.isCooling, "Apple adapter must be exempt when third-party only is on")

        // Check PowerSnapshot.isThirdPartyAdapter helper
        var snapApple = PowerSnapshot()
        snapApple.physicalCableAttached = true
        snapApple.adapterRatedWatts = 140
        snapApple.adapterID = 0x1645
        snapApple.adapterManufacturer = "Apple Inc."
        expect(!snapApple.isThirdPartyAdapter, "Apple adapter snapshot must not be third-party")
        var snapZeroApple = snapApple
        snapZeroApple.adapterID = 0
        expect(!snapZeroApple.isThirdPartyAdapter, "Apple manufacturer name must still exempt even with ID 0")
        var snap3p = PowerSnapshot()
        snap3p.physicalCableAttached = true
        snap3p.adapterRatedWatts = 100
        snap3p.adapterID = 0
        snap3p.adapterDescription = "pd charger"
        snap3p.pdProfiles = pd100
        expect(snap3p.isThirdPartyAdapter, "Generic PD charger with ID 0 must be detected as third-party")
        expect(snap3p.adapterProfileKey(peakWatts: 100) == "3p-100W-5-9-12-15-20", "Adapter profile key format mismatch")

        // 4. Self-learning mid-session throttle drop (100W -> 34W for 2 consecutive ticks)
        let learnPacer = ChargerThermalPacer()
        _ = learnPacer.step(ChargerThermalPacer.Input(
            config: cfg, cableAttached: true, isThirdParty: true, adapterID: 0,
            adapterRatedWatts: 100, pdProfiles: pd100, adapterInputW: 85, systemLoadW: 25, percent: 65, now: t0
        ))
        let drop1 = learnPacer.step(ChargerThermalPacer.Input(
            config: cfg, cableAttached: true, isThirdParty: true, adapterID: 0,
            adapterRatedWatts: 34, pdProfiles: pd100, adapterInputW: 32, systemLoadW: 25, percent: 65, now: t0.addingTimeInterval(6)
        ))
        expect(!drop1.profilesDidChange && drop1.learnedThrottleEvent == nil, "Single throttle tick must wait for confirmation")

        let drop2 = learnPacer.step(ChargerThermalPacer.Input(
            config: cfg, cableAttached: true, isThirdParty: true, adapterID: 0,
            adapterRatedWatts: 34, pdProfiles: pd100, adapterInputW: 32, systemLoadW: 25, percent: 65, now: t0.addingTimeInterval(12)
        ))
        expect(drop2.profilesDidChange && drop2.learnedThrottleEvent != nil, "Two consecutive throttle ticks must confirm and learn")
        let learned = drop2.learnedThrottleEvent!
        expect(learned.key == "3p-100W-5-9-12-15-20" && learned.peakWatts == 100 && learned.lastThrottledToWatts == 34 && learned.throttleCount == 1,
               "Learned profile fields mismatch: \(learned)")
        expect(approx(learned.budgetMultiplier, 0.85) && approx(learned.safeWattsMultiplier, 0.94),
               "Learned multipliers must tighten to 0.85 / 0.94")
        expect(drop2.state.isCooling && drop2.state.coolingReason == .adapterThrottled && drop2.state.heatRatio == 1.0,
               "Confirmed throttle drop must force immediate adapterThrottled cooling")

        // 5. ChargeDecisionEngine integration
        let dCool = ChargeDecisionEngine.decide(PolicyDecisionInput(
            config: cfg, percent: 75, tempC: 31, cableAttached: true,
            chargerPacerCooling: true, chargerPacerLoadShed: false, chargerPacerHeatPercent: 92, chargerPacerEtaSeconds: 60, adapterRatedWatts: 100
        ))
        expect(dCool.action == .chargerThermalCooling(ratedW: 100, heatPercent: 92, loadShed: false, adapterRest: false, etaSeconds: 60), "Expected chargerThermalCooling action")
        expect(dCool.inhibitCharge && !dCool.inhibitAdapter && dCool.magSafeLED == 3 && !dCool.nextHoldingLatch,
               "Cooling must bypass charge, keep steady amber LED (3), and keep holdingLatch false")

        let dEmergency = ChargeDecisionEngine.decide(PolicyDecisionInput(
            config: cfg, percent: 18, tempC: 31, cableAttached: true,
            chargerPacerCooling: true, chargerPacerLoadShed: true, chargerPacerHeatPercent: 100, adapterRatedWatts: 100
        ))
        expect(!dEmergency.inhibitCharge && dEmergency.action == .chargingToLimit(target: 85),
               "Emergency floor <= 20% must bypass charger pacer")

        let dTopUp = ChargeDecisionEngine.decide(PolicyDecisionInput(
            config: cfg, percent: 75, tempC: 31, cableAttached: true, manualTopUp: true,
            chargerPacerCooling: true, chargerPacerLoadShed: false, chargerPacerHeatPercent: 100, chargerPacerEtaSeconds: 60, adapterRatedWatts: 100
        ))
        expect(dTopUp.inhibitCharge && !dTopUp.inhibitAdapter && !dTopUp.clearManualTopUp && dTopUp.action == .chargerThermalCooling(ratedW: 100, heatPercent: 100, loadShed: false, adapterRest: false, etaSeconds: 60),
               "Manual top-up must still honor charger thermal cooling without clearing top-up")

        // 5b. Charge limit disabled (config.enabled = false) must still run charger pacer and battery heat protection
        var cfgNoLimit = cfg
        cfgNoLimit.enabled = false
        let noLimitPacer = ChargerThermalPacer()
        let nlStep = noLimitPacer.step(ChargerThermalPacer.Input(
            config: cfgNoLimit, cableAttached: true, isThirdParty: true, adapterID: 0,
            adapterRatedWatts: 100, pdProfiles: pd100, adapterInputW: 80, systemLoadW: 50, percent: 75, now: t0
        ))
        expect(nlStep.state.active && nlStep.state.isCooling && nlStep.state.coolingReason == .loadShed,
               "Charger pacer must remain active even when charge limit toggle is off")

        let dNoLimitCool = ChargeDecisionEngine.decide(PolicyDecisionInput(
            config: cfgNoLimit, percent: 75, tempC: 31, cableAttached: true,
            chargerPacerCooling: true, chargerPacerLoadShed: false, chargerPacerHeatPercent: 90, chargerPacerEtaSeconds: 50, adapterRatedWatts: 100
        ))
        expect(dNoLimitCool.inhibitCharge && !dNoLimitCool.inhibitAdapter && dNoLimitCool.magSafeLED == 3
               && dNoLimitCool.action == .chargerThermalCooling(ratedW: 100, heatPercent: 90, loadShed: false, adapterRest: false, etaSeconds: 50),
               "Charge limit off must still enforce charger thermal cooling")

        let dNoLimitHeat = ChargeDecisionEngine.decide(PolicyDecisionInput(
            config: cfgNoLimit, percent: 75, tempC: 40.0, cableAttached: true,
            chargerPacerCooling: false, chargerPacerLoadShed: false, chargerPacerHeatPercent: 0, adapterRatedWatts: 100
        ))
        expect(dNoLimitHeat.inhibitCharge && dNoLimitHeat.nextHeatLatch && dNoLimitHeat.magSafeLED == 4,
               "Charge limit off must still enforce battery overheat pause")

        // 5c. Learned ceiling anchors safe watts <= lastThrottledToWatts - 4W (34W -> <= 30W)
        let anchoredProfile = LearnedChargerProfile(
            key: "3p-100W-5-9-12-15-20", peakWatts: 100, lastThrottledToWatts: 34,
            throttleCount: 1, budgetMultiplier: 0.85, safeWattsMultiplier: 0.94, lastThrottleDate: t0
        )
        let anchoredPacer = ChargerThermalPacer(profiles: [anchoredProfile.key: anchoredProfile])
        let a1 = anchoredPacer.step(ChargerThermalPacer.Input(
            config: cfg, cableAttached: true, isThirdParty: true, adapterID: 0,
            adapterRatedWatts: 100, pdProfiles: pd100, adapterInputW: 33, systemLoadW: 33, percent: 80, now: t0
        ))
        expect(a1.state.effectiveSafeWatts <= 30.0, "Learned 34W throttle must anchor effectiveSafeWatts <= 30W")
        let a2 = anchoredPacer.step(ChargerThermalPacer.Input(
            config: cfg, cableAttached: true, isThirdParty: true, adapterID: 0,
            adapterRatedWatts: 100, pdProfiles: pd100, adapterInputW: 33, systemLoadW: 33, percent: 80, now: t0.addingTimeInterval(20)
        ))
        expect(a2.state.heatRatio > a1.state.heatRatio, "33W bypass load above anchored 30W ceiling must accumulate heat instead of falsely cooling")

        // 5d. Optional CHIE zero-load adapter rest when stuck hot at >= 50% and not clamshell
        var cfgRest = cfg
        cfgRest.chargerPacerAllowAdapterRest = true
        let restPacer = ChargerThermalPacer(profiles: [anchoredProfile.key: anchoredProfile])
        var rt = t0
        var rLast = restPacer.step(ChargerThermalPacer.Input(
            config: cfgRest, cableAttached: true, isThirdParty: true, adapterID: 0,
            adapterRatedWatts: 100, pdProfiles: pd100, adapterInputW: 95, systemLoadW: 25, percent: 75, now: rt
        ))
        // First heat up to 100% under 95W charging (~42s with learned 30W ceiling & 0.85 budget)
        for sec in stride(from: 6, through: 60, by: 6) {
            rt = t0.addingTimeInterval(TimeInterval(sec))
            rLast = restPacer.step(ChargerThermalPacer.Input(
                config: cfgRest, cableAttached: true, isThirdParty: true, adapterID: 0,
                adapterRatedWatts: 100, pdProfiles: pd100, adapterInputW: 95, systemLoadW: 25, percent: 75, now: rt
            ))
            if rLast.state.heatRatio >= 1.0 { break }
        }
        expect(rLast.state.heatRatio >= 1.0, "Precondition: heat must reach 1.0 before stuck-hot bypass test")

        // Now motherboard alone draws 36W (> 30W ceiling) while hot for >= 24s -> enters CHIE adapter rest
        let hotStart = rt
        var enteredRest = false
        for sec in stride(from: 6, through: 42, by: 6) {
            rt = hotStart.addingTimeInterval(TimeInterval(sec))
            rLast = restPacer.step(ChargerThermalPacer.Input(
                config: cfgRest, cableAttached: true, isThirdParty: true, adapterID: 0,
                adapterRatedWatts: 100, pdProfiles: pd100, adapterInputW: 36, systemLoadW: 36, percent: 75, now: rt
            ))
            if rLast.state.isAdapterResting {
                enteredRest = true
                break
            }
        }
        expect(enteredRest && rLast.state.coolingReason == .adapterRest, "Stuck-hot bypass must enter CHIE adapter rest")

        // Transient 0W rated watts during active adapter rest must NOT trigger false throttle learning
        let restStart = rt
        var exitedRestAt: Int? = nil
        for sec in stride(from: 6, through: 72, by: 6) {
            rt = restStart.addingTimeInterval(TimeInterval(sec))
            rLast = restPacer.step(ChargerThermalPacer.Input(
                config: cfgRest, cableAttached: true, isThirdParty: true, adapterID: 0,
                adapterRatedWatts: 0, pdProfiles: pd100, adapterInputW: 0, systemLoadW: 36, percent: 75, now: rt
            ))
            expect(!rLast.profilesDidChange && rLast.learnedThrottleEvent == nil,
                   "Adapter rest must not trigger false throttle learning")
            if !rLast.state.isAdapterResting {
                exitedRestAt = sec
                break
            }
        }
        expect(exitedRestAt != nil && (45...66).contains(exitedRestAt!),
               "Adapter rest must exit within 45...60s (sampled at 6s step), got \(String(describing: exitedRestAt))")

        // Adapter rest blocked at 45% or in clamshell (even when stuck at heat = 1.0 under 36W bypass)
        let lowBatRest = ChargerThermalPacer(profiles: [anchoredProfile.key: anchoredProfile])
        for sec in stride(from: 0, through: 108, by: 6) {
            let loadW = sec < 54 ? 25.0 : 36.0
            let pIn = sec < 54 ? 95.0 : 36.0
            let sLow = lowBatRest.step(ChargerThermalPacer.Input(
                config: cfgRest, cableAttached: true, isThirdParty: true, adapterID: 0,
                adapterRatedWatts: 100, pdProfiles: pd100, adapterInputW: pIn, systemLoadW: loadW, percent: 45, now: t0.addingTimeInterval(TimeInterval(sec))
            ))
            expect(!sLow.state.isAdapterResting, "Adapter rest must be blocked at 45%")
        }
        let clamRest = ChargerThermalPacer(profiles: [anchoredProfile.key: anchoredProfile])
        for sec in stride(from: 0, through: 108, by: 6) {
            let loadW = sec < 54 ? 25.0 : 36.0
            let pIn = sec < 54 ? 95.0 : 36.0
            let sClam = clamRest.step(ChargerThermalPacer.Input(
                config: cfgRest, cableAttached: true, isThirdParty: true, adapterID: 0,
                adapterRatedWatts: 100, pdProfiles: pd100, adapterInputW: pIn, systemLoadW: loadW, percent: 75, isClamshell: true, now: t0.addingTimeInterval(TimeInterval(sec))
            ))
            expect(!sClam.state.isAdapterResting, "Adapter rest must be blocked in clamshell without allowClamshellDischarge")
        }

        // ChargeDecisionEngine allows adapter rest even while holding at target limit (80%)
        var cfgHold = cfgRest
        cfgHold.targetLimit = 80
        let dHoldRest = ChargeDecisionEngine.decide(PolicyDecisionInput(
            config: cfgHold, percent: 80, tempC: 31, cableAttached: true, wasHoldingAtLimit: true,
            chargerPacerCooling: true, chargerPacerAdapterRest: true, chargerPacerHeatPercent: 100, chargerPacerEtaSeconds: 45, adapterRatedWatts: 100
        ))
        expect(dHoldRest.inhibitAdapter && dHoldRest.inhibitCharge && dHoldRest.nextHoldingLatch,
               "Adapter rest must disconnect adapter while preserving holding latch at 80%")

        // 6. Legacy JSON backwards compatibility
        let legacyJSON = #"{"enabled":true,"engineMode":"hardwareSMC","targetLimit":85}"#.data(using: .utf8)!
        let decoded = try? JSONDecoder().decode(ChargePolicyConfig.self, from: legacyJSON)
        expect(decoded != nil && decoded?.chargerThermalPacerEnabled == false && decoded?.chargerPacerThirdPartyOnly == true && decoded?.chargerPacerSafeWatts == 45 && decoded?.chargerPacerAllowAdapterRest == false,
               "Legacy ChargePolicyConfig JSON must decode new charger pacer fields with safe defaults")

        // 7. Unplugged placeholder AdapterDetails({"FamilyCode": 0}) must not report cable attached
        expect(!BatteryIOService.hasRealAdapterDetails(["FamilyCode": 0]),
               "Placeholder FamilyCode:0 dictionary must not count as real adapter")
        expect(BatteryIOService.hasRealAdapterDetails(["FamilyCode": 0, "Watts": 34]),
               "AdapterDetails with positive Watts must count as real adapter")
        let dUnplugged = ChargeDecisionEngine.decide(PolicyDecisionInput(
            config: cfg, percent: 85, tempC: 31, cableAttached: false
        ))
        expect(dUnplugged.action == .onBattery && !dUnplugged.inhibitCharge && dUnplugged.clearManualTopUp,
               "Unplugged decision must return .onBattery with inhibitCharge=false and clearManualTopUp=true")

        // 8. Regressions for review fixes: duplicate URL query keys, manualTopUp+autoDischarge, LaunchAgent XML, HealthStore open failure
        let dupURL = URL(string: "powerxss://limit?value=80&VALUE=90")!
        let parsedQuery = ChargeCoordinator.parseURLQuery(dupURL)
        expect(parsedQuery["value"] == "90", "Duplicate URL query keys must not trap and keep last value")

        var cfgAutoDis = cfg
        cfgAutoDis.targetLimit = 80
        cfgAutoDis.autoDischargeAboveLimit = true
        let top1 = ChargeDecisionEngine.decide(PolicyDecisionInput(
            config: cfgAutoDis, percent: 100, tempC: 30, cableAttached: true, manualTopUp: true
        ))
        expect(!top1.clearManualTopUp, "manualTopUp at 100% with autoDischargeAboveLimit must keep flag until unplug")
        let top2 = ChargeDecisionEngine.decide(PolicyDecisionInput(
            config: cfgAutoDis, percent: 100, tempC: 30, cableAttached: true, manualTopUp: !top1.clearManualTopUp
        ))
        expect(!top2.inhibitAdapter, "Next tick after reaching 100% must not immediately auto-discharge")

        let xmlPath = "/Applications/Tools & Utils/PowerXSS.app/Contents/MacOS/PowerXSS"
        if let plistData = ChargeCoordinator.buildLaunchAgentPlistData(executablePath: xmlPath),
           let plistObj = try? PropertyListSerialization.propertyList(from: plistData, format: nil) as? [String: Any],
           let progArgs = plistObj["ProgramArguments"] as? [String] {
            expect(progArgs.first == xmlPath, "LaunchAgent plist must round-trip '&' in executable path")
        } else {
            expect(false, "LaunchAgent plist serialization failed for path with '&'")
        }

        let badStore = HealthStore(dbURL: URL(fileURLWithPath: "/nonexistent_pxss_dir_12345/battery_health.sqlite3"))
        expect(!badStore.isDatabaseOpen, "HealthStore must close and nil db handle when sqlite3_open fails")
    }
}
