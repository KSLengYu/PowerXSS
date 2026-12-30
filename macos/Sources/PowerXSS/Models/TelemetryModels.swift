import Foundation

// MARK: - USB-C PD Menu Profile
public struct PDProfileOption: Identifiable, Equatable, Sendable {
    public var id: Int { index }
    public let index: Int
    public let voltageMV: Int
    public let maxCurrentMA: Int
    public let isSelected: Bool

    public var voltageV: Double { Double(voltageMV) / 1000.0 }
    public var currentA: Double { Double(maxCurrentMA) / 1000.0 }
    public var maxWatts: Int { Int((voltageV * currentA).rounded()) }
}

// MARK: - Chip (SoC) Breakdown from IOReport + SMC
public struct SoCPowerBreakdown: Equatable, Sendable {
    public var cpuTotalW: Double = 0
    public var cpuEfficiencyW: Double = 0
    public var cpuPerformanceW: Double = 0
    public var gpuW: Double = 0
    public var aneW: Double = 0
    public var dramW: Double = 0
    public var uncoreW: Double = 0
    public var packageSMC_W: Double = 0 // PHPC / PCPT fallback or envelope

    public var measuredCoresAndMemoryW: Double {
        max(0, cpuTotalW + gpuW + aneW + dramW + uncoreW)
    }

    /// Effective chip draw shown in Sankey (prefers fine IOReport sum when valid, bounded cleanly).
    public var effectiveChipW: Double {
        let sum = measuredCoresAndMemoryW
        if sum > 0.05 { return sum }
        return max(0, packageSMC_W)
    }

    public init(
        cpuTotalW: Double = 0,
        cpuEfficiencyW: Double = 0,
        cpuPerformanceW: Double = 0,
        gpuW: Double = 0,
        aneW: Double = 0,
        dramW: Double = 0,
        uncoreW: Double = 0,
        packageSMC_W: Double = 0
    ) {
        self.cpuTotalW = cpuTotalW
        self.cpuEfficiencyW = cpuEfficiencyW
        self.cpuPerformanceW = cpuPerformanceW
        self.gpuW = gpuW
        self.aneW = aneW
        self.dramW = dramW
        self.uncoreW = uncoreW
        self.packageSMC_W = packageSMC_W
    }
}

// MARK: - Unified Hardware Power & Battery Snapshot
public struct PowerSnapshot: Equatable, Sendable {
    public var timestamp: Date = Date()

    // Percentages
    public var uiPercent: Int = 0               // BUIC / CurrentCapacity
    public var hardwarePercent: Double = 0      // BRSC or RawCurrent/RawMax
    public var systemNativeLimit: Int? = nil    // CHLT byte[0] if active

    // Power flows (Watts, always >= 0 for magnitudes)
    public var adapterInputW: Double = 0        // PDTR or VD0R*ID0R
    public var systemLoadW: Double = 0          // PSTR
    public var batteryNetW: Double = 0          // >0 charging into battery, <0 discharging from battery
    public var displayW: Double = 0             // PDBR
    public var usbExternalW: Double = 0         // USB-C downstream power out
    public var fanW: Double = 0                 // Pb0f
    public var adapterLossW: Double = 0         // PowerTelemetryData.AdapterEfficiencyLoss
    public var soc: SoCPowerBreakdown = SoCPowerBreakdown()

    // Electrical & Thermal
    public var adapterVoltageV: Double = 0      // VD0R
    public var adapterCurrentA: Double = 0      // ID0R
    public var adapterRatedWatts: Int = 0       // AdapterDetails.Watts
    public var adapterDescription: String = ""
    public var adapterID: Int = 0
    public var adapterManufacturer: String = ""
    public var adapterName: String = ""
    public var pdProfiles: [PDProfileOption] = []

