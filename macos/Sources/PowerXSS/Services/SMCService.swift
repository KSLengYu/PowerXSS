import Foundation
import IOKit

/// Direct read-only AppleSMC telemetry reader for Apple Silicon.
/// Verified against M1 Pro on macOS 26.6.2 (struct size = 80, IEEE754 LE floats & LE integers).
public final class SMCService: @unchecked Sendable {
    private struct Vers {
        var major: UInt8 = 0; var minor: UInt8 = 0; var build: UInt8 = 0; var reserved: UInt8 = 0
        var release: UInt16 = 0
    }
    private struct PLimit {
        var version: UInt16 = 0; var length: UInt16 = 0
        var cpu: UInt32 = 0; var gpu: UInt32 = 0; var mem: UInt32 = 0
    }
    private struct KeyInfo {
        var dataSize: UInt32 = 0
        var dataType: UInt32 = 0
        var dataAttributes: UInt8 = 0
    }
    private struct Param {
        var key: UInt32 = 0
        var vers = Vers()
        var pLimit = PLimit()
        var keyInfo = KeyInfo()
        var padding: UInt16 = 0
        var result: UInt8 = 0
        var status: UInt8 = 0
        var data8: UInt8 = 0
        var data32: UInt32 = 0
        var bytes: (
            UInt8, UInt8, UInt8, UInt8, UInt8, UInt8, UInt8, UInt8,
            UInt8, UInt8, UInt8, UInt8, UInt8, UInt8, UInt8, UInt8,
            UInt8, UInt8, UInt8, UInt8, UInt8, UInt8, UInt8, UInt8,
            UInt8, UInt8, UInt8, UInt8, UInt8, UInt8, UInt8, UInt8
        ) = (0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0)
    }

    public struct SMCTelemetry {
        public var systemTotalW: Double?      // PSTR
        public var adapterInW: Double?        // PDTR
        public var chipPackageW: Double?      // PHPC
        public var displayW: Double?          // PDBR
        public var fanW: Double?              // Pb0f
        public var adapterV: Double?          // VD0R
        public var adapterA: Double?          // ID0R
        public var batteryVoltageMV: Int?     // B0AV (LE ui16)
        public var batteryCurrentMA: Int?     // B0AC (LE si16)
        public var tempsC: [Double] = []      // TB0T, TB1T, TB2T
        public var hardwarePercent: Int?      // BRSC
        public var uiPercent: Int?            // BUIC
        public var acWirePresent: Bool?       // AC-W > 0
        public var nativeLimitPercent: Int?   // CHLT[0] when CHLT[1] != 0
        public var magSafeLED: UInt8?         // ACLC
        public var hasCHTE: Bool = false
        public var hasCHIE: Bool = false
        public var hasACLC: Bool = false
        public var chteActive: Bool = false
        public var chieActive: Bool = false
        // x86_64 VirtualSMC / SMCProcessor RAPL telemetry
        public var cpuPackageW: Double?
        public var cpuCoresW: Double?
        public var iGPUW: Double?
        public var cpuPackageTempC: Double?
        public var cpuCoreTempsC: [Double] = []
        public var cpuVcoreV: Double?
    }

    private let lock = NSLock()
    private var connection: io_connect_t = 0
    private var infoCache: [UInt32: KeyInfo?] = [:]

    public init() {
        openIfNeeded()
    }

    deinit {
        if connection != 0 {
            IOServiceClose(connection)
        }
    }

    private func openIfNeeded() {
        guard connection == 0 else { return }
        let svc = IOServiceGetMatchingService(kIOMainPortDefault, IOServiceMatching("AppleSMC"))
        guard svc != 0 else { return }
        defer { IOObjectRelease(svc) }
        var conn: io_connect_t = 0
        if IOServiceOpen(svc, mach_task_self_, 0, &conn) == KERN_SUCCESS {
            connection = conn
        }
    }

    private static func fourCC(_ s: String) -> UInt32 {
        var r: UInt32 = 0
        for b in s.utf8.prefix(4) { r = (r << 8) | UInt32(b) }
        return r
    }

