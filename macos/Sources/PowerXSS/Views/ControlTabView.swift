import SwiftUI

/// Primary Charge Limit, Sailing Mode, Discharge, Heat Protection, MagSafe LED, and Energy Mode controls.
public struct ControlTabView: View {
    @ObservedObject public var coordinator: ChargeCoordinator

    public init(coordinator: ChargeCoordinator) {
        self.coordinator = coordinator
    }

    private var isHardwareEngine: Bool {
        coordinator.config.engineMode == .hardwareSMC
    }

    public var body: some View {
        if coordinator.platformMode == .legionHackintosh {
            legionControlBody
        } else {
            appleSiliconBody
        }
    }

    private var legionControlBody: some View {
        let vpc = coordinator.snapshot.legion.vpc
        let ec = coordinator.snapshot.legion.ec

        return VStack(alignment: .leading, spacing: 11) {
            // 1. IdeaVPC Hardware Battery & Power Controls (replaces YogaSMCNC power toggles, zero root)
            VStack(alignment: .leading, spacing: 8) {
                if !vpc.available {
                    Text("未检测到 IdeaVPC 服务（需要加载 YogaSMC.kext）。")
                        .font(.system(size: 11))
                        .foregroundStyle(.secondary)
                }

                HStack {
                    VStack(alignment: .leading, spacing: 1) {
                        Text("电池养护模式")
                            .font(.system(size: 12.5, weight: .medium))
                        Text("约 75–80% 硬件旁路停充")
                            .font(.system(size: 10.5))
                            .foregroundStyle(.secondary)
                    }
                    Spacer()
                    Toggle(
                        "电池养护模式",
                        isOn: Binding(
                            get: { vpc.conservationMode == true },
                            set: { coordinator.setLegionConservation($0) }
                        )
                    )
                    .labelsHidden()
                    .toggleStyle(.switch)
                    .controlSize(.small)
                    .disabled(!vpc.available)
                }

                HStack {
                    VStack(alignment: .leading, spacing: 1) {
                        Text("快速充电模式")
                            .font(.system(size: 12.5, weight: .medium))
                        Text("开启时自动关闭养护模式")
                            .font(.system(size: 10.5))
                            .foregroundStyle(.secondary)
                    }
                    Spacer()
                    Toggle(
                        "快速充电模式",
                        isOn: Binding(
                            get: { vpc.rapidChargeMode == true },
                            set: { coordinator.setLegionRapidCharge($0) }
                        )
                    )
                    .labelsHidden()
                    .toggleStyle(.switch)
                    .controlSize(.small)
                    .disabled(!vpc.available)
                }

                HStack {
                    Text("关机 / 睡眠 USB 供电")
                        .font(.system(size: 12))
                        .foregroundStyle(vpc.available ? .primary : .secondary)
                    Spacer()
                    Toggle(
                        "关机 / 睡眠 USB 供电",
                        isOn: Binding(
                            get: { vpc.alwaysOnUSBMode == true },
                            set: { coordinator.setLegionAlwaysOnUSB($0) }
                        )
                    )
                    .labelsHidden()
                    .toggleStyle(.switch)
                    .controlSize(.small)
                    .disabled(!vpc.available)
                }

                HStack {
                    Toggle(
                        "Fn 键默认锁定",
                        isOn: Binding(
                            get: { vpc.fnLockMode == true },
                            set: { coordinator.setLegionFnLock($0) }
                        )
                    )
                    .toggleStyle(.checkbox)
                    .font(.system(size: 12))
                    .disabled(!vpc.available || vpc.fnLockMode == nil)

                    Spacer()

                    Toggle("充电时防休眠", isOn: $coordinator.config.preventSleepUntilLimit)
                        .toggleStyle(.checkbox)
                        .font(.system(size: 12))
                }
            }

            if ec.available {
                Divider().opacity(0.5)

                // 2. Legion EC Performance Modes (zero root via debug.legionec.mode)
                VStack(alignment: .leading, spacing: 7) {
                    HStack {
                        Text("EC 性能模式")
                            .font(.system(size: 12, weight: .semibold))
                        Spacer()
                        if let cur = ec.mode {
                            Text(cur.title)
                                .font(.system(size: 11))
                                .foregroundStyle(.secondary)
                        }
                    }

                    NeutralSegmentedControl(
                        options: LegionECModeOption.allCases.map { ($0, $0.title) },
                        selection: Binding(
                            get: { ec.mode ?? .balanced },
                            set: { coordinator.setLegionECMode($0) }
                        ),
                        compact: true
                    )

                    Text(legionECDetailText(ec))
                        .font(.system(size: 10.5, design: .monospaced))
                        .foregroundStyle(.secondary)

                    if ec.guardCapW > 0 || ec.skinCapW > 0 {
                        Text("温控降频保护生效中：封装 cap \(ec.guardCapW)W · 机身 cap \(ec.skinCapW)W")
                            .font(.system(size: 10.5).monospacedDigit())
                            .foregroundStyle(.orange)
                    }
                }
            }
        }
    }