    public var batteryVoltageV: Double = 0      // B0AV / Voltage
    public var batteryCurrentA: Double = 0      // B0AC / InstantAmperage
    public var cellVoltagesMV: [Int] = []       // 3-series cell mV
    public var batteryTempC: Double = 0         // max/avg of TB0T, TB1T, TB2T
    public var sensorTempsC: [Double] = []

    // Health & Lifecycle
    public var rawCurrentMAH: Int = 0
    public var rawMaxMAH: Int = 0
    public var nominalMaxMAH: Int = 0
    public var designCapacityMAH: Int = 0
    public var cycleCount: Int = 0
    public var timeRemainingMinutes: Int? = nil

    // Connection & Charger Flags
    public var physicalCableAttached: Bool = false // AC-W > 0 or AdapterDetails non-empty
    public var externalConnected: Bool = false
    public var isCharging: Bool = false
    public var isFullyCharged: Bool = false
    public var magSafeLEDCode: UInt8? = nil        // ACLC
    public var lowPowerModeEnabled: Bool = false

    // Cross-platform Hackintosh (Lenovo Legion) fields
    public var platformMode: PlatformHardwareMode = .current
    public var isPartialACMetering: Bool = false
    public var cpuPackageTempC: Double? = nil
    public var cpuCoreTempsC: [Double] = []
    public var cpuVcoreV: Double? = nil
    public var legion: LegionTelemetrySnapshot = LegionTelemetrySnapshot()

    public init() {}

    public var healthPercent: Double {
        guard designCapacityMAH > 0 else { return 100.0 }
        let ref = rawMaxMAH > 0 ? rawMaxMAH : nominalMaxMAH
        guard ref > 0 else { return 100.0 }
        return min(110.0, (Double(ref) / Double(designCapacityMAH)) * 100.0)
    }

    public var cellDeltaMV: Int? {
        guard let minV = cellVoltagesMV.min(), let maxV = cellVoltagesMV.max(), cellVoltagesMV.count >= 2 else {
            return nil
        }
        return maxV - minV
    }

    public func effectivePercent(useHardware: Bool) -> Int {
        if useHardware && hardwarePercent > 0 {
            return max(0, min(100, Int(hardwarePercent.rounded())))
        }
        return max(0, min(100, uiPercent))
    }

    public var isThirdPartyAdapter: Bool {
        guard physicalCableAttached && adapterRatedWatts > 0 else { return false }
        let mfg = adapterManufacturer.lowercased()
        let name = adapterName.lowercased()
        if mfg.contains("apple") || name.contains("apple") {
            return false
        }
        return adapterID == 0
    }

    public func adapterProfileKey(peakWatts: Int) -> String {
        Self.makeAdapterProfileKey(
            adapterID: adapterID,
            peakWatts: max(peakWatts, adapterRatedWatts),
            pdProfiles: pdProfiles
        )
    }

    public static func makeAdapterProfileKey(
        adapterID: Int,
        peakWatts: Int,
        pdProfiles: [PDProfileOption]
    ) -> String {
        let prefix = adapterID == 0 ? "3p" : "id\(adapterID)"
        let volts = Set(pdProfiles.map { Int($0.voltageV.rounded()) }).filter { $0 > 0 }.sorted()
        if volts.isEmpty {
            return "\(prefix)-\(peakWatts)W"
        }
        let voltList = volts.map(String.init).joined(separator: "-")
        return "\(prefix)-\(peakWatts)W-\(voltList)"
    }
}

// MARK: - Sankey Energy-Conserving Flow Graph
public enum SankeyNodeID: String, CaseIterable, Identifiable, Sendable {
    case adapter
    case batterySource
    case chip
    case display
    case batteryCharge
    case otherSystem

    public var id: String { rawValue }
}

public struct SankeyFlowEdge: Identifiable, Equatable, Sendable {
    public var id: String { "\(from.rawValue)->\(to.rawValue)" }
    public let from: SankeyNodeID
    public let to: SankeyNodeID
    public let watts: Double
}

public struct SankeyGraphModel: Equatable, Sendable {
    public let adapterInW: Double
    public let batteryDischargeW: Double
    public let totalBusW: Double

