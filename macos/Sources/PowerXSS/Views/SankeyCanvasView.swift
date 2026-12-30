import SwiftUI

/// Interactive 2-column direct live power Sankey diagram rendered with SwiftUI Canvas.
/// Clicking any node reveals its hardware telemetry inline right below the flow.
public struct SankeyCanvasView: View {
    public let snapshot: PowerSnapshot
    public let graph: SankeyGraphModel
    public let useHardwarePercent: Bool
    public let chargerPacerEnabled: Bool
    public let chargerPacerState: ChargerPacerRuntimeState
    public let chargerPacerThirdPartyOnly: Bool
    @Binding public var selectedNode: SankeyNodeID?

    @Environment(\.accessibilityReduceMotion) private var reduceMotion
    @Environment(\.colorScheme) private var colorScheme

    public init(
        snapshot: PowerSnapshot,
        graph: SankeyGraphModel,
        useHardwarePercent: Bool,
        chargerPacerEnabled: Bool = false,
        chargerPacerState: ChargerPacerRuntimeState = ChargerPacerRuntimeState(),
        chargerPacerThirdPartyOnly: Bool = true,
        selectedNode: Binding<SankeyNodeID?>
    ) {
        self.snapshot = snapshot
        self.graph = graph
        self.useHardwarePercent = useHardwarePercent
        self.chargerPacerEnabled = chargerPacerEnabled
        self.chargerPacerState = chargerPacerState
        self.chargerPacerThirdPartyOnly = chargerPacerThirdPartyOnly
        self._selectedNode = selectedNode
    }

    private struct NodeLayout {
        let id: SankeyNodeID
        let title: String
        let watts: Double
        let rect: CGRect
        let labelY: CGFloat
        let color: Color
    }

    public var body: some View {
        VStack(spacing: 8) {
            GeometryReader { geo in
                let layouts = computeLayout(in: geo.size)
                ZStack {
                    Canvas { ctx, _ in
                        drawRibbons(in: &ctx, layouts: layouts)
                        drawNodeBars(in: &ctx, layouts: layouts)
                    }

                    ForEach(layouts, id: \.id) { item in
                        nodeLabelButton(for: item, canvasWidth: geo.size.width)
                    }
                }
            }
            .frame(height: 176)

            if let sel = selectedNode {
                Divider().opacity(0.45)
                nodeInspector(for: sel)
                    .transition(reduceMotion ? .opacity : .opacity.combined(with: .move(edge: .top)))
            }

            if snapshot.platformMode == .legionHackintosh && snapshot.legion.dgpu.present {
                Divider().opacity(0.40)
                legionDGPUFooter(snapshot.legion.dgpu)
            }
        }
        .padding(.horizontal, 12)
        .padding(.vertical, 10)
        .background(
            RoundedRectangle(cornerRadius: 12, style: .continuous)
                .fill(Color.primary.opacity(colorScheme == .dark ? 0.06 : 0.04))
        )
    }