    private func legionECDetailText(_ ec: LegionECTelemetry) -> String {
        let plText: String
        if let p1 = ec.activePL1W, let p2 = ec.activePL2W {
            plText = "PL1/PL2 \(p1)/\(p2)W"
        } else {
            plText = "PL n/a"
        }
        var parts: [String] = [plText]
        if let pkg = ec.pkgTempC { parts.append("封装 \(pkg)°C") }
        if let sen = ec.skinTempC { parts.append("SEN1 \(sen)°C") }
        if let epp = ec.epp { parts.append("EPP \(epp)") }
        return parts.joined(separator: " · ")
    }

    private var appleSiliconBody: some View {
        VStack(alignment: .leading, spacing: 11) {
            if coordinator.platformMode == .appleSilicon || coordinator.nativeChargeStatus.supported {
                // 1. Engine Mode Selector (compact neutral pills — zero clipping, zero loud blue)
                HStack {
                    Text("控制引擎")
                        .font(.system(size: 12, weight: .medium))
                        .foregroundStyle(.secondary)
                    Spacer()
                    NeutralSegmentedControl(
                        options: [
                            (.hardwareSMC, "硬件 SMC"),
                            (.nativeSystem, "系统原生")
                        ],
                        selection: $coordinator.config.engineMode,
                        compact: true
                    )
                    .frame(width: 162)
                }
            }

            // Show helper install / legacy migration prompt when Hardware SMC engine lacks an up-to-date daemon
            if isHardwareEngine && (!coordinator.helperStatus.isInstalledAndRunning || coordinator.helperStatus.needsUpgrade) {
                let legacy = coordinator.helperStatus.usingLegacyPowerVeinHelper
                let upgrading = coordinator.helperStatus.needsUpgrade
                let curVer = coordinator.helperStatus.version.isEmpty ? "旧版" : coordinator.helperStatus.version
                let targetVer = HelperStatusSnapshot.expectedVersion
                let message = legacy
                    ? "检测到旧版 PowerVein 守护进程，点此一键迁移至 PowerXSS"
                    : (upgrading ? "检测到旧版守护组件 (\(curVer))，请更新至 \(targetVer)" : "需安装特权守护组件以写入 SMC 限充与放电键")
                let btnTitle = legacy ? "一键迁移" : (upgrading ? "一键更新 (\(targetVer))" : "一键启用")
                HStack(spacing: 8) {
                    Image(systemName: upgrading ? "arrow.triangle.2.circlepath.circle" : "lock.shield")
                        .font(.system(size: 13))
                        .foregroundStyle(.orange)
                    Text(message)
                        .font(.system(size: 11))
                        .foregroundStyle(.secondary)
                        .lineLimit(2)
                    Spacer(minLength: 4)
                    Button(btnTitle) {
                        coordinator.installHelper()
                    }
                    .buttonStyle(.borderedProminent)
                    .controlSize(.small)
                }
                .padding(.horizontal, 10)
                .padding(.vertical, 7)
                .background(
                    RoundedRectangle(cornerRadius: 8, style: .continuous)
                        .fill(Color.orange.opacity(0.12))
                )
            }

            Divider().opacity(0.5)

            // 2. Charge Limit Control
            VStack(alignment: .leading, spacing: 6) {
                HStack {
                    Toggle("启用充电上限", isOn: $coordinator.config.enabled)
                        .toggleStyle(.switch)
                        .controlSize(.small)
                        .font(.system(size: 12.5, weight: .medium))

                    Text(isHardwareEngine ? "20–100%" : "80–100%")
                        .font(.system(size: 10.5).monospacedDigit())
                        .foregroundStyle(.secondary)

                    Spacer()

                    Text("\(effectiveTargetDisplay)%")
                        .font(.system(size: 15, weight: .semibold).monospacedDigit())
                        .foregroundStyle(coordinator.config.enabled ? .primary : .secondary)
                }

                if isHardwareEngine {
                    Slider(
                        value: Binding(
                            get: { Double(coordinator.config.targetLimit) },
                            set: { coordinator.config.targetLimit = Int($0.rounded()) }
                        ),
                        in: 20...100,
                        step: 1
                    )
                    .disabled(!coordinator.config.enabled)

                    HStack(spacing: 5) {
                        ForEach([50, 60, 70, 80, 90, 100], id: \.self) { preset in
                            presetPill(preset)
                        }
                    }
                } else {
                    HStack(spacing: 5) {
                        ForEach(coordinator.nativeChargeStatus.steps, id: \.self) { step in
                            presetPill(step)
                        }
                    }
                    if !coordinator.nativeChargeStatus.supported {
                        Text(coordinator.nativeChargeStatus.error ?? "当前系统不支持原生充电上限，请在上方切至硬件 SMC 引擎。")
                            .font(.system(size: 11))
                            .foregroundStyle(.red)
                    }
                }
            }

            // 3. Hardware SMC Protection Features
            if isHardwareEngine {
                Divider().opacity(0.5)

                VStack(spacing: 7) {
                    HStack {
                        Toggle("航行模式", isOn: $coordinator.config.sailingEnabled)
                            .toggleStyle(.checkbox)
                            .font(.system(size: 12))
                        Spacer()
                        Stepper(value: $coordinator.config.sailingDropPercent, in: 2...15) {
                            Text("回充点 \(coordinator.config.resumeThreshold)% (-\(coordinator.config.sailingDropPercent)%)")
                                .font(.system(size: 11.5).monospacedDigit())
                                .foregroundStyle(coordinator.config.sailingEnabled ? .primary : .secondary)
                        }
                        .controlSize(.small)
                        .disabled(!coordinator.config.sailingEnabled)
                    }

                    HStack {
                        Toggle("高于上限自动放电", isOn: $coordinator.config.autoDischargeAboveLimit)
                            .toggleStyle(.checkbox)
                            .font(.system(size: 12))
                        Spacer()
                        if coordinator.config.autoDischargeAboveLimit {
                            Toggle("允许合盖放电", isOn: $coordinator.config.allowClamshellDischarge)
                                .toggleStyle(.checkbox)
                                .font(.system(size: 11.5))
                                .foregroundStyle(.secondary)
                        }
                    }

                    HStack {
                        Toggle("高温停充保护", isOn: $coordinator.config.heatProtectionEnabled)
                            .toggleStyle(.checkbox)
                            .font(.system(size: 12))
                        Spacer()
                        Stepper(value: $coordinator.config.heatPauseTempC, in: 33...46, step: 1) {
                            Text(String(format: "≥ %.0f°C 停充", coordinator.config.heatPauseTempC))
                                .font(.system(size: 11.5).monospacedDigit())
                                .foregroundStyle(coordinator.config.heatProtectionEnabled ? .primary : .secondary)
                        }
                        .controlSize(.small)
                        .disabled(!coordinator.config.heatProtectionEnabled)
                    }

                    HStack {
                        Toggle("充电头防过热降速", isOn: $coordinator.config.chargerThermalPacerEnabled)
                            .toggleStyle(.checkbox)
                            .font(.system(size: 12))
                        Spacer()
                        Stepper(value: $coordinator.config.chargerPacerSafeWatts, in: 30...70, step: 5) {
                            Text("基准 \(coordinator.config.chargerPacerSafeWatts)W")
                                .font(.system(size: 11.5).monospacedDigit())
                                .foregroundStyle(coordinator.config.chargerThermalPacerEnabled ? .primary : .secondary)
                        }
                        .controlSize(.small)
                        .disabled(!coordinator.config.chargerThermalPacerEnabled)
                    }

                    if coordinator.config.chargerThermalPacerEnabled {
                        chargerPacerCard
                    }

                    HStack {
                        Toggle("达上限前防休眠", isOn: $coordinator.config.preventSleepUntilLimit)
                            .toggleStyle(.checkbox)
                            .font(.system(size: 12))
                        Spacer()
                        Toggle("按硬件真实电量", isOn: $coordinator.config.useHardwarePercent)
                            .toggleStyle(.checkbox)
                            .font(.system(size: 12))
                    }
                }

                Divider().opacity(0.5)

                // 4. MagSafe LED & System Energy Mode
                VStack(spacing: 7) {
                    if coordinator.helperStatus.ledCap != "missing" {
                        HStack {
                            Text("MagSafe 指示灯")
                                .font(.system(size: 12))
                                .foregroundStyle(.secondary)
                            Spacer()
                            Picker("MagSafe 指示灯", selection: $coordinator.config.magSafePolicy) {
                                Text("跟随上限(绿/橙)").tag(MagSafeLEDPolicy.reflectLimit)
                                Text("系统默认").tag(MagSafeLEDPolicy.systemAuto)
                                Text("常灭").tag(MagSafeLEDPolicy.alwaysOff)
                            }
                            .labelsHidden()
                            .controlSize(.small)
                            .frame(width: 150)
                        }
                    }

                    HStack {
                        let modes: [SystemEnergyMode] = coordinator.supportsHighPowerMode ? SystemEnergyMode.allCases : [.lowPower, .automatic]
                        Text("系统电源模式")
                            .font(.system(size: 12))
                            .foregroundStyle(.secondary)
                        Spacer()
                        NeutralSegmentedControl(
                            options: modes.map { ($0, $0.title) },
                            selection: Binding(
                                get: { coordinator.energyMode },
                                set: { coordinator.applyEnergyMode($0) }
                            ),
                            compact: true
                        )
                        .frame(width: coordinator.supportsHighPowerMode ? 176 : 124)
                    }
                }
            }
        }
    }

