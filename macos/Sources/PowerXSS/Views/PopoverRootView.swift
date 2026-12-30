import SwiftUI

public enum PopoverSectionTab: String, CaseIterable, Identifiable {
    case control = "控制"
    case automation = "自动化"
    case health = "健康与进程"
    case settings = "设置"

    public var id: String { rawValue }
}

private struct PopoverHeightKey: PreferenceKey {
    static let defaultValue: CGFloat = 0
    static func reduce(value: inout CGFloat, nextValue: () -> CGFloat) {
        value = max(value, nextValue())
    }
}

/// Restrained neutral segmented control matching native macOS menu bar popovers.
public struct NeutralSegmentedControl<Value: Hashable>: View {
    public let options: [(value: Value, title: String)]
    @Binding public var selection: Value
    public var compact: Bool = false

    @Environment(\.colorScheme) private var colorScheme

    public init(
        options: [(value: Value, title: String)],
        selection: Binding<Value>,
        compact: Bool = false
    ) {
        self.options = options
        self._selection = selection
        self.compact = compact
    }

    public var body: some View {
        HStack(spacing: 2) {
            ForEach(Array(options.enumerated()), id: \.offset) { _, option in
                let isSelected = (selection == option.value)
                Button {
                    selection = option.value
                } label: {
                    Text(option.title)
                        .font(.system(size: compact ? 11 : 11.5, weight: isSelected ? .medium : .regular))
                        .foregroundStyle(isSelected ? .primary : .secondary)
                        .lineLimit(1)
                        .frame(maxWidth: .infinity)
                        .padding(.horizontal, compact ? 6 : 8)
                        .padding(.vertical, compact ? 4 : 5)
                        .background {
                            if isSelected {
                                RoundedRectangle(cornerRadius: 6, style: .continuous)
                                    .fill(Color.primary.opacity(colorScheme == .dark ? 0.14 : 0.09))
                                    .overlay(
                                        RoundedRectangle(cornerRadius: 6, style: .continuous)
                                            .strokeBorder(
                                                Color.white.opacity(colorScheme == .dark ? 0.14 : 0.45),
                                                lineWidth: 0.5
                                            )
                                    )
                            }
                        }
                        .contentShape(Rectangle())
                }
                .buttonStyle(.plain)
            }
        }
        .padding(2)
        .background(
            RoundedRectangle(cornerRadius: 8, style: .continuous)
                .fill(Color.primary.opacity(0.06))
        )
    }
}

/// Top-level menu bar popover adhering to native macOS translucency, restrained color hierarchy, and tabular numerals.
public struct PopoverRootView: View {
    @ObservedObject public var coordinator: ChargeCoordinator
    public var onHeightChange: ((CGFloat) -> Void)?
    @State private var activeTab: PopoverSectionTab = .control
    @State private var selectedNode: SankeyNodeID? = nil

    public init(coordinator: ChargeCoordinator, onHeightChange: ((CGFloat) -> Void)? = nil) {
        self.coordinator = coordinator
        self.onHeightChange = onHeightChange
    }

