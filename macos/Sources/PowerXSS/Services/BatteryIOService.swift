import Foundation
import IOKit
import IOKit.ps

/// Reads rich battery, cell-balance, USB-C PD profiles, downstream port draw, and adapter loss from AppleSmartBattery & IOPS.
public final class BatteryIOService: @unchecked Sendable {
    public struct BatteryIOTelemetry {
        public var uiPercent: Int = 0
        public var rawCurrentMAH: Int = 0
        public var rawMaxMAH: Int = 0
        public var nominalMaxMAH: Int = 0
        public var designMAH: Int = 0
        public var cycleCount: Int = 0
        public var voltageMV: Int = 0
        public var amperageMA: Int = 0
        public var tempC: Double = 0
        public var isCharging: Bool = false
        public var externalConnected: Bool = false
        public var fullyCharged: Bool = false
        public var timeRemainingMin: Int? = nil

        public var adapterWatts: Int = 0
        public var adapterVoltageMV: Int = 0
        public var adapterCurrentMA: Int = 0
        public var adapterDesc: String = ""
        public var adapterID: Int = 0
        public var adapterManufacturer: String = ""
        public var adapterName: String = ""
        public var adapterDictNonEmpty: Bool = false
        public var pdProfiles: [PDProfileOption] = []

        public var cellVoltagesMV: [Int] = []
        public var adapterPowerTelemetryW: Double? = nil
        public var systemLoadTelemetryW: Double? = nil
        public var adapterLossW: Double = 0
        public var usbDownstreamW: Double = 0
    }

    public init() {}

    public static func hasRealAdapterDetails(_ adapter: [String: Any]) -> Bool {
        if ((adapter["Watts"] as? Int) ?? 0) > 0 { return true }
        if ((adapter["AdapterVoltage"] as? Int) ?? 0) > 0 { return true }
        if ((adapter["Current"] as? Int) ?? 0) > 0 { return true }
        if ((adapter["FamilyCode"] as? Int) ?? 0) != 0 { return true }
        if ((adapter["AdapterID"] as? Int) ?? 0) != 0 { return true }
        if let menu = adapter["UsbHvcMenu"] as? [[String: Any]], !menu.isEmpty { return true }
        return false
    }