    public let chipW: Double
    public let displayW: Double
    public let batteryChargeW: Double
    public let otherSystemW: Double // Explicitly unmetered + board/SSD/USB/losses so Left == Right

    public let edges: [SankeyFlowEdge]

    /// Builds a strictly energy-balanced 2-column direct Sankey diagram:
    /// Sources (Adapter, Battery Discharging) -> Loads (SoC, Display, Other/Board, Battery Charging).
    public static func build(from snap: PowerSnapshot) -> SankeyGraphModel {
        if snap.platformMode == .legionHackintosh {
            return buildLegion(from: snap)
        }
        let chargeW = snap.batteryNetW > 0.15 ? snap.batteryNetW : 0
        let dischargeW = snap.batteryNetW < -0.15 ? -snap.batteryNetW : 0
        let rawAdapterW = snap.physicalCableAttached ? max(0, snap.adapterInputW) : 0
        let rawSystemW = max(0.2, snap.systemLoadW)

        if !snap.physicalCableAttached || rawAdapterW <= 0.3 {
            // Running solely on battery (unplugged or CHIE adapter-inhibited)
            let effectiveDischarge = max(dischargeW, rawSystemW)
            return makeBatteryOnly(dischargeW: effectiveDischarge, snap: snap)
        }

        // Keep measured source watts untouched; derive system distribution budget strictly from actual supply minus battery charge
        // so Left (Adapter + Battery Discharge) == Right (Chip + Display + Other + Battery Charge) even under sensor phase skew.
        let effectiveChargeW = min(chargeW, max(0, rawAdapterW - 0.1))
        let totalSupplyW = rawAdapterW + dischargeW
        let availableForSystem = max(0.1, totalSupplyW - effectiveChargeW)
        let rawChip = min(availableForSystem, max(0, snap.soc.effectiveChipW))
        let remainingAfterChip = max(0, availableForSystem - rawChip)
        let rawDisplay = min(remainingAfterChip, max(0, snap.displayW))
        let otherW = max(0, availableForSystem - rawChip - rawDisplay)

        let edges = buildDirectEdges(
            sources: [
                (.adapter, rawAdapterW),
                (.batterySource, dischargeW)
            ],
            sinks: [
                (.chip, rawChip),
                (.display, rawDisplay),
                (.otherSystem, otherW),
                (.batteryCharge, effectiveChargeW)
            ]
        )

        return SankeyGraphModel(
            adapterInW: rawAdapterW,
            batteryDischargeW: dischargeW,
            totalBusW: totalSupplyW,
            chipW: rawChip,
            displayW: rawDisplay,
            batteryChargeW: effectiveChargeW,
            otherSystemW: otherW,
            edges: edges
        )
    }

    private static func makeBatteryOnly(dischargeW: Double, snap: PowerSnapshot) -> SankeyGraphModel {
        let chip = min(dischargeW, max(0, snap.soc.effectiveChipW))
        let rem = max(0, dischargeW - chip)
        let disp = min(rem, max(0, snap.displayW))
        let other = max(0, dischargeW - chip - disp)

        let edges = buildDirectEdges(
            sources: [(.batterySource, dischargeW)],
            sinks: [
                (.chip, chip),
                (.display, disp),
                (.otherSystem, other)
            ]
        )

        return SankeyGraphModel(
            adapterInW: 0,
            batteryDischargeW: dischargeW,
            totalBusW: dischargeW,
            chipW: chip,
            displayW: disp,
            batteryChargeW: 0,
            otherSystemW: other,
            edges: edges
        )
    }

