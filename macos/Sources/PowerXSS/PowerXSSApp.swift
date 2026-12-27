import AppKit
import Foundation
import SwiftUI

final class PowerXSSFloatingPanel: NSPanel {
    init() {
        super.init(
            contentRect: NSRect(x: 0, y: 0, width: 404, height: 480),
            styleMask: [.borderless, .nonactivatingPanel],
            backing: .buffered,
            defer: false
        )
        isFloatingPanel = true
        level = .popUpMenu
        isOpaque = false
        backgroundColor = .clear
        hasShadow = true
        isMovableByWindowBackground = false
        hidesOnDeactivate = false
        collectionBehavior = [.canJoinAllSpaces, .fullScreenAuxiliary, .transient]
    }

    override var canBecomeKey: Bool { true }
    override var canBecomeMain: Bool { false }
}

private final class PanelContainerView: NSVisualEffectView {
    private let borderLayer = CALayer()

    override init(frame frameRect: NSRect) {
        super.init(frame: frameRect)
        material = .popover
        blendingMode = .behindWindow
        state = .active
        wantsLayer = true
        layer?.cornerRadius = 16
        layer?.cornerCurve = .continuous
        layer?.masksToBounds = true

        borderLayer.cornerRadius = 16
        borderLayer.cornerCurve = .continuous
        borderLayer.borderWidth = 0.5
        layer?.addSublayer(borderLayer)
        updateBorderColor()
    }

    @available(*, unavailable)
    required init?(coder: NSCoder) { fatalError("init(coder:) has not been implemented") }

    override func layout() {
        super.layout()
        CATransaction.begin()
        CATransaction.setDisableActions(true)
        borderLayer.frame = bounds
        CATransaction.commit()
    }

    override func viewDidChangeEffectiveAppearance() {
        super.viewDidChangeEffectiveAppearance()
        updateBorderColor()
    }

    private func updateBorderColor() {
        effectiveAppearance.performAsCurrentDrawingAppearance {
            borderLayer.borderColor = NSColor.labelColor.withAlphaComponent(0.14).cgColor
        }
    }
}

@MainActor
final class PowerXSSAppDelegate: NSObject, NSApplicationDelegate {
    private var statusItem: NSStatusItem?
    private let panel = PowerXSSFloatingPanel()
    private let containerView = PanelContainerView(frame: .zero)
    private var hostingView: NSHostingView<PopoverRootView>?
    private let coordinator = ChargeCoordinator.shared

    private let panelWidth: CGFloat = 404
    private var anchoredX: CGFloat = 0
    private var anchoredTopY: CGFloat = 0
    private var anchoredVisibleFrame: NSRect = .zero
    private var globalClickMonitor: Any?
    private var localKeyMonitor: Any?
    private var lastClosedTimestamp: TimeInterval = 0

    func applicationDidFinishLaunching(_ notification: Notification) {
        NSApp.setActivationPolicy(.accessory)

        let item = NSStatusBar.system.statusItem(withLength: NSStatusItem.variableLength)
        statusItem = item

        if let btn = item.button {
            btn.target = self
            btn.action = #selector(togglePopover(_:))
            btn.sendAction(on: [.leftMouseUp, .rightMouseUp])
            StatusBarIconRenderer.configure(
                button: btn,
                snapshot: coordinator.snapshot,
                config: coordinator.config,
                action: coordinator.activeAction
            )
        }

        coordinator.onStatusBarNeedsUpdate = { [weak self] in
            guard let self, let btn = self.statusItem?.button else { return }
            StatusBarIconRenderer.configure(
                button: btn,
                snapshot: self.coordinator.snapshot,
                config: self.coordinator.config,
                action: self.coordinator.activeAction
            )
        }

        let rootView = PopoverRootView(coordinator: coordinator) { [weak self] newHeight in
            DispatchQueue.main.async {
                self?.updatePanelHeight(newHeight)
            }
        }
        let hosting = NSHostingView(rootView: rootView)
        hosting.translatesAutoresizingMaskIntoConstraints = false
        hosting.wantsLayer = true
        hosting.layer?.backgroundColor = NSColor.clear.cgColor
        containerView.addSubview(hosting)
        NSLayoutConstraint.activate([
            hosting.leadingAnchor.constraint(equalTo: containerView.leadingAnchor),
            hosting.trailingAnchor.constraint(equalTo: containerView.trailingAnchor),
            hosting.topAnchor.constraint(equalTo: containerView.topAnchor),
            hosting.bottomAnchor.constraint(equalTo: containerView.bottomAnchor)
        ])
        hostingView = hosting
        panel.contentView = containerView

        NSWorkspace.shared.notificationCenter.addObserver(
            self,
            selector: #selector(handleEnvironmentDismiss),
            name: NSWorkspace.activeSpaceDidChangeNotification,
            object: nil
        )
        NotificationCenter.default.addObserver(
            self,
            selector: #selector(handleEnvironmentDismiss),
            name: NSApplication.didChangeScreenParametersNotification,
            object: nil
        )
    }

