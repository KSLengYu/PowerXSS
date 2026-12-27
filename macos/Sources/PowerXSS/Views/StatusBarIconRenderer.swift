import AppKit
import Foundation

/// Displays clean monospaced text-only telemetry in the macOS menu bar (no tray icon).
public enum StatusBarIconRenderer {
    @MainActor
    public static func configure(
        button: NSStatusBarButton,
        snapshot: PowerSnapshot,
        config: ChargePolicyConfig,
        action: ActivePowerAction
    ) {
        let pct = snapshot.effectivePercent(useHardware: config.useHardwarePercent)
        button.image = nil
        button.imagePosition = .noImage

        var parts: [String] = []
        if config.menuShowPercent {
            parts.append("\(pct)%")
        }
        if config.menuShowWatts {
            let w = snapshot.physicalCableAttached ? snapshot.adapterInputW : max(snapshot.systemLoadW, abs(snapshot.batteryNetW))
            parts.append(String(format: "%.0fW", w))
        }
        if config.menuShowTemp && snapshot.batteryTempC > 1 {
            parts.append(String(format: "%.0f°", snapshot.batteryTempC))
        }

        let text = parts.isEmpty ? "\(pct)%" : parts.joined(separator: " ")
        let font = NSFont.monospacedDigitSystemFont(ofSize: 11.5, weight: .medium)
        button.attributedTitle = NSAttributedString(
            string: text,
            attributes: [
                .font: font,
                .baselineOffset: -0.5
            ]
        )
        button.setAccessibilityLabel("PowerXSS 电池 \(pct)%，\(action.shortLabel)")
    }
}
