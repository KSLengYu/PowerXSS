import Foundation
import IOKit

// MARK: - Platform Selection
public enum PlatformHardwareMode: String, Equatable, Sendable {
    case appleSilicon
    case intelMac
    case legionHackintosh

    public var usesAppleSMCHelper: Bool {
        self == .appleSilicon || self == .intelMac
    }

    public static func detectX86Mode(hasVirtualSMC: Bool, hasIdeaVPC: Bool) -> PlatformHardwareMode {
        (hasVirtualSMC || hasIdeaVPC) ? .legionHackintosh : .intelMac
    }

    #if !arch(arm64)
    private static let detectedX86Mode: PlatformHardwareMode = {
        func serviceExists(_ className: String) -> Bool {
            let svc = IOServiceGetMatchingService(kIOMainPortDefault, IOServiceMatching(className))
            if svc != 0 {
                IOObjectRelease(svc)
                return true
            }
            return false
        }
        let hasVsmc = serviceExists("VirtualSMC") || serviceExists("FakeSMC")
        let hasVpc = serviceExists("IdeaVPC")
        return detectX86Mode(hasVirtualSMC: hasVsmc, hasIdeaVPC: hasVpc)
    }()
    #endif

    public static var current: PlatformHardwareMode {
        #if arch(arm64)
        return .appleSilicon
        #else
        return detectedX86Mode
        #endif
    }
}

// MARK: - Legion EC Power Profiles (LYLegionECMode)
public enum LegionECModeOption: Int, CaseIterable, Identifiable, Codable, Sendable {
    case quiet = 1
    case balanced = 2
    case performance = 3
    case extreme = 224
    case custom = 255

    public var id: Int { rawValue }

    public var title: String {
        switch self {
        case .quiet: return "安静"
        case .balanced: return "均衡"
        case .performance: return "野兽"
        case .extreme: return "极客"
        case .custom: return "自定义"
        }
    }

    public var shortBadge: String {
        switch self {
        case .quiet: return "静"
        case .balanced: return "均"
        case .performance: return "兽"
        case .extreme: return "极"
        case .custom: return "自"
        }
    }

    public static func fromQuery(_ raw: String) -> LegionECModeOption? {
        switch raw.trimmingCharacters(in: .whitespacesAndNewlines).lowercased() {
        case "1", "quiet", "silent": return .quiet
        case "2", "balanced", "balance", "auto": return .balanced
        case "3", "performance", "perf", "beast": return .performance
        case "224", "0xe0", "extreme", "geek": return .extreme
        case "255", "0xff", "custom": return .custom
        default: return nil
        }
    }
}

// MARK: - Legion Telemetry Models
public struct LegionVPCState: Equatable, Sendable {
    public var available: Bool = false
    public var conservationMode: Bool? = nil
    public var rapidChargeMode: Bool? = nil
    public var alwaysOnUSBMode: Bool? = nil
    public var fnLockMode: Bool? = nil
    public var hasConservationCLI: Bool = false
    public var hasConservationDaemon: Bool = false

    public init() {}
}

public struct LegionECTelemetry: Equatable, Sendable {
    public var available: Bool = false
    public var mode: LegionECModeOption? = nil
    public var modeRaw: Int? = nil
    public var onAC: Bool? = nil
    public var plManaged: Bool = false
    public var targetPL1W: Int? = nil
    public var targetPL2W: Int? = nil
    public var activePL1W: Int? = nil
    public var activePL2W: Int? = nil
    public var tauSeconds: Int? = nil
    public var guardCapW: Int = 0
    public var skinTempC: Int? = nil
    public var skinCapW: Int = 0
    public var epp: Int? = nil
    public var pkgTempC: Int? = nil
    public var pkgPowerW: Int? = nil
    public var rawStatus: String = ""

    public init() {}
}

public struct LegionDGPUStatus: Equatable, Sendable {
    public var present: Bool = false
    public var name: String = "NVIDIA dGPU"
    public var powerState: String = ""          // "suspended" (RTD3 D3cold), "D0", etc.
    public var isSuspendedRTD3: Bool = false
    public var pState: String = ""              // "P8", "P0", ...
    public var coreUtilPercent: Double? = nil
    public var coreClockMHz: Int? = nil
    public var memUtilPercent: Double? = nil
    public var memClockMHz: Int? = nil
    public var vramUsedMB: Int? = nil
    public var vramTotalMB: Int? = nil
    public var tempC: Int? = nil

    public init() {}
}