    func application(_ application: NSApplication, open urls: [URL]) {
        for url in urls {
            guard url.scheme?.lowercased() == "powerxss" else { continue }
            if url.host?.lowercased() == "panel" {
                if let btn = statusItem?.button, !panel.isVisible {
                    openPanel(anchoredTo: btn)
                }
            } else {
                coordinator.handleURL(url)
            }
        }
    }

    func applicationWillTerminate(_ notification: Notification) {
        removeEventMonitors()
        coordinator.handleAppWillTerminate()
    }

    @objc private func handleEnvironmentDismiss() {
        if panel.isVisible {
            closePanel()
        }
    }

    @objc private func togglePopover(_ sender: AnyObject?) {
        guard let button = statusItem?.button else { return }

        if let event = NSApp.currentEvent, event.type == .rightMouseUp {
            if panel.isVisible {
                closePanel()
            }
            showQuickContextMenu(from: button)
            return
        }

        if panel.isVisible {
            closePanel()
            return
        }

        // Prevent immediate reopen when clicking the status bar item closed it on mouseDown
        if ProcessInfo.processInfo.systemUptime - lastClosedTimestamp < 0.18 {
            return
        }

        openPanel(anchoredTo: button)
    }

    private func openPanel(anchoredTo button: NSStatusBarButton) {
        positionPanel(anchoredTo: button)
        panel.makeKeyAndOrderFront(nil)
        coordinator.setPopoverOpen(true)
        installEventMonitors()
    }

    private func closePanel() {
        guard panel.isVisible else { return }
        removeEventMonitors()
        panel.orderOut(nil)
        lastClosedTimestamp = ProcessInfo.processInfo.systemUptime
        coordinator.setPopoverOpen(false)
    }

    private func positionPanel(anchoredTo button: NSStatusBarButton) {
        guard let btnWindow = button.window else { return }
        let buttonScreenRect = btnWindow.convertToScreen(button.convert(button.bounds, to: nil))
        let screen = btnWindow.screen ?? NSScreen.main
        let visibleFrame = screen?.visibleFrame ?? NSRect(x: 0, y: 0, width: 1440, height: 900)

        let rawHeight: CGFloat
        if let hosting = hostingView {
            hosting.layoutSubtreeIfNeeded()
            rawHeight = hosting.fittingSize.height
        } else {
            rawHeight = 460
        }
        let height = min(max(ceil(rawHeight), 260), max(260, visibleFrame.height - 24))

        // Always clamp topY strictly below both status bar button and visibleFrame.maxY (excludes menu bar + notch)
        let topY = min(buttonScreenRect.minY - 6, visibleFrame.maxY - 6)
        let x = min(max(buttonScreenRect.midX - panelWidth / 2, visibleFrame.minX + 8), visibleFrame.maxX - panelWidth - 8)
        let y = max(visibleFrame.minY + 8, topY - height)

        anchoredX = x
        anchoredTopY = topY
        anchoredVisibleFrame = visibleFrame

        panel.setFrame(NSRect(x: x, y: y, width: panelWidth, height: height), display: true)
        panel.invalidateShadow()
    }

    private func updatePanelHeight(_ newHeight: CGFloat) {
        guard panel.isVisible, newHeight > 60 else { return }
        let clampedH = min(ceil(newHeight), max(260, anchoredVisibleFrame.height - 24))
        guard abs(panel.frame.height - clampedH) > 0.5 else { return }

        let y = max(anchoredVisibleFrame.minY + 8, anchoredTopY - clampedH)
        panel.setFrame(NSRect(x: anchoredX, y: y, width: panelWidth, height: clampedH), display: true)
        panel.invalidateShadow()
    }