    // MARK: - Deterministic Proportional Sankey Geometry
    private func computeLayout(in size: CGSize) -> [NodeLayout] {
        let padTop: CGFloat = 12
        let padBottom: CGFloat = 12
        let usableH = max(80, size.height - padTop - padBottom)
        let barW: CGFloat = 7
        let leftX: CGFloat = 86
        let rightX: CGFloat = size.width - 96 - barW

        let totalW = max(0.5, graph.totalBusW)

        // Left column: Adapter and/or Battery Source
        let isLegion = snapshot.platformMode == .legionHackintosh
        var leftSpecs: [(SankeyNodeID, String, Double, Color)] = []
        if graph.adapterInW > 0.05 {
            let title: String
            if isLegion {
                title = snapshot.adapterRatedWatts > 0 ? "\(snapshot.adapterRatedWatts)W(已测)" : "电源(已测)"
            } else {
                title = snapshot.adapterRatedWatts > 0 ? "\(snapshot.adapterRatedWatts)W 电源" : "外接电源"
            }
            leftSpecs.append((.adapter, title, graph.adapterInW, .green))
        }
        if graph.batteryDischargeW > 0.15 {
            leftSpecs.append((.batterySource, "电池供电", graph.batteryDischargeW, .orange))
        }
        if leftSpecs.isEmpty {
            leftSpecs.append((.batterySource, "电池供电", totalW, .orange))
        }

        // Right column: Chip, Display, Other, Battery Charge
        var rightSpecs: [(SankeyNodeID, String, Double, Color)] = []
        if graph.chipW > 0.05 {
            rightSpecs.append((.chip, isLegion ? "CPU 核心" : "芯片 SoC", graph.chipW, .accentColor))
        }
        if graph.displayW > 0.05 {
            rightSpecs.append((.display, isLegion ? "Intel 核显" : "内建屏幕", graph.displayW, .cyan))
        }
        if graph.otherSystemW > 0.05 {
            let otherTitle: String
            if isLegion {
                otherTitle = snapshot.isPartialACMetering ? "片上 Uncore" : "主板与屏幕"
            } else {
                otherTitle = "主板与外设"
            }
            rightSpecs.append((.otherSystem, otherTitle, graph.otherSystemW, .secondary))
        }
        if graph.batteryChargeW > 0.15 {
            rightSpecs.append((.batteryCharge, "充入电池", graph.batteryChargeW, .green))
        }

        func stackColumn(_ specs: [(SankeyNodeID, String, Double, Color)], x: CGFloat) -> [NodeLayout] {
            let count = specs.count
            guard count > 0 else { return [] }
            let gap: CGFloat = count > 1 ? 14 : 0
            let totalGaps = gap * CGFloat(max(0, count - 1))
            let minBarH: CGFloat = 8
            let maxBarsBudget = max(CGFloat(count) * minBarH, usableH - totalGaps)
            let targetSpan = min(maxBarsBudget, usableH * 0.78)
            var heights = specs.map { max(10.0, CGFloat($0.2 / totalW) * targetSpan) }
            let rawSum = heights.reduce(0, +)
            if rawSum > maxBarsBudget {
                let colTotalW = max(0.01, specs.reduce(0.0) { $0 + max(0.0, $1.2) })
                let flexBudget = max(0, maxBarsBudget - CGFloat(count) * minBarH)
                heights = specs.map { minBarH + flexBudget * CGFloat(max(0.0, $0.2) / colTotalW) }
            }

            let totalColH = heights.reduce(0, +) + totalGaps
            var curY = padTop + max(0, (usableH - totalColH) * 0.5)
            var rects: [CGRect] = []
            for h in heights {
                rects.append(CGRect(x: x, y: curY, width: barW, height: h))
                curY += h + gap
            }

            // Two-pass vertical anti-overlap relaxation for labels
            let minPitch: CGFloat = 31
            let minLabelY: CGFloat = 16
            let maxLabelY = max(minLabelY, size.height - 16)
            var labelYs = rects.map { $0.midY }
            if count > 1 {
                labelYs[0] = max(minLabelY, labelYs[0])
                for i in 1..<count {
                    labelYs[i] = max(labelYs[i], labelYs[i - 1] + minPitch)
                }
                if labelYs[count - 1] > maxLabelY {
                    labelYs[count - 1] = maxLabelY
                    for i in stride(from: count - 2, through: 0, by: -1) {
                        labelYs[i] = min(labelYs[i], labelYs[i + 1] - minPitch)
                    }
                }
                if labelYs[0] < minLabelY {
                    labelYs[0] = minLabelY
                    for i in 1..<count {
                        labelYs[i] = max(labelYs[i], labelYs[i - 1] + minPitch)
                    }
                }
            } else {
                labelYs[0] = min(maxLabelY, max(minLabelY, labelYs[0]))
            }

            var out: [NodeLayout] = []
            for (idx, sp) in specs.enumerated() {
                out.append(NodeLayout(
                    id: sp.0,
                    title: sp.1,
                    watts: sp.2,
                    rect: rects[idx],
                    labelY: labelYs[idx],
                    color: sp.3
                ))
            }
            return out
        }

        return stackColumn(leftSpecs, x: leftX) + stackColumn(rightSpecs, x: rightX)
    }

