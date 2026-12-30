import Foundation
import PowerUIBridge

public struct HelperStatusSnapshot: Equatable, Sendable {
    public var isInstalledAndRunning: Bool = false
    public var version: String = ""
    public var usingLegacyPowerVeinHelper: Bool = false
    public var chargeCap: String = "unknown"
    public var adapterCap: String = "unknown"
    public var ledCap: String = "unknown"
    public var chargeKey: String = ""
    public var adapterKey: String = ""
    public var chargeInhibited: Bool = false
    public var adapterInhibited: Bool = false
    public var activeLED: Int = 0
    public var lastOverrideReason: Int = 0

    public static let expectedVersion = "v3"

    public var needsUpgrade: Bool {
        isInstalledAndRunning && (version != Self.expectedVersion || chargeCap == "error" || adapterCap == "error" || usingLegacyPowerVeinHelper)
    }

    public init() {}
}

/// Communicates with `/var/run/com.powerxss.helper.sock` and handles one-click install/uninstall of the LaunchDaemon,
/// plus zero-privilege macOS 26.4+ PowerUI native Charge Limit calls.
public final class HelperClient: @unchecked Sendable {
    public static let socketPath = "/var/run/com.powerxss.helper.sock"
    public static let installedBinPath = "/Library/PrivilegedHelperTools/com.powerxss.helper"
    public static let plistPath = "/Library/LaunchDaemons/com.powerxss.helper.plist"
    private static let legacySocketPath = "/var/run/com.powervein.helper.sock"
    private static let legacyBinPath = "/Library/PrivilegedHelperTools/com.powervein.helper"
    private static let legacyPlistPath = "/Library/LaunchDaemons/com.powervein.helper.plist"

    public init() {}

    // MARK: - Native macOS 26.4+ Charge Limit (Zero Root)
    public struct NativeChargeStatus: Equatable, Sendable {
        public var supported: Bool = false
        public var limit: Int = 100
        public var enabled: Bool = false
        public var steps: [Int] = [80, 85, 90, 95, 100]
        public var error: String? = nil
    }

    public func readNativeChargeLimit() -> NativeChargeStatus {
        let raw = PVNativeChargeBridge.readState()
        var st = NativeChargeStatus()
        st.supported = (raw["supported"] as? Bool) ?? false
        if st.supported {
            st.limit = (raw["limit"] as? Int) ?? 100
            st.enabled = (raw["enabled"] as? Bool) ?? (st.limit < 100)
            if let arr = raw["steps"] as? [NSNumber] {
                st.steps = arr.map { $0.intValue }.sorted()
            }
        } else {
            st.error = raw["error"] as? String
        }
        return st
    }

    public func applyNativeChargeLimit(_ limit: Int) -> Result<Int, Error> {
        let clamped = max(80, min(100, ((limit + 2) / 5) * 5))
        let raw = PVNativeChargeBridge.applyLimit(UInt8(clamped))
        let ok = (raw["ok"] as? Bool) ?? false
        if ok {
            return .success((raw["limit"] as? Int) ?? clamped)
        }
        let msg = (raw["error"] as? String) ?? "无法应用系统充电上限"
        return .failure(NSError(domain: "PowerXSS.NativeLimit", code: 1, userInfo: [NSLocalizedDescriptionKey: msg]))
    }

    // MARK: - Unix Domain Socket IPC
    private func sendCommand(_ command: String) -> (reply: String, isLegacy: Bool)? {
        if let reply = sendCommand(command, to: Self.socketPath) {
            return (reply, false)
        }
        if FileManager.default.fileExists(atPath: Self.legacySocketPath),
           let reply = sendCommand(command, to: Self.legacySocketPath) {
            return (reply, true)
        }
        return nil
    }