    private var chargerPacerCard: some View {
        let st = coordinator.chargerPacerState
        let s = coordinator.snapshot
        let barColor: Color = st.isAdapterResting ? .orange : (st.isCooling ? .teal : (st.isHeating ? .orange : .secondary.opacity(0.55)))
        let dotColor: Color = st.isAdapterResting ? .orange : (st.isCooling ? .teal : ((st.isAdapterThrottledNow || st.isHeating) ? .orange : .secondary.opacity(0.45)))

        return VStack(alignment: .leading, spacing: 6) {
            HStack(spacing: 5) {
                Circle()
                    .fill(dotColor)
                    .frame(width: 6, height: 6)
                Text(chargerPacerStatusLine)
                    .font(.system(size: 11, weight: (st.isCooling || st.isAdapterResting) ? .medium : .regular))
                    .foregroundStyle(.primary)
                    .lineLimit(1)
            }

            if s.physicalCableAttached && st.active {
                HStack(spacing: 8) {
                    GeometryReader { geo in
                        ZStack(alignment: .leading) {
                            RoundedRectangle(cornerRadius: 2.5, style: .continuous)
                                .fill(Color.primary.opacity(0.10))
                            RoundedRectangle(cornerRadius: 2.5, style: .continuous)
                                .fill(barColor)
                                .frame(width: max(0, min(1, st.heatRatio)) * geo.size.width)
                        }
                    }
                    .frame(height: 5)

                    Text("积热 \(st.heatPercent)%")
                        .font(.system(size: 10.5).monospacedDigit())
                        .foregroundStyle(.secondary)
                }
            }

            Toggle("散不掉热时借电池歇一会儿（电量 > 50%）", isOn: $coordinator.config.chargerPacerAllowAdapterRest)
                .toggleStyle(.checkbox)
                .font(.system(size: 11))
                .foregroundStyle(.secondary)

            HStack(spacing: 6) {
                Toggle("仅第三方充电头", isOn: $coordinator.config.chargerPacerThirdPartyOnly)
                    .toggleStyle(.checkbox)
                    .font(.system(size: 11))
                    .foregroundStyle(.secondary)

                Spacer(minLength: 4)

                if s.physicalCableAttached && st.active {
                    let rated = st.sessionPeakWatts > 0 ? st.sessionPeakWatts : s.adapterRatedWatts
                    let kind = s.isThirdPartyAdapter ? "第三方" : "电源"
                    let effSuffix = st.learnedThrottleCount > 0 ? " · 生效 \(Int(st.effectiveSafeWatts.rounded()))W" : ""
                    let learnSuffix = st.learnedThrottleCount > 0 ? " · 已调低 \(st.learnedThrottleCount) 次" : ""
                    Text("\(rated)W \(kind)\(effSuffix)\(learnSuffix)")
                        .font(.system(size: 10.5).monospacedDigit())
                        .foregroundStyle(.secondary)
                        .lineLimit(1)
                }

                if coordinator.learnedChargerProfileCount > 0 {
                    Button("重置") {
                        coordinator.resetLearnedChargerProfiles()
                    }
                    .buttonStyle(.plain)
                    .font(.system(size: 10.5))
                    .foregroundStyle(.secondary)
                }
            }
        }
        .padding(.horizontal, 9)
        .padding(.vertical, 7)
        .background(
            RoundedRectangle(cornerRadius: 8, style: .continuous)
                .fill(Color.primary.opacity(0.05))
        )
    }