    private func drawRibbons(in ctx: inout GraphicsContext, layouts: [NodeLayout]) {
        let map = Dictionary(uniqueKeysWithValues: layouts.map { ($0.id, $0) })

        var srcTotals: [SankeyNodeID: Double] = [:]
        var dstTotals: [SankeyNodeID: Double] = [:]
        for edge in graph.edges {
            srcTotals[edge.from, default: 0] += edge.watts
            dstTotals[edge.to, default: 0] += edge.watts
        }

        var srcCursors: [SankeyNodeID: CGFloat] = Dictionary(uniqueKeysWithValues: layouts.map { ($0.id, $0.rect.minY) })
        var dstCursors: [SankeyNodeID: CGFloat] = Dictionary(uniqueKeysWithValues: layouts.map { ($0.id, $0.rect.minY) })

        for edge in graph.edges {
            guard let src = map[edge.from], let dst = map[edge.to] else { continue }
            let srcTotal = max(0.01, srcTotals[edge.from] ?? edge.watts)
            let dstTotal = max(0.01, dstTotals[edge.to] ?? edge.watts)
            let srcThick = max(2.0, src.rect.height * CGFloat(edge.watts / srcTotal))
            let dstThick = max(2.0, dst.rect.height * CGFloat(edge.watts / dstTotal))

            let y0Top = srcCursors[edge.from] ?? src.rect.minY
            let y0Bot = min(src.rect.maxY, y0Top + srcThick)
            let y1Top = dstCursors[edge.to] ?? dst.rect.minY
            let y1Bot = min(dst.rect.maxY, y1Top + dstThick)

            drawCubicRibbon(
                ctx: &ctx,
                x0: src.rect.maxX, y0Top: y0Top, y0Bot: y0Bot,
                x1: dst.rect.minX, y1Top: y1Top, y1Bot: y1Bot,
                srcColor: src.color,
                dstColor: dst.color,
                dimmed: isEdgeDimmed(edge)
            )
            srcCursors[edge.from] = y0Bot
            dstCursors[edge.to] = y1Bot
        }
    }

    private func isEdgeDimmed(_ edge: SankeyFlowEdge) -> Bool {
        guard let sel = selectedNode else { return false }
        return edge.from != sel && edge.to != sel
    }

    private func drawCubicRibbon(
        ctx: inout GraphicsContext,
        x0: CGFloat, y0Top: CGFloat, y0Bot: CGFloat,
        x1: CGFloat, y1Top: CGFloat, y1Bot: CGFloat,
        srcColor: Color,
        dstColor: Color,
        dimmed: Bool
    ) {
        let midX = (x0 + x1) * 0.5
        var fillPath = Path()
        fillPath.move(to: CGPoint(x: x0, y: y0Top))
        fillPath.addCurve(
            to: CGPoint(x: x1, y: y1Top),
            control1: CGPoint(x: midX, y: y0Top),
            control2: CGPoint(x: midX, y: y1Top)
        )
        fillPath.addLine(to: CGPoint(x: x1, y: y1Bot))
        fillPath.addCurve(
            to: CGPoint(x: x0, y: y0Bot),
            control1: CGPoint(x: midX, y: y1Bot),
            control2: CGPoint(x: midX, y: y0Bot)
        )
        fillPath.closeSubpath()

        if dimmed {
            ctx.fill(fillPath, with: .color(dstColor.opacity(0.06)))
        } else {
            let gradient = Gradient(stops: [
                .init(color: srcColor.opacity(colorScheme == .dark ? 0.30 : 0.24), location: 0.0),
                .init(color: dstColor.opacity(colorScheme == .dark ? 0.17 : 0.13), location: 0.5),
                .init(color: dstColor.opacity(colorScheme == .dark ? 0.30 : 0.24), location: 1.0)
            ])
            ctx.fill(
                fillPath,
                with: .linearGradient(
                    gradient,
                    startPoint: CGPoint(x: x0, y: 0),
                    endPoint: CGPoint(x: x1, y: 0)
                )
            )
        }
    }

    private func drawNodeBars(in ctx: inout GraphicsContext, layouts: [NodeLayout]) {
        for item in layouts {
            let isSelected = (selectedNode == item.id)
            let connectedToSelected = selectedNode == nil
                || item.id == selectedNode
                || graph.edges.contains { ($0.from == selectedNode && $0.to == item.id) || ($0.to == selectedNode && $0.from == item.id) }
            let pill = Path(roundedRect: item.rect, cornerRadius: 3.5)
            ctx.fill(pill, with: .color(item.color.opacity(connectedToSelected ? 0.92 : 0.32)))
            if isSelected {
                let ring = Path(roundedRect: item.rect.insetBy(dx: -1.5, dy: -1.5), cornerRadius: 4.5)
                ctx.stroke(ring, with: .color(.primary.opacity(0.75)), lineWidth: 1.0)
            }
        }
    }