    /// Legion Hackintosh honest Sankey builder:
    /// - DC (battery): total battery discharge is measured directly, so remainder = screen + board (100% conserving).
    /// - AC (partial metering): wall input & backlight watts are unavailable; only measured RAPL + battery charge are shown.
    private static func buildLegion(from snap: PowerSnapshot) -> SankeyGraphModel {
        let cpuCoresW = max(0, snap.soc.cpuTotalW)
        let igpuW = max(0, snap.soc.gpuW)
        let uncoreW = max(0, snap.soc.uncoreW)
        let pkgW = max(snap.soc.packageSMC_W, cpuCoresW + igpuW + uncoreW)

        let onBatteryOnly = !snap.physicalCableAttached || (snap.batteryNetW < -0.15 && !snap.externalConnected)
        if onBatteryOnly {
            let batDisW = snap.batteryNetW < -0.15 ? -snap.batteryNetW : 0
            let dischargeW = max(0.2, max(batDisW, pkgW))
            let chip = min(dischargeW, cpuCoresW)
            let remAfterChip = max(0, dischargeW - chip)
            let igpu = min(remAfterChip, igpuW)
            let boardAndDisplay = max(0, dischargeW - chip - igpu)
            let edges = buildDirectEdges(
                sources: [(.batterySource, dischargeW)],
                sinks: [
                    (.chip, chip),
                    (.display, igpu),
                    (.otherSystem, boardAndDisplay)
                ]
            )
            return SankeyGraphModel(
                adapterInW: 0,
                batteryDischargeW: dischargeW,
                totalBusW: dischargeW,
                chipW: chip,
                displayW: igpu,
                batteryChargeW: 0,
                otherSystemW: boardAndDisplay,
                edges: edges
            )
        }

        let chargeW = snap.batteryNetW > 0.15 ? snap.batteryNetW : 0
        let dischargeW = snap.batteryNetW < -0.15 ? -snap.batteryNetW : 0
        let effectiveCpuW = (cpuCoresW <= 0.05 && igpuW <= 0.05 && uncoreW <= 0.05 && pkgW > 0.05) ? pkgW : cpuCoresW
        let measuredTotal = max(0.2, effectiveCpuW + igpuW + uncoreW + chargeW)
        let adapterMeasuredW = max(0, measuredTotal - dischargeW)

        let edges = buildDirectEdges(
            sources: [
                (.adapter, adapterMeasuredW),
                (.batterySource, dischargeW)
            ],
            sinks: [
                (.chip, effectiveCpuW),
                (.display, igpuW),
                (.otherSystem, uncoreW),
                (.batteryCharge, chargeW)
            ]
        )

        return SankeyGraphModel(
            adapterInW: adapterMeasuredW,
            batteryDischargeW: dischargeW,
            totalBusW: adapterMeasuredW + dischargeW,
            chipW: effectiveCpuW,
            displayW: igpuW,
            batteryChargeW: chargeW,
            otherSystemW: uncoreW,
            edges: edges
        )
    }

    /// Greedy non-crossing waterfall allocation connecting left sources directly to right loads.
    private static func buildDirectEdges(
        sources: [(SankeyNodeID, Double)],
        sinks: [(SankeyNodeID, Double)]
    ) -> [SankeyFlowEdge] {
        let activeSources = sources.filter { $0.1 > 0.05 }
        let activeSinks = sinks.filter { $0.1 > 0.05 }
        guard !activeSources.isEmpty, !activeSinks.isEmpty else { return [] }

        var edges: [SankeyFlowEdge] = []
        var si = 0
        var di = 0
        var srcRem = activeSources[0].1
        var dstRem = activeSinks[0].1

        while si < activeSources.count && di < activeSinks.count {
            let flow = min(srcRem, dstRem)
            if flow > 0.05 {
                edges.append(SankeyFlowEdge(from: activeSources[si].0, to: activeSinks[di].0, watts: flow))
            }
            srcRem -= flow
            dstRem -= flow

            if srcRem <= 1e-6 {
                si += 1
                if si < activeSources.count {
                    srcRem = activeSources[si].1
                }
            }
            if dstRem <= 1e-6 {
                di += 1
                if di < activeSinks.count {
                    dstRem = activeSinks[di].1
                }
            }
        }
        return edges
    }
}