    private var chargerPacerStatusLine: String {
        let st = coordinator.chargerPacerState
        let s = coordinator.snapshot
        if !s.physicalCableAttached {
            return "未接电源"
        }
        if s.adapterRatedWatts <= 0 {
            return "正在识别电源..."
        }
        if coordinator.config.chargerPacerThirdPartyOnly && !s.isThirdPartyAdapter {
            return "苹果原装充电头 · 无需干预"
        }
        if st.isEmergencyBypass {
            return "电量低于 20% · 优先回血暂不干预"
        }
        if st.isAdapterResting {
            if let eta = st.estimatedSecondsToSwitch {
                return "借电池让充电头降温（0W）· 约 \(eta)s 后切回插电"
            }
            return "借电池让充电头降温（0W）"
        }
        if st.isCooling && st.isHeating && st.coolingReason != .loadShed {
            return "仅主板供电仍偏高（\(Int(s.systemLoadW.rounded()))W > \(Int(st.effectiveSafeWatts.rounded()))W），难以降温"
        }
        if st.isCooling && st.coolingReason == .loadShed {
            return "电脑负载较高 · 暂不充电池（降到 \(st.loadShedExitWatts)W 以下恢复）"
        }
        if st.isCooling && st.coolingReason == .adapterThrottled {
            if let eta = st.estimatedSecondsToSwitch {
                return "充电头已降到 \(s.adapterRatedWatts)W · 仅主板供电（约 \(eta)s 后重试）"
            }
            return "充电头已降到 \(s.adapterRatedWatts)W · 仅主板供电等它降温"
        }
        if st.isCooling {
            if let eta = st.estimatedSecondsToSwitch {
                return "停充散热中（仅主板供电）· 约 \(eta)s 后继续充"
            }
            return "停充散热中（仅主板供电）"
        }
        if case .holdingAtLimit = coordinator.activeAction {
            return "已到充电上限 · 仅主板供电"
        }
        if st.isHeating {
            if let eta = st.estimatedSecondsToSwitch {
                return "快充中 · 约 \(eta)s 后停充散热"
            }
            return "快充中 · 正在积热"
        }
        return "低负载 · 充电头温度平稳"
    }

    private var effectiveTargetDisplay: Int {
        if isHardwareEngine {
            return coordinator.config.targetLimit
        }
        return max(80, min(100, ((coordinator.config.targetLimit + 2) / 5) * 5))
    }

    private func presetPill(_ value: Int) -> some View {
        let active = effectiveTargetDisplay == value && coordinator.config.enabled
        return Button {
            coordinator.config.enabled = true
            coordinator.config.targetLimit = value
        } label: {
            Text("\(value)%")
                .font(.system(size: 11, weight: active ? .semibold : .regular).monospacedDigit())
                .foregroundStyle(active ? Color.accentColor : .secondary)
                .frame(maxWidth: .infinity)
                .padding(.vertical, 4)
                .background(
                    RoundedRectangle(cornerRadius: 6, style: .continuous)
                        .fill(active ? Color.accentColor.opacity(0.16) : Color.primary.opacity(0.05))
                )
        }
        .buttonStyle(.plain)
    }
}