    @ViewBuilder
    private func nodeLabelButton(for item: NodeLayout, canvasWidth: CGFloat) -> some View {
        let isLeft = item.rect.minX < canvasWidth * 0.5
        let isSelected = (selectedNode == item.id)

        Button {
            withAnimation(reduceMotion ? nil : .easeOut(duration: 0.16)) {
                selectedNode = (selectedNode == item.id) ? nil : item.id
            }
        } label: {
            VStack(alignment: isLeft ? .trailing : .leading, spacing: 1) {
                Text(item.title)
                    .font(.system(size: 10.5, weight: isSelected ? .semibold : .medium))
                    .foregroundStyle(isSelected ? .primary : .secondary)
                    .lineLimit(1)
                Text(String(format: "%.1f W", item.watts))
                    .font(.system(size: 11.5, weight: .semibold).monospacedDigit())
                    .foregroundStyle(.primary)
            }
            .padding(.horizontal, 5)
            .padding(.vertical, 2)
            .background(
                RoundedRectangle(cornerRadius: 6, style: .continuous)
                    .fill(isSelected ? Color.primary.opacity(0.08) : Color.clear)
            )
            .contentShape(Rectangle())
        }
        .buttonStyle(.plain)
        .frame(width: isLeft ? 80 : 84, height: 30, alignment: isLeft ? .trailing : .leading)
        .position(
            x: isLeft ? (item.rect.minX - 43) : (item.rect.maxX + 45),
            y: item.labelY
        )
        .accessibilityLabel("\(item.title) \(String(format: "%.1f", item.watts)) 瓦，点击查看详情")
    }

    // MARK: - Inline Node Inspector (Zero Modals)
    @ViewBuilder
    private func nodeInspector(for node: SankeyNodeID) -> some View {
        VStack(alignment: .leading, spacing: 5) {
            if snapshot.platformMode == .legionHackintosh {
                legionNodeInspector(for: node)
            } else {
                switch node {
                case .adapter:
                    HStack(spacing: 6) {
                        Text(String(format: "实时输入 %.2fV × %.2fA = %.1fW", snapshot.adapterVoltageV, snapshot.adapterCurrentA, snapshot.adapterInputW))
                            .font(.system(size: 11.5, weight: .medium).monospacedDigit())
                            .lineLimit(1)
                        if snapshot.physicalCableAttached && snapshot.adapterRatedWatts > 0 {
                            let tag = snapshot.isThirdPartyAdapter
                                ? "第三方 PD"
                                : (snapshot.adapterName.isEmpty ? "原装电源" : snapshot.adapterName)
                            Text(tag)
                                .font(.system(size: 9.5, weight: .medium))
                                .foregroundStyle(.secondary)
                                .padding(.horizontal, 4)
                                .padding(.vertical, 1)
                                .background(
                                    RoundedRectangle(cornerRadius: 4, style: .continuous)
                                        .fill(Color.primary.opacity(0.06))
                                )
                                .lineLimit(1)
                        }
                        Spacer(minLength: 4)
                        if snapshot.adapterLossW > 0.05 {
                            Text(String(format: "损耗 %.2fW", snapshot.adapterLossW))
                                .font(.system(size: 10.5).monospacedDigit())
                                .foregroundStyle(.secondary)
                                .lineLimit(1)
                        }
                    }
                    if !snapshot.pdProfiles.isEmpty {
                        HStack(spacing: 4) {
                            Text("PD 档位")
                                .font(.system(size: 10.5))
                                .foregroundStyle(.secondary)
                            ForEach(snapshot.pdProfiles) { p in
                                Text(String(format: "%.0fV·%.0fW", p.voltageV, Double(p.maxWatts)))
                                    .font(.system(size: 10.5, weight: p.isSelected ? .semibold : .regular).monospacedDigit())
                                    .padding(.horizontal, 5)
                                    .padding(.vertical, 2)
                                    .background(
                                        RoundedRectangle(cornerRadius: 4, style: .continuous)
                                            .fill(p.isSelected ? Color.green.opacity(0.20) : Color.primary.opacity(0.06))
                                    )
                            }
                        }
                    }
                    if chargerPacerEnabled && snapshot.physicalCableAttached {
                        Text(adapterPacerSummary)
                            .font(.system(size: 10.5).monospacedDigit())
                            .foregroundStyle(chargerPacerState.isCooling ? .primary : .secondary)
                    }

                case .batterySource, .batteryCharge:
                    HStack {
                        Text(String(
                            format: "系统 %d%% · 硬件 %.1f%% · %.2fV · %+.2fA",
                            snapshot.uiPercent,
                            snapshot.hardwarePercent,
                            snapshot.batteryVoltageV,
                            snapshot.batteryCurrentA
                        ))
                        .font(.system(size: 11.5, weight: .medium).monospacedDigit())
                        Spacer()
                        Text(String(format: "%.1f°C", snapshot.batteryTempC))
                            .font(.system(size: 11.5).monospacedDigit())
                            .foregroundStyle(.secondary)
                    }
                    if snapshot.cellVoltagesMV.count >= 2 {
                        let cellsText = snapshot.cellVoltagesMV.map { String(format: "%.3fV", Double($0) / 1000.0) }.joined(separator: " / ")
                        let delta = snapshot.cellDeltaMV ?? 0
                        Text("电芯电压：\(cellsText)（压差 Δ\(delta)mV）")
                            .font(.system(size: 11).monospacedDigit())
                            .foregroundStyle(delta > 35 ? .orange : .secondary)
                    }

                case .chip:
                    let s = snapshot.soc
                    HStack(spacing: 8) {
                        metricChip(label: "CPU", watts: s.cpuTotalW, tint: .accentColor)
                        if s.cpuEfficiencyW > 0 || s.cpuPerformanceW > 0 {
                            Text(String(format: "P%.1f/E%.2f", s.cpuPerformanceW, s.cpuEfficiencyW))
                                .font(.system(size: 10).monospacedDigit())
                                .foregroundStyle(.secondary)
                        }
                        Spacer()
                        metricChip(label: "GPU", watts: s.gpuW, tint: .cyan)
                        metricChip(label: "DRAM", watts: s.dramW, tint: .secondary)
                        if s.aneW > 0.02 {
                            metricChip(label: "ANE", watts: s.aneW, tint: .green)
                        }
                    }

                case .display:
                    HStack {
                        Text(String(format: "内建屏幕与背光轨 (SMC PDBR)：%.2f W", snapshot.displayW))
                            .font(.system(size: 11.5, weight: .medium).monospacedDigit())
                        Spacer()
                    }

                case .otherSystem:
                    HStack(spacing: 12) {
                        Text(String(format: "整机负载 %.1fW", snapshot.systemLoadW))
                            .font(.system(size: 11.5, weight: .medium).monospacedDigit())
                        Text(String(format: "USB 外供 %.2fW", snapshot.usbExternalW))
                            .font(.system(size: 11).monospacedDigit())
                            .foregroundStyle(.secondary)
                        if snapshot.fanW > 0.02 {
                            Text(String(format: "风扇 %.2fW", snapshot.fanW))
                                .font(.system(size: 11).monospacedDigit())
                                .foregroundStyle(.secondary)
                        }
                        Spacer()
                        Text(String(format: "主板其余 %.1fW", graph.otherSystemW))
                            .font(.system(size: 11).monospacedDigit())
                            .foregroundStyle(.secondary)
                    }
                }
            }
        }
        .frame(maxWidth: .infinity, alignment: .leading)
    }

