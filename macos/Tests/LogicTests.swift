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
        print("[PASS] Swift Sankey conservation, policy hysteresis, calibration FSM & schedule tests")
    }

    static func testSankeyConservation() {
        // Case A: Plugged in, charging battery (Adapter 45W -> System 25W + Battery 20W)
        var snap = PowerSnapshot()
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
}