public struct LegionTelemetrySnapshot: Equatable, Sendable {
    public var vpc: LegionVPCState = LegionVPCState()
    public var ec: LegionECTelemetry = LegionECTelemetry()
    public var dgpu: LegionDGPUStatus = LegionDGPUStatus()
    public var hasRAPL: Bool = false

    public init() {}
}

// MARK: - Zero-Privilege Legion Hackintosh Platform Backend
public final class LegionPlatformService: @unchecked Sendable {
    public static let conservationCLIPath = "/usr/local/bin/legion-conservation"
    public static let conservationPrefsDomain = "com.kslengyu.legion-conservation" as CFString
    public static let conservationAgentPlistPath: String = {
        FileManager.default.homeDirectoryForCurrentUser
            .appendingPathComponent("Library/LaunchAgents/com.kslengyu.legion-conservation.plist").path
    }()
    public static let nvgpuStatPath = "/usr/local/bin/nvgpu_stat"

    private let lock = NSLock()
    private var lastDGPUStatus = LegionDGPUStatus()
    private var lastDGPUPollTime: TimeInterval = 0

    public init() {}

    public var hasConservationCLI: Bool {
        FileManager.default.isExecutableFile(atPath: Self.conservationCLIPath)
    }

    public var hasConservationDaemon: Bool {
        FileManager.default.fileExists(atPath: Self.conservationAgentPlistPath)
    }