    private static func typeString(_ v: UInt32) -> String {
        let b: [UInt8] = [
            UInt8((v >> 24) & 0xFF),
            UInt8((v >> 16) & 0xFF),
            UInt8((v >> 8) & 0xFF),
            UInt8(v & 0xFF)
        ]
        return String(bytes: b, encoding: .ascii) ?? ""
    }

    private func resetIfDisconnected(_ kr: kern_return_t) {
        if kr == MACH_SEND_INVALID_DEST || kr == kIOReturnNotOpen || kr == kIOReturnNotAttached {
            if connection != 0 {
                IOServiceClose(connection)
                connection = 0
            }
            infoCache.removeAll()
        }
    }

    private func keyInfo(for code: UInt32) -> KeyInfo? {
        if let cached = infoCache[code] {
            return cached
        }
        guard connection != 0 else { return nil }
        var input = Param()
        var output = Param()
        input.key = code
        input.data8 = 9 // kSMCGetKeyInfo
        var outSize = MemoryLayout<Param>.size
        let kr = IOConnectCallStructMethod(connection, 2, &input, MemoryLayout<Param>.size, &output, &outSize)
        if kr == KERN_SUCCESS && output.result == 0 && output.keyInfo.dataSize > 0 && output.keyInfo.dataSize <= 32 {
            infoCache[code] = output.keyInfo
            return output.keyInfo
        }
        if kr != KERN_SUCCESS {
            resetIfDisconnected(kr)
            return nil
        }
        infoCache[code] = Optional<KeyInfo>.none
        return nil
    }

    private func readRaw(_ key: String) -> (info: KeyInfo, bytes: [UInt8])? {
        let code = Self.fourCC(key)
        guard let info = keyInfo(for: code), connection != 0 else { return nil }
        var input = Param()
        var output = Param()
        input.key = code
        input.keyInfo.dataSize = info.dataSize
        input.data8 = 5 // kSMCReadKey
        var outSize = MemoryLayout<Param>.size
        let kr = IOConnectCallStructMethod(connection, 2, &input, MemoryLayout<Param>.size, &output, &outSize)
        if kr != KERN_SUCCESS {
            resetIfDisconnected(kr)
            return nil
        }
        guard output.result == 0 else { return nil }
        let arr = withUnsafeBytes(of: output.bytes) { Array($0.prefix(Int(info.dataSize))) }
        return (info, arr)
    }

    private func readFloat(_ key: String) -> Double? {
        guard let (info, bytes) = readRaw(key) else { return nil }
        let t = Self.typeString(info.dataType)
        if t == "flt " && bytes.count == 4 {
            let f = bytes.withUnsafeBytes { $0.load(as: Float.self) }
            guard f.isFinite else { return nil }
            return Double(f)
        }
        return nil
    }

    public static func decodeSP96(_ bytes: [UInt8]) -> Double? {
        guard bytes.count >= 2 else { return nil }
        let raw = Int16(bitPattern: (UInt16(bytes[0]) << 8) | UInt16(bytes[1]))
        let val = Double(raw) / 64.0
        return val.isFinite ? val : nil
    }

    public static func decodeSP78(_ bytes: [UInt8]) -> Double? {
        guard bytes.count >= 2 else { return nil }
        let raw = Int16(bitPattern: (UInt16(bytes[0]) << 8) | UInt16(bytes[1]))
        let val = Double(raw) / 256.0
        return val.isFinite ? val : nil
    }

    public static func decodeSP3C(_ bytes: [UInt8]) -> Double? {
        guard bytes.count >= 2 else { return nil }
        let raw = Int16(bitPattern: (UInt16(bytes[0]) << 8) | UInt16(bytes[1]))
        let val = Double(raw) / 4096.0
        return val.isFinite ? val : nil
    }

    public static func decodeSP87(_ bytes: [UInt8]) -> Double? {
        guard bytes.count >= 2 else { return nil }
        let raw = Int16(bitPattern: (UInt16(bytes[0]) << 8) | UInt16(bytes[1]))
        let val = Double(raw) / 128.0
        return val.isFinite ? val : nil
    }

