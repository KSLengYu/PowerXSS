import AppKit
import Darwin
import Foundation

/// On-demand top energy/CPU consumer inspector using libproc `proc_pid_rusage` deltas.
/// Runs ONLY when the Health & Processes tab is visible -> 0% background cost.
public final class ProcessEnergyService: @unchecked Sendable {
    private struct SamplePoint {
        let cpuNanoseconds: UInt64
        let wakeups: UInt64
    }

    private let lock = NSLock()
    private var prevSamples: [Int32: SamplePoint] = [:]
    private var prevTimestamp: TimeInterval = 0
    private var timebaseNumer: UInt32 = 1
    private var timebaseDenom: UInt32 = 1

    public init() {
        var info = mach_timebase_info_data_t()
        if mach_timebase_info(&info) == KERN_SUCCESS, info.denom > 0 {
            timebaseNumer = info.numer
            timebaseDenom = info.denom
        }
    }

    private func ticksToNanoseconds(_ ticks: UInt64) -> UInt64 {
        let (prod, overflow) = ticks.multipliedReportingOverflow(by: UInt64(timebaseNumer))
        if overflow {
            return (ticks / UInt64(timebaseDenom)) * UInt64(timebaseNumer)
        }
        return prod / UInt64(timebaseDenom)
    }

    public func sampleTopProcesses(limit: Int = 6) -> [ProcessEnergyItem] {
        lock.lock()
        defer { lock.unlock() }

        let now = ProcessInfo.processInfo.systemUptime
        let dt = now - prevTimestamp

        let byteCount = proc_listallpids(nil, 0)
        guard byteCount > 0 else { return [] }
        var pids = [Int32](repeating: 0, count: Int(byteCount) + 64)
        let actualCount = pids.withUnsafeMutableBufferPointer { buf in
            proc_listallpids(buf.baseAddress, Int32(buf.count * MemoryLayout<Int32>.size))
        }
        guard actualCount > 0 else { return [] }

        let myPID = getpid()
        let runningApps = NSWorkspace.shared.runningApplications
        var appByPID: [Int32: NSRunningApplication] = [:]
        for app in runningApps {
            appByPID[app.processIdentifier] = app
        }

        var nextSamples: [Int32: SamplePoint] = [:]
        var results: [ProcessEnergyItem] = []

        for i in 0..<Int(actualCount) {
            let pid = pids[i]
            guard pid > 0, pid != myPID else { continue }

            var usage = rusage_info_v4()
            let rc = withUnsafeMutablePointer(to: &usage) { ptr -> Int32 in
                ptr.withMemoryRebound(to: rusage_info_t?.self, capacity: 1) { _ in
                    proc_pid_rusage(pid, RUSAGE_INFO_V4, UnsafeMutableRawPointer(ptr).assumingMemoryBound(to: rusage_info_t?.self))
                }
            }
            guard rc == 0 else { continue }

            let totalTicks = usage.ri_user_time &+ usage.ri_system_time
            let cpuNS = ticksToNanoseconds(totalTicks)
            let wakeups = usage.ri_pkg_idle_wkups &+ usage.ri_interrupt_wkups
            nextSamples[pid] = SamplePoint(cpuNanoseconds: cpuNS, wakeups: wakeups)

            guard dt >= 0.4, dt <= 30.0, let prev = prevSamples[pid], cpuNS >= prev.cpuNanoseconds else {
                continue
            }

            let deltaNS = Double(cpuNS - prev.cpuNanoseconds)
            let cpuPct = (deltaNS / (dt * 1_000_000_000.0)) * 100.0
            let deltaWake = wakeups >= prev.wakeups ? Double(wakeups - prev.wakeups) / dt : 0
            // Composite energy impact estimate (matches Activity Monitor heuristic weighting: CPU% + idle wakeups penalty)
            let score = cpuPct + (deltaWake * 0.05)
            guard score >= 0.4 else { continue }

            let app = appByPID[pid]
            let displayName: String
            let isApp: Bool
            if let app, let localized = app.localizedName, !localized.isEmpty {
                displayName = localized
                isApp = (app.activationPolicy == .regular)
            } else {
                var pathBuf = [CChar](repeating: 0, count: Int(MAXPATHLEN))
                let len = proc_pidpath(pid, &pathBuf, UInt32(pathBuf.count))
                if len > 0 {
                    displayName = URL(fileURLWithPath: String(cString: pathBuf)).lastPathComponent
                } else {
                    continue
                }
                isApp = false
            }

            results.append(ProcessEnergyItem(
                pid: pid,
                name: displayName,
                cpuPercent: cpuPct,
                energyScore: score,
                isAppBundle: isApp
            ))
        }

        prevSamples = nextSamples
        prevTimestamp = now

        return results
            .sorted { $0.energyScore > $1.energyScore }
            .prefix(limit)
            .map { $0 }
    }

    /// Gracefully asks a user app to quit, falling back to SIGTERM for user-owned background processes.
    public func quitProcess(pid: Int32) -> Bool {
        if let app = NSRunningApplication(processIdentifier: pid) {
            if app.terminate() { return true }
        }
        return kill(pid, SIGTERM) == 0
    }
}