    public func sample() -> BatteryIOTelemetry {
        var out = BatteryIOTelemetry()

        // 1. Time remaining & fallback percentage from IOPSCopyPowerSourcesInfo
        var iopsPercent: Int? = nil
        if let blob = IOPSCopyPowerSourcesInfo()?.takeRetainedValue(),
           let list = IOPSCopyPowerSourcesList(blob)?.takeRetainedValue() as? [CFTypeRef],
           let first = list.first,
           let desc = IOPSGetPowerSourceDescription(blob, first)?.takeUnretainedValue() as? [String: Any] {
            if let cur = desc[kIOPSCurrentCapacityKey as String] as? Int,
               let maxCap = desc[kIOPSMaxCapacityKey as String] as? Int,
               maxCap > 0 {
                iopsPercent = min(100, max(0, Int((Double(cur) / Double(maxCap) * 100.0).rounded())))
            }
            if let isChg = desc[kIOPSIsChargingKey as String] as? Bool, isChg {
                if let ttf = desc[kIOPSTimeToFullChargeKey as String] as? Int, ttf > 0, ttf < 6000 {
                    out.timeRemainingMin = ttf
                }
            } else {
                if let tte = desc[kIOPSTimeToEmptyKey as String] as? Int, tte > 0, tte < 6000 {
                    out.timeRemainingMin = tte
                }
            }
        }

        // 2. Deep AppleSmartBattery registry dictionary
        let svc = IOServiceGetMatchingService(kIOMainPortDefault, IOServiceMatching("AppleSmartBattery"))
        guard svc != 0 else { return out }
        defer { IOObjectRelease(svc) }

        var props: Unmanaged<CFMutableDictionary>?
        guard IORegistryEntryCreateCFProperties(svc, &props, kCFAllocatorDefault, 0) == KERN_SUCCESS,
              let dict = props?.takeRetainedValue() as? [String: Any] else {
            return out
        }

        let rawCapProp = (dict["CurrentCapacity"] as? Int) ?? 0
        let maxCapProp = (dict["MaxCapacity"] as? Int) ?? 0
        out.rawCurrentMAH = (dict["AppleRawCurrentCapacity"] as? Int) ?? 0
        out.rawMaxMAH = (dict["AppleRawMaxCapacity"] as? Int) ?? 0
        out.nominalMaxMAH = (dict["NominalChargeCapacity"] as? Int) ?? 0
        out.designMAH = (dict["DesignCapacity"] as? Int) ?? 0
        if let batData = dict["BatteryData"] as? [String: Any],
           let soc = batData["StateOfCharge"] as? Int, (0...100).contains(soc) {
            out.uiPercent = soc
        } else if (0...100).contains(rawCapProp) && maxCapProp == 100 {
            out.uiPercent = rawCapProp
        } else if out.rawMaxMAH > 0 && out.rawCurrentMAH >= 0 {
            out.uiPercent = min(100, max(0, Int((Double(out.rawCurrentMAH) / Double(out.rawMaxMAH) * 100.0).rounded())))
        } else if let iopsPercent {
            out.uiPercent = iopsPercent
        } else if maxCapProp > 0 && rawCapProp >= 0 {
            out.uiPercent = min(100, max(0, Int((Double(rawCapProp) / Double(maxCapProp) * 100.0).rounded())))
        }
        out.cycleCount = (dict["CycleCount"] as? Int) ?? 0
        out.voltageMV = (dict["Voltage"] as? Int) ?? 0
        out.amperageMA = (dict["InstantAmperage"] as? Int) ?? (dict["Amperage"] as? Int) ?? 0
        if let rawTemp = dict["Temperature"] as? Int, rawTemp > 0 {
            out.tempC = Double(rawTemp) / 100.0
        }
        out.isCharging = ((dict["IsCharging"] as? Int) ?? 0) != 0 || ((dict["IsCharging"] as? Bool) ?? false)
        out.externalConnected = ((dict["ExternalConnected"] as? Int) ?? 0) != 0 || ((dict["ExternalConnected"] as? Bool) ?? false)
        out.fullyCharged = ((dict["FullyCharged"] as? Int) ?? 0) != 0 || ((dict["FullyCharged"] as? Bool) ?? false)

        if let adapter = dict["AdapterDetails"] as? [String: Any], Self.hasRealAdapterDetails(adapter) {
            out.adapterDictNonEmpty = true
            out.adapterWatts = (adapter["Watts"] as? Int) ?? 0
            out.adapterVoltageMV = (adapter["AdapterVoltage"] as? Int) ?? 0
            out.adapterCurrentMA = (adapter["Current"] as? Int) ?? 0
            out.adapterDesc = (adapter["Description"] as? String) ?? ""
            out.adapterID = (adapter["AdapterID"] as? Int) ?? 0
            out.adapterManufacturer = (adapter["Manufacturer"] as? String) ?? ""
            out.adapterName = (adapter["Name"] as? String) ?? ""
            let selectedIdx = (adapter["UsbHvcHvcIndex"] as? Int) ?? -1
            if let menu = adapter["UsbHvcMenu"] as? [[String: Any]] {
                out.pdProfiles = menu.compactMap { item in
                    guard let idx = item["Index"] as? Int,
                          let mv = item["MaxVoltage"] as? Int,
                          let ma = item["MaxCurrent"] as? Int,
                          mv > 0, ma > 0 else { return nil }
                    return PDProfileOption(
                        index: idx,
                        voltageMV: mv,
                        maxCurrentMA: ma,
                        isSelected: idx == selectedIdx
                    )
                }.sorted { $0.index < $1.index }
            }
        }

        if let batData = dict["BatteryData"] as? [String: Any] {
            if let cells = batData["CellVoltage"] as? [Int] {
                out.cellVoltagesMV = cells.filter { $0 > 1000 }
            }
        }

        if let ptd = dict["PowerTelemetryData"] as? [String: Any] {
            if let lossMW = ptd["AdapterEfficiencyLoss"] as? Int, lossMW > 0 {
                out.adapterLossW = Double(lossMW) / 1000.0
            }
            if let sysInMW = ptd["SystemPowerIn"] as? Int, sysInMW > 0 {
                out.adapterPowerTelemetryW = Double(sysInMW) / 1000.0
            }
            if let sysLoadMW = ptd["SystemLoad"] as? Int, sysLoadMW > 0 {
                out.systemLoadTelemetryW = Double(sysLoadMW) / 1000.0
            }
        }

        if let powerOut = dict["PowerOutDetails"] as? [[String: Any]] {
            var usbSumW: Double = 0
            for port in powerOut {
                if let w = port["Watts"] as? Double, w > 0 {
                    usbSumW += w
                } else if let fp = port["FilteredPower"] as? Int, fp > 0 {
                    usbSumW += Double(fp) / 1000.0
                }
            }
            out.usbDownstreamW = usbSumW
        }

        return out
    }
}