    @ViewBuilder
    private func legionNodeInspector(for node: SankeyNodeID) -> some View {
        let s = snapshot.soc
        let ec = snapshot.legion.ec
        switch node {
        case .adapter:
            Text(String(format: "插电态无墙插/背光功耗计，仅统计 RAPL + 充入电池（已测 %.1fW）", graph.adapterInW))
                .font(.system(size: 11).monospacedDigit())
                .foregroundStyle(.secondary)
        case .batterySource, .batteryCharge:
            HStack {
                Text(String(
                    format: "电量 %d%% · %.2fV · %+.2fA · 健康 %.1f%% (%d次)",
                    snapshot.uiPercent,
                    snapshot.batteryVoltageV,
                    snapshot.batteryCurrentA,
                    snapshot.healthPercent,
                    snapshot.cycleCount
                ))
                .font(.system(size: 11).monospacedDigit())
                Spacer()
                Text(String(format: "%.1f°C", snapshot.batteryTempC))
                    .font(.system(size: 11).monospacedDigit())
                    .foregroundStyle(.secondary)
            }
        case .chip:
            HStack(spacing: 8) {
                metricChip(label: "封装", watts: s.packageSMC_W, tint: .primary)
                metricChip(label: "核心", watts: s.cpuTotalW, tint: .accentColor)
                metricChip(label: "核显", watts: s.gpuW, tint: .cyan)
                Spacer()
                if let v = snapshot.cpuVcoreV {
                    Text(String(format: "Vcore %.2fV", v))
                        .font(.system(size: 10.5).monospacedDigit())
                        .foregroundStyle(.secondary)
                }
            }
            if let minT = snapshot.cpuCoreTempsC.min(), let maxT = snapshot.cpuCoreTempsC.max() {
                let pkgTxt = ec.pkgTempC.map { "EC 封装 \($0)°C · " } ?? ""
                let skinTxt = ec.skinTempC.map { " · SEN1 \($0)°C" } ?? ""
                Text(String(format: "%@%d 核 %.0f–%.0f°C%@", pkgTxt, snapshot.cpuCoreTempsC.count, minT, maxT, skinTxt))
                    .font(.system(size: 10.5).monospacedDigit())
                    .foregroundStyle(.secondary)
            }
        case .display:
            Text(String(format: "Intel 核显 RAPL (PCGC/PCPG)：%.2f W", s.gpuW))
                .font(.system(size: 11).monospacedDigit())
        case .otherSystem:
            if snapshot.isPartialACMetering {
                Text(String(format: "片上非核心 Uncore（PCPT − 核心 − 核显）：%.2f W", s.uncoreW))
                    .font(.system(size: 11).monospacedDigit())
                    .foregroundStyle(.secondary)
            } else {
                Text(String(format: "电池总放电 %.1fW − CPU 核心 %.1fW − 核显 %.1fW = 主板与屏幕 %.1fW",
                            graph.batteryDischargeW, graph.chipW, graph.displayW, graph.otherSystemW))
                    .font(.system(size: 11).monospacedDigit())
                    .foregroundStyle(.secondary)
            }
        }
    }