    private func installEventMonitors() {
        removeEventMonitors()

        globalClickMonitor = NSEvent.addGlobalMonitorForEvents(matching: [.leftMouseDown, .rightMouseDown]) { [weak self] _ in
            Task { @MainActor [weak self] in
                guard let self, self.panel.isVisible else { return }
                let loc = NSEvent.mouseLocation
                if !self.panel.frame.contains(loc) {
                    self.closePanel()
                }
            }
        }

        localKeyMonitor = NSEvent.addLocalMonitorForEvents(matching: [.keyDown]) { [weak self] event in
            if event.keyCode == 53 { // Escape
                self?.closePanel()
                return nil
            }
            return event
        }
    }

    private func removeEventMonitors() {
        if let m = globalClickMonitor {
            NSEvent.removeMonitor(m)
            globalClickMonitor = nil
        }
        if let m = localKeyMonitor {
            NSEvent.removeMonitor(m)
            localKeyMonitor = nil
        }
    }

    private func showQuickContextMenu(from button: NSStatusBarButton) {
        let menu = NSMenu()
        let infoItem = NSMenuItem(title: coordinator.activeAction.shortLabel, action: nil, keyEquivalent: "")
        infoItem.isEnabled = false
        menu.addItem(infoItem)
        menu.addItem(.separator())

        let topUpItem = NSMenuItem(
            title: coordinator.manualTopUpActive ? "停止临时充满" : "临时充满至 100%",
            action: #selector(menuToggleTopUp),
            keyEquivalent: "f"
        )
        topUpItem.target = self
        menu.addItem(topUpItem)

        let disItem = NSMenuItem(
            title: coordinator.manualForceDischargeActive ? "停止强制放电" : "强制使用电池放电",
            action: #selector(menuToggleDischarge),
            keyEquivalent: "d"
        )
        disItem.target = self
        menu.addItem(disItem)

        menu.addItem(.separator())
        for pct in [60, 70, 80, 90, 100] {
            let item = NSMenuItem(title: "充电上限设为 \(pct)%", action: #selector(menuSetLimit(_:)), keyEquivalent: "")
            item.tag = pct
            item.target = self
            if coordinator.config.enabled && coordinator.config.targetLimit == pct {
                item.state = .on
            }
            menu.addItem(item)
        }

        menu.addItem(.separator())
        let quitItem = NSMenuItem(title: "退出 PowerXSS", action: #selector(menuQuit), keyEquivalent: "q")
        quitItem.target = self
        menu.addItem(quitItem)

        statusItem?.menu = menu
        button.performClick(nil)
        statusItem?.menu = nil
    }

    @objc private func menuToggleTopUp() { coordinator.toggleTopUp() }
    @objc private func menuToggleDischarge() { coordinator.toggleForceDischarge() }
    @objc private func menuSetLimit(_ sender: NSMenuItem) {
        coordinator.config.enabled = true
        coordinator.config.targetLimit = sender.tag
    }
    @objc private func menuQuit() { NSApplication.shared.terminate(nil) }
}

// MARK: - CLI Status / Self-Check Entry + GUI App Entry
@main
struct PowerXSSMain {
    static func main() {
        let args = Array(CommandLine.arguments.dropFirst())
        if args.contains("--status") {
            runCLIStatus()
            return
        }
        if args.contains("--self-test-live") {
            runSelfTestLive()
            return
        }

        let app = NSApplication.shared
        let delegate = MainActor.assumeIsolated { PowerXSSAppDelegate() }
        app.delegate = delegate
        app.run()
    }

    private static func runCLIStatus() {
        let smc = SMCService()
        let ioRep = IOReportService()
        let bio = BatteryIOService()
        let helper = HelperClient()

        // Prime IOReport delta over 250ms for accurate live chip watts
        _ = ioRep.sampleWatts(packageSMCW: 0)
        Thread.sleep(forTimeInterval: 0.25)

        let smcData = smc.sample()
        let bioData = bio.sample()
        let socData = ioRep.sampleWatts(packageSMCW: smcData.chipPackageW ?? 0)
        let nat = helper.readNativeChargeLimit()
        let hStat = helper.ping()

        var snap = PowerSnapshot()
        snap.uiPercent = smcData.uiPercent ?? bioData.uiPercent
        snap.hardwarePercent = (bioData.rawMaxMAH > 0 && bioData.rawCurrentMAH > 0)
            ? (Double(bioData.rawCurrentMAH) / Double(bioData.rawMaxMAH) * 100.0)
            : Double(smcData.hardwarePercent ?? snap.uiPercent)
        snap.systemNativeLimit = smcData.nativeLimitPercent
        snap.batteryVoltageV = (smcData.batteryVoltageMV.map { Double($0) / 1000.0 }) ?? (Double(bioData.voltageMV) / 1000.0)
        snap.batteryCurrentA = (smcData.batteryCurrentMA.map { Double($0) / 1000.0 }) ?? (Double(bioData.amperageMA) / 1000.0)
        snap.batteryNetW = snap.batteryVoltageV * snap.batteryCurrentA
        snap.adapterVoltageV = smcData.adapterV ?? (Double(bioData.adapterVoltageMV) / 1000.0)
        snap.adapterCurrentA = smcData.adapterA ?? (Double(bioData.adapterCurrentMA) / 1000.0)
        snap.adapterInputW = smcData.adapterInW ?? (snap.adapterVoltageV * snap.adapterCurrentA)
        snap.systemLoadW = smcData.systemTotalW ?? bioData.systemLoadTelemetryW ?? 0
        snap.displayW = max(0, smcData.displayW ?? 0)
        snap.usbExternalW = bioData.usbDownstreamW
        snap.adapterLossW = bioData.adapterLossW
        snap.soc = socData
        snap.adapterRatedWatts = bioData.adapterWatts
        snap.pdProfiles = bioData.pdProfiles
        snap.cellVoltagesMV = bioData.cellVoltagesMV
        snap.batteryTempC = smcData.tempsC.max() ?? bioData.tempC
        snap.rawCurrentMAH = bioData.rawCurrentMAH
        snap.rawMaxMAH = bioData.rawMaxMAH
        snap.designCapacityMAH = bioData.designMAH
        snap.cycleCount = bioData.cycleCount
        snap.physicalCableAttached = (smcData.acWirePresent == true) || bioData.adapterDictNonEmpty || bioData.externalConnected

        let sankey = SankeyGraphModel.build(from: snap)

        print("PowerXSS Live Hardware Status")
        print("------------------------------")
        print(String(format: "Battery     : UI %d%% | Hardware %.1f%% | %.2fV (%+.2fA = %+.2fW) | %.1f°C",
                     snap.uiPercent, snap.hardwarePercent, snap.batteryVoltageV, snap.batteryCurrentA, snap.batteryNetW, snap.batteryTempC))
        if !snap.cellVoltagesMV.isEmpty {
            let cells = snap.cellVoltagesMV.map { String(format: "%.3fV", Double($0)/1000.0) }.joined(separator: " / ")
            print("Cells       : \(cells) (Δ\(snap.cellDeltaMV ?? 0)mV) | Health \(String(format: "%.1f%%", snap.healthPercent)) (\(snap.cycleCount) cycles)")
        }
        print(String(format: "Adapter     : %@ (%dW rated) | %.2fV × %.2fA = %.2fW (loss %.2fW)",
                     snap.physicalCableAttached ? "Attached" : "Unplugged",
                     snap.adapterRatedWatts, snap.adapterVoltageV, snap.adapterCurrentA, snap.adapterInputW, snap.adapterLossW))
        print(String(format: "Sankey Flow : [In: Adapter %.2fW + BatDis %.2fW = Bus %.2fW] -> [Out: Chip %.2fW (CPU %.2fW [P %.2f / E %.2f], GPU %.2fW, DRAM %.2fW, ANE %.2fW) + Display %.2fW + Other %.2fW + BatChg %.2fW]",
                     sankey.adapterInW, sankey.batteryDischargeW, sankey.totalBusW,
                     sankey.chipW, socData.cpuTotalW, socData.cpuPerformanceW, socData.cpuEfficiencyW, socData.gpuW, socData.dramW, socData.aneW,
                     sankey.displayW, sankey.otherSystemW, sankey.batteryChargeW))
        print("Capabilities: SMC(CHTE=\(smcData.hasCHTE) CHIE=\(smcData.hasCHIE) ACLC=\(smcData.hasACLC) CHLT=\(snap.systemNativeLimit.map(String.init) ?? "none")) | PowerUI(supported=\(nat.supported) limit=\(nat.limit)% steps=\(nat.steps)) | Helper(running=\(hStat.isInstalledAndRunning))")
    }

    private static func runSelfTestLive() {
        var failed = false
        func pass(_ name: String, _ detail: String) {
            print("[PASS] \(name): \(detail)")
        }
        func fail(_ name: String, _ detail: String) {
            fputs("[FAIL] \(name): \(detail)\n", stderr)
            failed = true
        }

        // 1. SMCService read check
        let smc = SMCService()
        let sData = smc.sample()
        let batMV = sData.batteryVoltageMV ?? 0
        let uiPct = sData.uiPercent ?? -1
        let hwPct = sData.hardwarePercent ?? -1
        if batMV > 5000 && (0...100).contains(uiPct) && (0...100).contains(hwPct) && sData.hasCHTE && sData.hasCHIE && sData.hasACLC {
            pass("SMCService", "B0AV=\(batMV)mV BUIC=\(uiPct)% BRSC=\(hwPct)% CHTE/CHIE/ACLC=present")
        } else {
            fail("SMCService", "B0AV=\(batMV) BUIC=\(uiPct) BRSC=\(hwPct) CHTE=\(sData.hasCHTE) CHIE=\(sData.hasCHIE) ACLC=\(sData.hasACLC)")
        }

        // 2. IOReportService 2-sample delta check
        let ioRep = IOReportService()
        _ = ioRep.sampleWatts(packageSMCW: sData.chipPackageW ?? 0)
        Thread.sleep(forTimeInterval: 0.3)
        let soc = ioRep.sampleWatts(packageSMCW: sData.chipPackageW ?? 0)
        let effW = soc.effectiveChipW
        if effW.isFinite && effW > 0.05 {
            pass("IOReportService", String(format: "SoC=%.2fW (CPU=%.2fW GPU=%.2fW DRAM=%.2fW ANE=%.2fW)", effW, soc.cpuTotalW, soc.gpuW, soc.dramW, soc.aneW))
        } else {
            fail("IOReportService", "effectiveChipW=\(effW)")
        }

        // 3. BatteryIOService check
        let bio = BatteryIOService()
        let bData = bio.sample()
        if bData.designMAH > 1000 && bData.rawMaxMAH > 1000 && bData.cycleCount >= 0 && !bData.cellVoltagesMV.isEmpty {
            pass("BatteryIOService", "design=\(bData.designMAH)mAh max=\(bData.rawMaxMAH)mAh cycles=\(bData.cycleCount) cells=\(bData.cellVoltagesMV.count)")
        } else {
            fail("BatteryIOService", "design=\(bData.designMAH) max=\(bData.rawMaxMAH) cycles=\(bData.cycleCount) cells=\(bData.cellVoltagesMV.count)")
        }

        // 4. PowerUIBridge write + restore round-trip check
        let helper = HelperClient()
        let orig = helper.readNativeChargeLimit()
        if !orig.supported || orig.steps.count < 2 {
            fail("PowerUIBridge", "unsupported or insufficient steps: \(orig)")
        } else {
            let origLimit = orig.limit
            let altLimit: Int = {
                if origLimit == 85 && orig.steps.contains(90) { return 90 }
                if orig.steps.contains(85) && origLimit != 85 { return 85 }
                return orig.steps.first(where: { $0 != origLimit }) ?? origLimit
            }()
            var restoredOK = false
            defer {
                if helper.readNativeChargeLimit().limit != origLimit {
                    _ = helper.applyNativeChargeLimit(origLimit)
                }
            }
            let setAlt = helper.applyNativeChargeLimit(altLimit)
            let readAlt = helper.readNativeChargeLimit()
            let setOrig = helper.applyNativeChargeLimit(origLimit)
            let readOrig = helper.readNativeChargeLimit()
            if case .success = setAlt, readAlt.limit == altLimit,
               case .success = setOrig, readOrig.limit == origLimit {
                restoredOK = true
            }
            if restoredOK {
                pass("PowerUIBridge", "round-trip \(origLimit)% -> \(altLimit)% -> \(origLimit)% verified")
            } else {
                fail("PowerUIBridge", "orig=\(origLimit)% setAlt=\(setAlt) readAlt=\(readAlt.limit)% setOrig=\(setOrig) readOrig=\(readOrig.limit)%")
            }
        }

        // 5. ProcessEnergyService 2-sample delta check
        let procSvc = ProcessEnergyService()
        _ = procSvc.sampleTopProcesses(limit: 6)
        Thread.sleep(forTimeInterval: 0.6)
        let procs = procSvc.sampleTopProcesses(limit: 6)
        if !procs.isEmpty {
            pass("ProcessEnergyService", "topCount=\(procs.count) first=\(procs[0].name)(\(String(format: "%.1f%%", procs[0].cpuPercent)))")
        } else {
            fail("ProcessEnergyService", "returned 0 processes")
        }

        // 6. HealthStore SQLite check
        let store = HealthStore()
        let recs = store.recentRecords(limit: 5)
        pass("HealthStore", "recentRecords=\(recs.count)")

        if failed {
            exit(1)
        }
    }
}