    private func sendCommand(_ command: String, to path: String) -> String? {
        let fd = socket(AF_UNIX, SOCK_STREAM, 0)
        guard fd >= 0 else { return nil }
        defer { close(fd) }

        var tv = timeval(tv_sec: 1, tv_usec: 500_000)
        setsockopt(fd, SOL_SOCKET, SO_RCVTIMEO, &tv, socklen_t(MemoryLayout<timeval>.size))
        setsockopt(fd, SOL_SOCKET, SO_SNDTIMEO, &tv, socklen_t(MemoryLayout<timeval>.size))

        var addr = sockaddr_un()
        addr.sun_family = sa_family_t(AF_UNIX)
        let pathBytes = path.utf8CString
        guard pathBytes.count <= MemoryLayout.size(ofValue: addr.sun_path) else { return nil }
        withUnsafeMutablePointer(to: &addr.sun_path) { ptr in
            ptr.withMemoryRebound(to: CChar.self, capacity: pathBytes.count) { dst in
                for i in 0..<pathBytes.count { dst[i] = pathBytes[i] }
            }
        }

        let addrLen = socklen_t(MemoryLayout<sockaddr_un>.size)
        let connected = withUnsafePointer(to: &addr) {
            $0.withMemoryRebound(to: sockaddr.self, capacity: 1) {
                connect(fd, $0, addrLen)
            }
        }
        guard connected == 0 else { return nil }

        let line = command + "\n"
        let written = line.withCString { write(fd, $0, strlen($0)) }
        guard written > 0 else { return nil }

        var buf = [CChar](repeating: 0, count: 512)
        let n = read(fd, &buf, buf.count - 1)
        guard n > 0 else { return nil }
        return String(cString: buf).trimmingCharacters(in: .whitespacesAndNewlines)
    }

    public func ping() -> HelperStatusSnapshot {
        var snap = HelperStatusSnapshot()
        guard let result = sendCommand("PING"), result.reply.hasPrefix("OK ") else {
            return snap
        }
        let resp = result.reply
        snap.isInstalledAndRunning = true
        snap.usingLegacyPowerVeinHelper = result.isLegacy
        let tokens = resp.split(separator: " ")
        if tokens.count >= 2 {
            snap.version = String(tokens[1])
        }
        for token in tokens {
            let parts = token.split(separator: "=", maxSplits: 1)
            guard parts.count == 2 else { continue }
            let k = String(parts[0]), v = String(parts[1])
            switch k {
            case "chgCap": snap.chargeCap = v
            case "adpCap": snap.adapterCap = v
            case "ledCap": snap.ledCap = v
            case "chgKey": snap.chargeKey = v
            case "adpKey": snap.adapterKey = v
            case "chg": snap.chargeInhibited = (v == "1")
            case "adp": snap.adapterInhibited = (v == "1")
            case "led": snap.activeLED = Int(v) ?? 0
            default: break
            }
        }
        return snap
    }

    @discardableResult
    public func applyHardwareState(
        inhibitCharge: Bool,
        inhibitAdapter: Bool,
        magSafeLED: Int,
        allowSleepDischarge: Bool,
        targetLimit: Int = 100
    ) -> HelperStatusSnapshot? {
        let clampedLimit = max(20, min(100, targetLimit))
        let cmd = String(
            format: "APPLY chg=%d adp=%d led=%d sleep_adp=%d limit=%d",
            inhibitCharge ? 1 : 0,
            inhibitAdapter ? 1 : 0,
            magSafeLED,
            allowSleepDischarge ? 1 : 0,
            clampedLimit
        )
        guard let result = sendCommand(cmd), result.reply.hasPrefix("OK ") else { return nil }
        let resp = result.reply
        var snap = HelperStatusSnapshot()
        snap.isInstalledAndRunning = true
        snap.usingLegacyPowerVeinHelper = result.isLegacy
        snap.version = ""
        for token in resp.split(separator: " ") {
            let parts = token.split(separator: "=", maxSplits: 1)
            guard parts.count == 2 else { continue }
            let k = String(parts[0]), v = String(parts[1])
            switch k {
            case "ver": snap.version = v
            case "chgCap": snap.chargeCap = v
            case "adpCap": snap.adapterCap = v
            case "ledCap": snap.ledCap = v
            case "chgKey": snap.chargeKey = v
            case "adpKey": snap.adapterKey = v
            case "chg": snap.chargeInhibited = (v == "1")
            case "adp": snap.adapterInhibited = (v == "1")
            case "led": snap.activeLED = Int(v) ?? 0
            case "override": snap.lastOverrideReason = Int(v) ?? 0
            default: break
            }
        }
        return snap
    }

    @discardableResult
    public func resetHardware() -> Bool {
        guard let result = sendCommand("RESET") else { return false }
        return result.reply.hasPrefix("OK ")
    }

    public func setSystemEnergyMode(_ mode: SystemEnergyMode) -> Bool {
        guard let result = sendCommand("POWERMODE \(mode.rawValue)") else { return false }
        return result.reply.hasPrefix("OK ")
    }

    // MARK: - One-Click Admin Installation & Clean Uninstallation
    public func bundledHelperURL() -> URL? {
        if let url = Bundle.main.url(forResource: "com.powerxss.helper", withExtension: nil) {
            return url
        }
        let execDir = URL(fileURLWithPath: CommandLine.arguments[0]).deletingLastPathComponent()
        let sibling = execDir.appendingPathComponent("../Resources/com.powerxss.helper").standardized
        if FileManager.default.fileExists(atPath: sibling.path) {
            return sibling
        }
        return nil
    }