    public var body: some View {
        let s = coordinator.snapshot
        let displayPct = s.effectivePercent(useHardware: coordinator.config.useHardwarePercent)

        VStack(alignment: .leading, spacing: 11) {
            // 1. Header: Primary Battery Status + Quick One-Click Actions
            HStack(alignment: .center, spacing: 8) {
                VStack(alignment: .leading, spacing: 2) {
                    HStack(alignment: .firstTextBaseline, spacing: 6) {
                        Text("\(displayPct)%")
                            .font(.system(size: 22, weight: .semibold).monospacedDigit())

                        if coordinator.config.useHardwarePercent {
                            Text("系统 \(s.uiPercent)%")
                                .font(.system(size: 11).monospacedDigit())
                                .foregroundStyle(.secondary)
                        } else if abs(Double(s.uiPercent) - s.hardwarePercent) >= 1.0 {
                            Text(String(format: "硬件 %.1f%%", s.hardwarePercent))
                                .font(.system(size: 11).monospacedDigit())
                                .foregroundStyle(.secondary)
                        }

                        Text(String(format: "· %.1f°C", s.batteryTempC))
                            .font(.system(size: 11.5).monospacedDigit())
                            .foregroundStyle(s.batteryTempC >= coordinator.config.heatPauseTempC ? Color.red : .secondary)
                    }

                    HStack(spacing: 5) {
                        Circle()
                            .fill(statusDotColor)
                            .frame(width: 6.5, height: 6.5)
                        Text(coordinator.activeAction.shortLabel)
                            .font(.system(size: 11.5))
                            .foregroundStyle(.secondary)
                            .lineLimit(1)
                        if let mins = s.timeRemainingMinutes, mins > 0 {
                            Text(String(format: "· %dh %02dm", mins / 60, mins % 60))
                                .font(.system(size: 11).monospacedDigit())
                                .foregroundStyle(.secondary)
                        }
                    }
                }

                Spacer(minLength: 6)

                HStack(spacing: 6) {
                    if coordinator.platformMode == .legionHackintosh {
                        quickActionButton(
                            title: "养护",
                            symbol: "shield.lefthalf.filled",
                            isActive: s.legion.vpc.conservationMode == true,
                            tint: .green
                        ) {
                            coordinator.setLegionConservation(!(s.legion.vpc.conservationMode == true))
                        }
                        .disabled(!s.legion.vpc.available)

                        quickActionButton(
                            title: "快充",
                            symbol: "bolt.fill",
                            isActive: s.legion.vpc.rapidChargeMode == true,
                            tint: .orange
                        ) {
                            coordinator.setLegionRapidCharge(!(s.legion.vpc.rapidChargeMode == true))
                        }
                        .disabled(!s.legion.vpc.available)
                    } else {
                        quickActionButton(
                            title: "充满",
                            symbol: "bolt.fill",
                            isActive: coordinator.manualTopUpActive,
                            tint: .green
                        ) {
                            coordinator.toggleTopUp()
                        }

                        quickActionButton(
                            title: "放电",
                            symbol: "arrow.down.circle",
                            isActive: coordinator.manualForceDischargeActive,
                            tint: .orange
                        ) {
                            coordinator.toggleForceDischarge()
                        }
                    }
                }
            }

            // Optional dismissible feedback banner
            if let banner = coordinator.statusBannerMessage {
                HStack(spacing: 8) {
                    Text(banner)
                        .font(.system(size: 11))
                        .foregroundStyle(.primary)
                        .fixedSize(horizontal: false, vertical: true)
                    Spacer()
                    Button {
                        coordinator.statusBannerMessage = nil
                    } label: {
                        Image(systemName: "xmark")
                            .font(.system(size: 10, weight: .semibold))
                            .foregroundStyle(.secondary)
                    }
                    .buttonStyle(.plain)
                }
                .padding(.horizontal, 10)
                .padding(.vertical, 6)
                .background(
                    RoundedRectangle(cornerRadius: 8, style: .continuous)
                        .fill(Color.primary.opacity(0.06))
                )
            }

            // 2. Signature Live Power Sankey Diagram + Inline Node Inspector
            SankeyCanvasView(
                snapshot: s,
                graph: coordinator.sankey,
                useHardwarePercent: coordinator.config.useHardwarePercent,
                chargerPacerEnabled: coordinator.config.chargerThermalPacerEnabled,
                chargerPacerState: coordinator.chargerPacerState,
                chargerPacerThirdPartyOnly: coordinator.config.chargerPacerThirdPartyOnly,
                selectedNode: $selectedNode
            )

            // 3. Neutral Section Switcher
            let visibleTabs: [PopoverSectionTab] = coordinator.platformMode == .legionHackintosh
                ? [.control, .health, .settings]
                : PopoverSectionTab.allCases
            NeutralSegmentedControl(
                options: visibleTabs.map { ($0, $0.rawValue) },
                selection: $activeTab
            )

            // 4. Active Section Content
            Group {
                switch activeTab {
                case .control:
                    ControlTabView(coordinator: coordinator)
                case .automation:
                    AutomationTabView(coordinator: coordinator)
                case .health:
                    HealthProcessTabView(coordinator: coordinator)
                case .settings:
                    SettingsTabView(coordinator: coordinator)
                }
            }
            .frame(maxWidth: .infinity, alignment: .leading)
        }
        .padding(14)
        .frame(width: 404)
        .background(
            GeometryReader { geo in
                Color.clear.preference(key: PopoverHeightKey.self, value: geo.size.height)
            }
        )
        .onPreferenceChange(PopoverHeightKey.self) { height in
            if height > 60 {
                onHeightChange?(height)
            }
        }
    }

    private func quickActionButton(
        title: String,
        symbol: String,
        isActive: Bool,
        tint: Color,
        action: @escaping () -> Void
    ) -> some View {
        Button(action: action) {
            HStack(spacing: 4) {
                Image(systemName: symbol)
                    .font(.system(size: 10.5, weight: .semibold))
                Text(title)
                    .font(.system(size: 11.5, weight: .medium))
            }
            .padding(.horizontal, 8)
            .padding(.vertical, 5)
            .foregroundStyle(isActive ? tint : .primary)
            .background(
                RoundedRectangle(cornerRadius: 7, style: .continuous)
                    .fill(isActive ? tint.opacity(0.18) : Color.primary.opacity(0.06))
            )
        }
        .buttonStyle(.plain)
    }

    private var statusDotColor: Color {
        switch coordinator.activeAction {
        case .holdingAtLimit, .legionConservationHolding: return .green
        case .nativeSystemManaged(let l):
            return (coordinator.snapshot.physicalCableAttached && !coordinator.snapshot.isCharging && l < 100) ? .green : .accentColor
        case .autoDischargingToLimit, .manualForceDischarge, .calibrating, .legionRapidCharging, .legionBatteryDischarging, .onBattery:
            return .orange
        case .heatPaused:
            return .red
        case .chargerThermalCooling(_, _, _, let adapterRest, _):
            return adapterRest ? .orange : .teal
        case .chargingToLimit, .manualTopUpToFull, .legionConservationCharging, .legionNormalCharging:
            return .accentColor
        case .monitoringOnly:
            return .secondary
        }
    }
}
