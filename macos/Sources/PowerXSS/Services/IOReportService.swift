import Foundation

/// Zero-privilege Apple Silicon SoC energy sampler via libIOReport.dylib ("Energy Model" group).
/// Correctly handles CoreFoundation Get vs Copy ownership rules and J/mJ/uJ/nJ unit labels.
public final class IOReportService: @unchecked Sendable {
    private typealias CopyChannelsFn = @convention(c) (CFString?, CFString?, UInt64, UInt64, UInt64) -> Unmanaged<CFDictionary>?
    private typealias CreateSubFn = @convention(c) (UnsafeRawPointer?, CFMutableDictionary, UnsafeMutablePointer<Unmanaged<CFMutableDictionary>?>?, UInt64, CFTypeRef?) -> OpaquePointer?
    private typealias CreateSamplesFn = @convention(c) (OpaquePointer?, CFMutableDictionary?, CFTypeRef?) -> Unmanaged<CFDictionary>?
    private typealias CreateDeltaFn = @convention(c) (CFDictionary, CFDictionary, CFTypeRef?) -> Unmanaged<CFDictionary>?
    private typealias GetStringFn = @convention(c) (CFDictionary) -> Unmanaged<CFString>?
    private typealias GetIntValFn = @convention(c) (CFDictionary, Int32) -> Int64

    private let lock = NSLock()
    private var handle: UnsafeMutableRawPointer?
    private var subscription: OpaquePointer?
    private var subscribedChannels: CFMutableDictionary?
    private var lastSample: CFDictionary?
    private var lastSampleTime: TimeInterval = 0

    private var createSamplesFn: CreateSamplesFn?
    private var createDeltaFn: CreateDeltaFn?
    private var getNameFn: GetStringFn?
    private var getUnitFn: GetStringFn?
    private var getIntFn: GetIntValFn?

    public init() {
        setup()
    }

    private func setup() {
        guard let h = dlopen("/usr/lib/libIOReport.dylib", RTLD_NOW) else { return }
        handle = h
        guard let pCopy = dlsym(h, "IOReportCopyChannelsInGroup"),
              let pSub = dlsym(h, "IOReportCreateSubscription"),
              let pSamp = dlsym(h, "IOReportCreateSamples"),
              let pDelta = dlsym(h, "IOReportCreateSamplesDelta"),
              let pName = dlsym(h, "IOReportChannelGetChannelName"),
              let pUnit = dlsym(h, "IOReportChannelGetUnitLabel"),
              let pInt = dlsym(h, "IOReportSimpleGetIntegerValue") else {
            return
        }

        let copyCh = unsafeBitCast(pCopy, to: CopyChannelsFn.self)
        let createSub = unsafeBitCast(pSub, to: CreateSubFn.self)
        createSamplesFn = unsafeBitCast(pSamp, to: CreateSamplesFn.self)
        createDeltaFn = unsafeBitCast(pDelta, to: CreateDeltaFn.self)
        getNameFn = unsafeBitCast(pName, to: GetStringFn.self)
        getUnitFn = unsafeBitCast(pUnit, to: GetStringFn.self)
        getIntFn = unsafeBitCast(pInt, to: GetIntValFn.self)

        guard let baseDict = copyCh("Energy Model" as CFString, nil, 0, 0, 0)?.takeRetainedValue(),
              let mutable = CFDictionaryCreateMutableCopy(kCFAllocatorDefault, 0, baseDict) else {
            return
        }
        var subbed: Unmanaged<CFMutableDictionary>?
        if let sub = createSub(nil, mutable, &subbed, 0, nil),
           let subDict = subbed?.takeRetainedValue() {
            subscription = sub
            subscribedChannels = subDict
            // Prime baseline sample immediately
            if let s = createSamplesFn?(sub, subDict, nil)?.takeRetainedValue() {
                lastSample = s
                lastSampleTime = ProcessInfo.processInfo.systemUptime
            }
        }
    }

    private static func toJoules(_ raw: Int64, unit: String) -> Double {
        guard raw > 0 else { return 0 }
        let u = unit.trimmingCharacters(in: .whitespacesAndNewlines)
        switch u {
        case "J":  return Double(raw)
        case "mJ": return Double(raw) * 1e-3
        case "uJ", "µJ": return Double(raw) * 1e-6
        case "nJ": return Double(raw) * 1e-9
        default:   return Double(raw) * 1e-3
        }
    }

    /// Samples delta energy since previous call and converts to instantaneous Watts.
    public func sampleWatts(packageSMCW: Double) -> SoCPowerBreakdown {
        lock.lock()
        defer { lock.unlock() }

        var res = SoCPowerBreakdown(packageSMC_W: packageSMCW)
        guard let sub = subscription,
              let subCh = subscribedChannels,
              let createSamples = createSamplesFn,
              let createDelta = createDeltaFn,
              let getName = getNameFn,
              let getUnit = getUnitFn,
              let getInt = getIntFn else {
            return res
        }

        let now = ProcessInfo.processInfo.systemUptime
        guard let current = createSamples(sub, subCh, nil)?.takeRetainedValue() else {
            return res
        }
        defer {
            lastSample = current
            lastSampleTime = now
        }

        guard let prev = lastSample else { return res }
        let dt = now - lastSampleTime
        guard dt >= 0.08 && dt <= 30.0 else { return res }

        guard let deltaCF = createDelta(prev, current, nil)?.takeRetainedValue() else {
            return res
        }
        let key = Unmanaged.passUnretained("IOReportChannels" as CFString).toOpaque()
        guard let arrPtr = CFDictionaryGetValue(deltaCF, key) else { return res }
        let cfArr = unsafeBitCast(arrPtr, to: CFArray.self)
        let count = CFArrayGetCount(cfArr)

        var cpuAggregateW: Double?
        var eClusterSumW: Double = 0
        var pClusterSumW: Double = 0
        var gpuAggregateW: Double?
        var gpuPartsW: Double = 0
        var aneSumW: Double = 0
        var dramSumW: Double = 0

        for idx in 0..<count {
            guard let itemPtr = CFArrayGetValueAtIndex(cfArr, idx) else { continue }
            let item = unsafeBitCast(itemPtr, to: CFDictionary.self)
            // Important: Get* functions follow CF Get Rule -> takeUnretainedValue()
            let name = (getName(item)?.takeUnretainedValue() as String?) ?? ""
            let unit = (getUnit(item)?.takeUnretainedValue() as String?) ?? "mJ"
            let raw = getInt(item, 0)
            guard raw > 0 else { continue }
            let watts = Self.toJoules(raw, unit: unit) / dt

            if name == "CPU Energy" {
                cpuAggregateW = watts
            } else if name == "EACC_CPU" || name == "ECPU" {
                eClusterSumW += watts
            } else if name.hasPrefix("PACC") && name.hasSuffix("_CPU") || name == "PCPU" {
                pClusterSumW += watts
            } else if name == "GPU Energy" {
                gpuAggregateW = watts
            } else if name == "GPU0" || name == "GPU SRAM0" || name == "GPU" {
                gpuPartsW += watts
            } else if name.hasPrefix("ANE") {
                aneSumW += watts
            } else if name.hasPrefix("DRAM") {
                dramSumW += watts
            }
        }

        res.cpuEfficiencyW = eClusterSumW
        res.cpuPerformanceW = pClusterSumW
        res.cpuTotalW = cpuAggregateW ?? (eClusterSumW + pClusterSumW)
        res.gpuW = gpuAggregateW ?? gpuPartsW
        res.aneW = aneSumW
        res.dramW = dramSumW
        return res
    }
}