    public func installHelperWithAdminPrompt() -> Result<Void, Error> {
        guard let srcURL = bundledHelperURL() else {
            return .failure(NSError(
                domain: "PowerXSS.Helper",
                code: 404,
                userInfo: [NSLocalizedDescriptionKey: "未在应用包内找到 com.powerxss.helper 组件，请通过 build.sh 完整打包后安装。"]
            ))
        }

        let plistXML = """
        <?xml version="1.0" encoding="UTF-8"?>
        <!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
        <plist version="1.0">
        <dict>
            <key>Label</key>
            <string>com.powerxss.helper</string>
            <key>ProgramArguments</key>
            <array>
                <string>\(Self.installedBinPath)</string>
            </array>
            <key>RunAtLoad</key>
            <true/>
            <key>KeepAlive</key>
            <true/>
        </dict>
        </plist>
        """

        let tmpPlist = URL(fileURLWithPath: NSTemporaryDirectory()).appendingPathComponent("com.powerxss.helper.plist")
        do {
            try plistXML.write(to: tmpPlist, atomically: true, encoding: .utf8)
        } catch {
            return .failure(error)
        }

        let escapedSrc = srcURL.path.replacingOccurrences(of: "'", with: "'\\''")
        let escapedTmp = tmpPlist.path.replacingOccurrences(of: "'", with: "'\\''")
        let shellCmd = [
            "mkdir -p /Library/PrivilegedHelperTools",
            "launchctl bootout system '\(Self.legacyPlistPath)' >/dev/null 2>&1 || true",
            "rm -f '\(Self.legacyPlistPath)' '\(Self.legacyBinPath)' '\(Self.legacySocketPath)'",
            "launchctl bootout system '\(Self.plistPath)' >/dev/null 2>&1 || true",
            "cp -f '\(escapedSrc)' '\(Self.installedBinPath)'",
            "chown root:wheel '\(Self.installedBinPath)'",
            "chmod 0755 '\(Self.installedBinPath)'",
            "cp -f '\(escapedTmp)' '\(Self.plistPath)'",
            "chown root:wheel '\(Self.plistPath)'",
            "chmod 0644 '\(Self.plistPath)'",
            "rm -f '\(escapedTmp)'",
            "launchctl bootstrap system '\(Self.plistPath)'",
            "launchctl kickstart -k system/com.powerxss.helper"
        ].joined(separator: " && ")

        return runPrivilegedShell(shellCmd)
    }

    public func uninstallHelperWithAdminPrompt() -> Result<Void, Error> {
        _ = resetHardware()
        let shellCmd = [
            "if [ -x '\(Self.installedBinPath)' ]; then '\(Self.installedBinPath)' --reset-now || true; fi",
            "if [ -x '\(Self.legacyBinPath)' ]; then '\(Self.legacyBinPath)' --reset-now || true; fi",
            "launchctl bootout system '\(Self.plistPath)' >/dev/null 2>&1 || true",
            "launchctl bootout system '\(Self.legacyPlistPath)' >/dev/null 2>&1 || true",
            "rm -f '\(Self.plistPath)' '\(Self.installedBinPath)' '\(Self.socketPath)' '\(Self.legacyPlistPath)' '\(Self.legacyBinPath)' '\(Self.legacySocketPath)'"
        ].joined(separator: " ; ")
        return runPrivilegedShell(shellCmd)
    }

    private func runPrivilegedShell(_ shell: String) -> Result<Void, Error> {
        let appleScriptEscaped = shell
            .replacingOccurrences(of: "\\", with: "\\\\")
            .replacingOccurrences(of: "\"", with: "\\\"")
        let scriptSrc = "do shell script \"\(appleScriptEscaped)\" with administrator privileges"
        var errDict: NSDictionary?
        if let script = NSAppleScript(source: scriptSrc) {
            _ = script.executeAndReturnError(&errDict)
            if let err = errDict {
                let msg = (err[NSAppleScript.errorMessage] as? String) ?? "管理员授权已取消或执行失败"
                return .failure(NSError(domain: "PowerXSS.Admin", code: 1, userInfo: [NSLocalizedDescriptionKey: msg]))
            }
            return .success(())
        }
        return .failure(NSError(domain: "PowerXSS.Admin", code: 2, userInfo: [NSLocalizedDescriptionKey: "无法创建授权脚本"]))
    }
}