    public static func decodeFP88(_ bytes: [UInt8]) -> Double? {
        guard bytes.count >= 2 else { return nil }
        let raw = (UInt16(bytes[0]) << 8) | UInt16(bytes[1])
        let val = Double(raw) / 256.0
        return val.isFinite ? val : nil
    }

    private func readNumeric(_ key: String) -> Double? {
        guard let (info, bytes) = readRaw(key) else { return nil }
        let t = Self.typeString(info.dataType)
        if t == "flt " && bytes.count == 4 {
            let f = bytes.withUnsafeBytes { $0.load(as: Float.self) }
            return f.isFinite ? Double(f) : nil
        }
        guard bytes.count >= 2 else { return nil }
        switch t {
        case "sp96": return Self.decodeSP96(bytes)
        case "sp78": return Self.decodeSP78(bytes)
        case "sp87": return Self.decodeSP87(bytes)
        case "fp88": return Self.decodeFP88(bytes)
        case "sp3c": return Self.decodeSP3C(bytes)
        case "fpe2":
            let raw = (UInt16(bytes[0]) << 8) | UInt16(bytes[1])
            return Double(raw) / 4.0
        default: return nil
        }
    }

    private func readSP96(_ key: String) -> Double? {
        guard let (info, bytes) = readRaw(key), bytes.count >= 2 else { return nil }
        let t = Self.typeString(info.dataType)
        guard t == "sp96" else { return nil }
        return Self.decodeSP96(bytes)
    }

    private func readSP78(_ key: String) -> Double? {
        guard let (info, bytes) = readRaw(key), bytes.count >= 2 else { return nil }
        let t = Self.typeString(info.dataType)
        guard t == "sp78" else { return nil }
        return Self.decodeSP78(bytes)
    }

    private func readSP3C(_ key: String) -> Double? {
        guard let (info, bytes) = readRaw(key), bytes.count >= 2 else { return nil }
        let t = Self.typeString(info.dataType)
        guard t == "sp3c" else { return nil }
        return Self.decodeSP3C(bytes)
    }

    private func readUInt8(_ key: String) -> UInt8? {
        guard let (_, bytes) = readRaw(key), let first = bytes.first else { return nil }
        return first
    }

    private func readInt8(_ key: String) -> Int8? {
        guard let (_, bytes) = readRaw(key), let first = bytes.first else { return nil }
        return Int8(bitPattern: first)
    }

    private func readUInt16LE(_ key: String) -> Int? {
        guard let (_, bytes) = readRaw(key), bytes.count >= 2 else { return nil }
        let v = UInt16(bytes[0]) | (UInt16(bytes[1]) << 8)
        return Int(v)
    }

    private func readInt16LE(_ key: String) -> Int? {
        guard let (_, bytes) = readRaw(key), bytes.count >= 2 else { return nil }
        let u = UInt16(bytes[0]) | (UInt16(bytes[1]) << 8)
        return Int(Int16(bitPattern: u))
    }