    // MARK: - Pure Deterministic Parsers (unit-tested)
    public static func parseECStatus(
        _ raw: String,
        fallbackModeCode: Int? = nil,
        fallbackEPP: Int? = nil
    ) -> LegionECTelemetry {
        var out = LegionECTelemetry()
        let trimmed = raw.trimmingCharacters(in: .whitespacesAndNewlines)
        out.rawStatus = trimmed
        guard !trimmed.isEmpty else {
            if let m = fallbackModeCode {
                out.available = true
                out.modeRaw = m
                out.mode = LegionECModeOption(rawValue: m)
            }
            if let e = fallbackEPP {
                out.epp = e
            }
            return out
        }

        out.available = true

        if let hexStr = firstCapture(#"mode\s+0x([0-9a-fA-F]+)"#, in: trimmed),
           let code = Int(hexStr, radix: 16) {
            out.modeRaw = code
            out.mode = LegionECModeOption(rawValue: code)
        } else if let m = fallbackModeCode {
            out.modeRaw = m
            out.mode = LegionECModeOption(rawValue: m)
        }

        if let ac = firstIntCapture(#"\bac\s+(\d+)"#, in: trimmed) {
            out.onAC = ac != 0
        }
        if let pl = firstIntCapture(#"\bpl\s+(\d+)"#, in: trimmed) {
            out.plManaged = pl != 0
        }
        if let pair = twoIntCapture(#"target\s+(\d+)/(\d+)\s*W"#, in: trimmed) {
            out.targetPL1W = pair.0
            out.targetPL2W = pair.1
        }
        if let pair = twoIntCapture(#"active\s+(\d+)/(\d+)\s*W"#, in: trimmed) {
            out.activePL1W = pair.0
            out.activePL2W = pair.1
        }
        out.tauSeconds = firstIntCapture(#"tau\s+(\d+)\s*s"#, in: trimmed)
        out.guardCapW = firstIntCapture(#"guard\s+\d+\s*\(cap\s+(\d+)\s*W\)"#, in: trimmed) ?? 0
        out.skinTempC = firstIntCapture(#"sen1\s+(-?\d+)\s*C"#, in: trimmed)
        out.skinCapW = firstIntCapture(#"skin\s+\d+\s*\([^)]*cap\s+(\d+)\s*W\)"#, in: trimmed) ?? 0
        out.epp = firstIntCapture(#"epp\s+\d+\s*\((?:relay\s+)?(\d+)\)"#, in: trimmed) ?? fallbackEPP
        if let pkg = twoIntCapture(#"pkg\s+(-?\d+)\s*C\s+(\d+)\s*W"#, in: trimmed) {
            out.pkgTempC = pkg.0
            out.pkgPowerW = pkg.1
        }
        return out
    }

    public static func parseNvGpuStat(_ raw: String) -> LegionDGPUStatus? {
        let line = raw
            .split(separator: "\n")
            .map { $0.trimmingCharacters(in: .whitespacesAndNewlines) }
            .first { !$0.isEmpty }
        guard let line, line.contains("|") else { return nil }

        var out = LegionDGPUStatus()
        out.present = true
        out.powerState = "D0"
        out.isSuspendedRTD3 = false

        let parts = line.split(separator: "|").map { $0.trimmingCharacters(in: .whitespacesAndNewlines) }
        if let name = parts.first, !name.isEmpty {
            out.name = name
        }
        if parts.count >= 2, parts[1].uppercased().hasPrefix("P") {
            out.pState = parts[1].uppercased()
        }
        if let m = twoMatch(#"Core:\s*([0-9.]+)%\s*\(\s*(\d+)\s*MHz\)"#, in: line) {
            out.coreUtilPercent = Double(m.0)
            out.coreClockMHz = Int(m.1)
        }
        if let m = twoMatch(#"Mem:\s*([0-9.]+)%\s*\(\s*(\d+)\s*MHz\)"#, in: line) {
            out.memUtilPercent = Double(m.0)
            out.memClockMHz = Int(m.1)
        }
        if let pair = twoIntCapture(#"VRAM:\s*(\d+)\s*/\s*(\d+)\s*MB"#, in: line) {
            out.vramUsedMB = pair.0
            out.vramTotalMB = pair.1
        }
        out.tempC = firstIntCapture(#"Temp:\s*(-?\d+)\s*C"#, in: line)
        return out
    }

    // MARK: - Live Reads (Zero Root)
    public func sample(allowActiveDGPUPoll: Bool) -> LegionTelemetrySnapshot {
        var snap = LegionTelemetrySnapshot()
        snap.vpc = readVPCState()
        snap.ec = readECStatus()
        snap.dgpu = readDGPUStatus(allowActivePoll: allowActiveDGPUPoll)
        return snap
    }

    public func readVPCState() -> LegionVPCState {
        var state = LegionVPCState()
        state.hasConservationCLI = hasConservationCLI
        state.hasConservationDaemon = hasConservationDaemon

        let svc = IOServiceGetMatchingService(kIOMainPortDefault, IOServiceMatching("IdeaVPC"))
        guard svc != 0 else { return state }
        defer { IOObjectRelease(svc) }

        state.available = true
        state.conservationMode = readBoolProperty("ConservationMode", from: svc)
        state.rapidChargeMode = readBoolProperty("RapidChargeMode", from: svc)
        state.alwaysOnUSBMode = readBoolProperty("AlwaysOnUSBMode", from: svc)
        state.fnLockMode = readBoolProperty("FnlockMode", from: svc)
        return state
    }

    public func readECStatus() -> LegionECTelemetry {
        let statusRaw = readSysctlString("debug.legionec.status") ?? ""
        let modeCode = readSysctlInt("debug.legionec.mode")
        let eppVal = readSysctlInt("debug.legioncpu.epp") ?? readSysctlInt("debug.legionec.target_epp")
        return Self.parseECStatus(statusRaw, fallbackModeCode: modeCode, fallbackEPP: eppVal)
    }

    public func readDGPUStatus(allowActivePoll: Bool) -> LegionDGPUStatus {
        let svc = IOServiceGetMatchingService(kIOMainPortDefault, IOServiceMatching("NVRM"))
        guard svc != 0 else {
            lock.lock()
            lastDGPUStatus = LegionDGPUStatus()
            lock.unlock()
            return LegionDGPUStatus()
        }
        defer { IOObjectRelease(svc) }

        var status = LegionDGPUStatus()
        status.present = true

        let now = ProcessInfo.processInfo.systemUptime
        lock.lock()
        let cached = lastDGPUStatus
        let age = now - lastDGPUPollTime
        lock.unlock()

        let parentModel = readParentPCIModel(of: svc)
        if let parentModel {
            status.name = parentModel
        } else if cached.present && cached.name != "NVIDIA dGPU" {
            status.name = cached.name
        }

        let pm = (readStringProperty("nvrm-pm", from: svc) ?? "").lowercased()
        status.powerState = pm.isEmpty ? "unknown" : pm
        // CRITICAL: Never invoke nvgpu_stat while NVRM is in RTD3 suspend so we do not wake a 0W dGPU.
        if pm.contains("suspend") || pm.contains("d3") || pm == "off" {
            status.isSuspendedRTD3 = true
            lock.lock()
            lastDGPUStatus = status
            lastDGPUPollTime = now
            lock.unlock()
            return status
        }

        if !allowActivePoll || (cached.present && !cached.isSuspendedRTD3 && age < 2.0) {
            if cached.present && !cached.isSuspendedRTD3 {
                var merged = cached
                merged.powerState = pm.isEmpty ? "D0" : pm
                if let parentModel { merged.name = parentModel }
                return merged
            }
            return status
        }

        guard FileManager.default.isExecutableFile(atPath: Self.nvgpuStatPath),
              let out = runProcess(executable: Self.nvgpuStatPath, arguments: [], timeout: 1.5),
              let parsed = Self.parseNvGpuStat(out) else {
            return status
        }

        var finalStatus = parsed
        finalStatus.powerState = pm.isEmpty ? "D0" : pm
        lock.lock()
        lastDGPUStatus = finalStatus
        lastDGPUPollTime = now
        lock.unlock()
        return finalStatus
    }

    // MARK: - Zero-Root Hardware Writes
    public func setConservationMode(_ enabled: Bool) -> Bool {
        if enabled {
            _ = writeVPCBool("RapidChargeMode", value: false)
        }
        CFPreferencesSetAppValue(
            "ConservationMode" as CFString,
            enabled ? kCFBooleanTrue : kCFBooleanFalse,
            Self.conservationPrefsDomain
        )
        CFPreferencesAppSynchronize(Self.conservationPrefsDomain)

        var wrote = false
        if hasConservationCLI {
            wrote = runProcess(
                executable: Self.conservationCLIPath,
                arguments: [enabled ? "on" : "off"],
                timeout: 3.0
            ) != nil
        }
        if !wrote {
            wrote = writeVPCBool("ConservationMode", value: enabled)
        }
        guard wrote else { return false }
        let verified = readVPCState().conservationMode
        return verified == nil ? true : (verified == enabled)
    }

    public func setRapidChargeMode(_ enabled: Bool) -> Bool {
        if enabled {
            // Coordinate with com.kslengyu.legion-conservation daemon so it won't flip ConservationMode back on.
            _ = setConservationMode(false)
        }
        guard writeVPCBool("RapidChargeMode", value: enabled) else { return false }
        let verified = readVPCState().rapidChargeMode
        return verified == nil ? true : (verified == enabled)
    }

    public func setAlwaysOnUSBMode(_ enabled: Bool) -> Bool {
        guard writeVPCBool("AlwaysOnUSBMode", value: enabled) else { return false }
        let verified = readVPCState().alwaysOnUSBMode
        return verified == nil ? true : (verified == enabled)
    }

    public func setFnLockMode(_ enabled: Bool) -> Bool {
        guard writeVPCBool("FnlockMode", value: enabled) else { return false }
        let verified = readVPCState().fnLockMode
        return verified == nil ? true : (verified == enabled)
    }

    public func setECMode(_ mode: LegionECModeOption) -> Bool {
        var val = Int32(mode.rawValue)
        let rc = sysctlbyname("debug.legionec.mode", nil, nil, &val, MemoryLayout<Int32>.size)
        return rc == 0
    }

    // MARK: - IORegistry & sysctl Helpers
    private func readBoolProperty(_ key: String, from svc: io_service_t) -> Bool? {
        guard let unmanaged = IORegistryEntryCreateCFProperty(svc, key as CFString, kCFAllocatorDefault, 0) else {
            return nil
        }
        let val = unmanaged.takeRetainedValue()
        if let b = val as? Bool { return b }
        if let n = val as? NSNumber { return n.boolValue }
        return nil
    }

    private func readStringProperty(_ key: String, from svc: io_service_t) -> String? {
        guard let unmanaged = IORegistryEntryCreateCFProperty(svc, key as CFString, kCFAllocatorDefault, 0) else {
            return nil
        }
        return unmanaged.takeRetainedValue() as? String
    }

    private func readParentPCIModel(of svc: io_service_t) -> String? {
        var parent: io_registry_entry_t = 0
        guard IORegistryEntryGetParentEntry(svc, kIOServicePlane, &parent) == KERN_SUCCESS, parent != 0 else {
            return nil
        }
        defer { IOObjectRelease(parent) }
        guard let unmanaged = IORegistryEntryCreateCFProperty(parent, "model" as CFString, kCFAllocatorDefault, 0) else {
            return nil
        }
        let val = unmanaged.takeRetainedValue()
        let raw: String?
        if let s = val as? String {
            raw = s
        } else if let d = val as? Data {
            raw = String(data: d, encoding: .utf8)
        } else {
            raw = nil
        }
        let cleaned = raw?
            .trimmingCharacters(in: CharacterSet.controlCharacters.union(.whitespacesAndNewlines))
            .trimmingCharacters(in: CharacterSet(charactersIn: "\0"))
        guard let cleaned, !cleaned.isEmpty else { return nil }
        return cleaned
    }

    private func writeVPCBool(_ key: String, value: Bool) -> Bool {
        let svc = IOServiceGetMatchingService(kIOMainPortDefault, IOServiceMatching("IdeaVPC"))
        guard svc != 0 else { return false }
        defer { IOObjectRelease(svc) }
        let kr = IORegistryEntrySetCFProperty(svc, key as CFString, value ? kCFBooleanTrue : kCFBooleanFalse)
        return kr == KERN_SUCCESS
    }

    private func readSysctlString(_ name: String) -> String? {
        var size: Int = 0
        guard sysctlbyname(name, nil, &size, nil, 0) == 0, size > 0, size < 4096 else { return nil }
        var buf = [CChar](repeating: 0, count: size + 1)
        guard sysctlbyname(name, &buf, &size, nil, 0) == 0 else { return nil }
        return String(cString: buf)
    }

    private func readSysctlInt(_ name: String) -> Int? {
        var val: Int32 = 0
        var size = MemoryLayout<Int32>.size
        guard sysctlbyname(name, &val, &size, nil, 0) == 0 else { return nil }
        return Int(val)
    }

    internal func runProcess(executable: String, arguments: [String], timeout: TimeInterval) -> String? {
        let proc = Process()
        proc.executableURL = URL(fileURLWithPath: executable)
        proc.arguments = arguments
        let outPipe = Pipe()
        let errPipe = Pipe()
        proc.standardOutput = outPipe
        proc.standardError = errPipe

        let sem = DispatchSemaphore(value: 0)
        proc.terminationHandler = { _ in sem.signal() }
        do {
            try proc.run()
        } catch {
            return nil
        }

        // Drain stdout and stderr concurrently so >64KB output cannot deadlock waiting for exit.
        let readGroup = DispatchGroup()
        var outData = Data()
        readGroup.enter()
        DispatchQueue.global(qos: .utility).async {
            outData = outPipe.fileHandleForReading.readDataToEndOfFile()
            readGroup.leave()
        }
        readGroup.enter()
        DispatchQueue.global(qos: .utility).async {
            _ = errPipe.fileHandleForReading.readDataToEndOfFile()
            readGroup.leave()
        }

        if sem.wait(timeout: .now() + timeout) == .timedOut {
            proc.terminate()
            _ = readGroup.wait(timeout: .now() + 0.5)
            return nil
        }
        guard readGroup.wait(timeout: .now() + 1.0) == .success else { return nil }
        guard proc.terminationStatus == 0 else { return nil }
        return String(data: outData, encoding: .utf8) ?? ""
    }

    // MARK: - Regex Helpers
    private static let regexLock = NSLock()
    private static var regexCache: [String: NSRegularExpression] = [:]

    private static func cachedRegex(_ pattern: String) -> NSRegularExpression? {
        regexLock.lock()
        defer { regexLock.unlock() }
        if let hit = regexCache[pattern] {
            return hit
        }
        guard let compiled = try? NSRegularExpression(pattern: pattern) else { return nil }
        regexCache[pattern] = compiled
        return compiled
    }

    private static func firstCapture(_ pattern: String, in text: String) -> String? {
        guard let re = cachedRegex(pattern),
              let m = re.firstMatch(in: text, range: NSRange(text.startIndex..., in: text)),
              m.numberOfRanges >= 2,
              let r = Range(m.range(at: 1), in: text) else { return nil }
        return String(text[r])
    }

    private static func firstIntCapture(_ pattern: String, in text: String) -> Int? {
        guard let s = firstCapture(pattern, in: text) else { return nil }
        return Int(s)
    }

    private static func twoMatch(_ pattern: String, in text: String) -> (String, String)? {
        guard let re = cachedRegex(pattern),
              let m = re.firstMatch(in: text, range: NSRange(text.startIndex..., in: text)),
              m.numberOfRanges >= 3,
              let r1 = Range(m.range(at: 1), in: text),
              let r2 = Range(m.range(at: 2), in: text) else { return nil }
        return (String(text[r1]), String(text[r2]))
    }

    private static func twoIntCapture(_ pattern: String, in text: String) -> (Int, Int)? {
        guard let pair = twoMatch(pattern, in: text),
              let a = Int(pair.0),
              let b = Int(pair.1) else { return nil }
        return (a, b)
    }
}
