# 图标说明
- 母题：2 列桑基能量分流（浅银陶瓷 App 图标，候选 #2）；菜单栏为纯文字读数，不显示 Tray 图标
- App 母版：`brand/icon-1024.png` -> `brand/AppIcon.icns` -> `PowerXSS.app/Contents/Resources/AppIcon.icns`
- Tray 母版：`brand/tray.svg`（存档备用，当前未打包至 `Contents/Resources/`）
- 规则：菜单栏仅显示文字读数（`image = nil`, `imagePosition = .noImage`）；App 按 Apple macOS 模板留边距（1024 画布内 824×824 主体居中，四角透明）
- 菜单栏代码位置：`Sources/PowerXSS/Views/StatusBarIconRenderer.swift`
- 打包配置：`build.sh`（复制 `AppIcon.icns` 至 `Contents/Resources/`）+ `Info.plist`（`CFBundleIconFile = AppIcon`）
- 导出命令：
  ```bash
  ICONSET="$(mktemp -d)/AppIcon.iconset"
  mkdir -p "$ICONSET"
  for s in 16 32 128 256 512; do
    sips -z "$s" "$s" brand/icon-1024.png --out "$ICONSET/icon_${s}x${s}.png"
    sips -z "$((s*2))" "$((s*2))" brand/icon-1024.png --out "$ICONSET/icon_${s}x${s}@2x.png"
  done
  iconutil -c icns "$ICONSET" -o brand/AppIcon.icns
  rm -rf "$(dirname "$ICONSET")"
  ```
- 版本：2026-12-25（#2 `02-sankey-flow`）