    public func sample() -> SMCTelemetry {
        lock.lock()
        defer { lock.unlock() }
        openIfNeeded()

        var out = SMCTelemetry()
        #if arch(x86_64)
        // VirtualSMC + SMCProcessor on Hackintosh: big-endian fixed-point RAPL/temps.
        let pkg = readSP96("PCPT") ?? readSP96("PCPR") ?? readSP96("PCTR") ?? readNumeric("PCPT")
        let cores = readFloat("PCAM") ?? readSP96("PCPC") ?? readSP96("PC0C") ?? readNumeric("PCPC")
        let igpu = readFloat("PCGC") ?? readSP96("PCPG") ?? readSP96("PC0G") ?? readNumeric("PCPG")
        if let pkg, pkg >= 0, pkg < 500 { out.cpuPackageW = pkg }
        if let cores, cores >= 0, cores < 500 { out.cpuCoresW = cores }
        if let igpu, igpu >= 0, igpu < 200 { out.iGPUW = igpu }

        if let tc0 = readSP78("TC0P") ?? readSP78("TC0D") ?? readSP78("TC0E"), tc0 > 0, tc0 < 125 {
            out.cpuPackageTempC = tc0
        }
        let coreChars = Array("123456789ABCDEFGHIJK")
        for ch in coreChars {
            if let t = readSP78("TC\(ch)C"), t > 0, t < 125 {
                out.cpuCoreTempsC.append(t)
            }
        }
        if let v = readSP3C("VC0C"), v > 0.2, v < 2.2 {
            out.cpuVcoreV = v
        }

        // Real Intel Mac AppleSMC power & battery keys (cached as missing on Hackintosh with zero overhead).
        if let pstr = readNumeric("PSTR"), pstr >= 0, pstr < 300 { out.systemTotalW = pstr }
        if let pdtr = readNumeric("PDTR"), pdtr >= 0, pdtr < 300 { out.adapterInW = pdtr }
        if let pdbr = readNumeric("PDBR"), pdbr >= 0, pdbr < 80 { out.displayW = pdbr }
        if let vd = readNumeric("VD0R"), vd >= 0, vd < 35 { out.adapterV = vd }
        if let id = readNumeric("ID0R"), id >= 0, id < 15 { out.adapterA = id }
        for tk in ["TB0T", "TB1T", "TB2T"] {
            if let t = readNumeric(tk), t > 0, t < 100 {
                out.tempsC.append(t)
            }
        }
        if let acw = readInt8("AC-W") { out.acWirePresent = acw > 0 }
        if let aclc = readUInt8("ACLC") {
            out.hasACLC = true
            out.magSafeLED = aclc
        }
        if let (_, ch0b) = readRaw("CH0B"), let first = ch0b.first {
            out.hasCHTE = true
            out.chteActive = (first != 0)
        } else if let bclm = readUInt8("BCLM") {
            out.hasCHTE = true
            out.nativeLimitPercent = Int(bclm)
            out.chteActive = bclm < 100
        }
        if let (_, ch0i) = readRaw("CH0I"), let first = ch0i.first {
            out.hasCHIE = true
            out.chieActive = (first != 0)
        } else if let (_, ch0j) = readRaw("CH0J"), let first = ch0j.first {
            out.hasCHIE = true
            out.chieActive = (first != 0)
        }
        return out
        #else
        out.systemTotalW = readFloat("PSTR")
        out.adapterInW = readFloat("PDTR")
        out.chipPackageW = readFloat("PHPC")
        out.displayW = readFloat("PDBR")
        out.fanW = readFloat("Pb0f")
        out.adapterV = readFloat("VD0R")
        out.adapterA = readFloat("ID0R")
        out.batteryVoltageMV = readUInt16LE("B0AV")
        out.batteryCurrentMA = readInt16LE("B0AC")

        for tk in ["TB0T", "TB1T", "TB2T"] {
            if let t = readFloat(tk), t > 0, t < 100 {
                out.tempsC.append(t)
            }
        }
        if let brsc = readUInt8("BRSC"), brsc <= 100 { out.hardwarePercent = Int(brsc) }
        if let buic = readUInt8("BUIC"), buic <= 100 { out.uiPercent = Int(buic) }
        if let acw = readInt8("AC-W") { out.acWirePresent = acw > 0 }

        if let (_, chlt) = readRaw("CHLT"), chlt.count >= 2 {
            let lim = Int(chlt[0])
            let active = chlt[1] != 0
            if active && (50...100).contains(lim) {
                out.nativeLimitPercent = lim
            } else if lim == 100 || !active {
                out.nativeLimitPercent = 100
            }
        }

        if let (_, chte) = readRaw("CHTE"), chte.count == 4 {
            out.hasCHTE = true
            out.chteActive = (chte[0] != 0)
        }
        if let (_, chie) = readRaw("CHIE"), chie.count == 1 {
            out.hasCHIE = true
            out.chieActive = (chie[0] & 0x08) != 0
        }
        if let aclc = readUInt8("ACLC") {
            out.hasACLC = true
            out.magSafeLED = aclc
        }
        return out
        #endif
    }
}