    private func legionDGPUFooter(_ gpu: LegionDGPUStatus) -> some View {
        HStack(spacing: 6) {
            Circle()
                .fill(gpu.isSuspendedRTD3 ? Color.secondary.opacity(0.45) : Color.green)
                .frame(width: 6, height: 6)
            Text(gpu.name)
                .font(.system(size: 10.5, weight: .medium))
                .foregroundStyle(.secondary)
                .lineLimit(1)
            Spacer()
            if gpu.isSuspendedRTD3 {
                Text("RTD3 D3cold · 0 W")
                    .font(.system(size: 10.5, design: .monospaced))
                    .foregroundStyle(.secondary)
            } else {
                Text(legionDGPUDetailText(gpu))
                    .font(.system(size: 10.5, design: .monospaced))
                    .foregroundStyle(.secondary)
                    .lineLimit(1)
            }
        }
    }

    private func legionDGPUDetailText(_ gpu: LegionDGPUStatus) -> String {
        var parts: [String] = [gpu.powerState.uppercased()]
        if !gpu.pState.isEmpty { parts.append(gpu.pState) }
        if let used = gpu.vramUsedMB, let tot = gpu.vramTotalMB {
            parts.append("\(used)/\(tot)MB")
        }
        if let t = gpu.tempC { parts.append("\(t)°C") }
        return parts.joined(separator: " · ")
    }

    private var adapterPacerSummary: String {
        if chargerPacerThirdPartyOnly && !snapshot.isThirdPartyAdapter {
            return "防降速：苹果原装头已跳过"
        }
        if chargerPacerState.isAdapterResting {
            let etaSuffix = chargerPacerState.estimatedSecondsToSwitch.map { " · 约 \($0)s 后切回插电" } ?? ""
            return "防降速：借电池降温中（积热 \(chargerPacerState.heatPercent)%）\(etaSuffix)"
        }
        let etaSuffix = chargerPacerState.estimatedSecondsToSwitch.map { eta in
            chargerPacerState.isCooling ? " · 约 \(eta)s 后继续充" : " · 约 \(eta)s 后停充散热"
        } ?? ""
        if chargerPacerState.isCooling {
            return "防降速：停充散热中（积热 \(chargerPacerState.heatPercent)%）\(etaSuffix)"
        }
        if chargerPacerState.isHeating {
            return "防降速：快充积热 \(chargerPacerState.heatPercent)%\(etaSuffix)"
        }
        return "防降速：充电头平稳（积热 \(chargerPacerState.heatPercent)%）"
    }

    private func metricChip(label: String, watts: Double, tint: Color) -> some View {
        HStack(spacing: 3) {
            Circle().fill(tint).frame(width: 5, height: 5)
            Text(label)
                .font(.system(size: 10.5))
                .foregroundStyle(.secondary)
            Text(String(format: "%.2fW", watts))
                .font(.system(size: 11, weight: .semibold).monospacedDigit())
        }
    }
}
