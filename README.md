<div align="center">
  <img width="160" height="160" src="./assets/icon.png" alt="PowerXSS">
</div>

<div align="center">
  <h1><b>PowerXSS</b></h1>
  <p><i>Battery charge-limit and live power-flow utility for Apple Silicon Macs (macOS &amp; bare-metal Windows 11 ARM64) and x86_64 Hackintosh (VirtualSMC / Lenovo YogaSMC)</i></p>

  [![Build](https://github.com/KSLengYu/PowerXSS/actions/workflows/build.yml/badge.svg?branch=main)](https://github.com/KSLengYu/PowerXSS/actions/workflows/build.yml)
  [![Release](https://img.shields.io/github/v/release/KSLengYu/PowerXSS?label=Releases)](https://github.com/KSLengYu/PowerXSS/releases/latest)
  [![License: Apache-2.0](https://img.shields.io/badge/License-Apache--2.0-blue.svg)](./LICENSE)
</div>

<p align="center">
  <b>English</b> | <a href="./README.zh-CN.md">简体中文</a>
</p>

PowerXSS is split into `macos/` and `windows/` directories on `main`.

<div align="center">
  <table>
    <tr>
      <td align="center">
        <picture>
          <source media="(prefers-color-scheme: dark)" srcset="./assets/preview-macos-dark.png">
          <img src="./assets/preview-macos.png" width="250" alt="PowerXSS macOS Apple Silicon">
        </picture><br />
        <sub><b>macOS</b> (Apple Silicon)</sub>
      </td>
      <td align="center">
        <picture>
          <source media="(prefers-color-scheme: dark)" srcset="./assets/preview-legion-dark.png">
          <img src="./assets/preview-legion.png" width="250" alt="PowerXSS macOS Hackintosh x86_64">
        </picture><br />
        <sub><b>macOS</b> (Hackintosh x86_64)</sub>
      </td>
      <td align="center">
        <picture>
          <source media="(prefers-color-scheme: dark)" srcset="./assets/preview-windows-dark.png">
          <img src="./assets/preview-windows.png" width="250" alt="PowerXSS Windows 11 ARM64">
        </picture><br />
        <sub><b>Windows 11 ARM64</b> (bare metal)</sub>
      </td>
    </tr>
  </table>
</div>

## Download

| Package | Target | Download |
| :---: | :--- | :---: |
| **PowerXSS-macOS-arm64.dmg** | Apple Silicon macOS (tested on macOS 26.6.2 Tahoe; older versions untested) | [Releases](https://github.com/KSLengYu/PowerXSS/releases/latest) / [Direct Download](https://github.com/KSLengYu/PowerXSS/releases/latest/download/PowerXSS-macOS-arm64.dmg) |
| **PowerXSS-macOS-x86_64.dmg** | x86_64 Hackintosh: VirtualSMC RAPL + Lenovo YogaSMC `IdeaVPC` (tested on Legion Pro 5 16IAX10, macOS 26.7.3) | [Releases](https://github.com/KSLengYu/PowerXSS/releases/latest) / [Direct Download](https://github.com/KSLengYu/PowerXSS/releases/latest/download/PowerXSS-macOS-x86_64.dmg) |
| **PowerXSS-Windows-ARM64.exe** | Bare-metal Windows 11 ARM64 on Apple Silicon (single-file) | [Releases](https://github.com/KSLengYu/PowerXSS/releases/latest) / [Direct Download](https://github.com/KSLengYu/PowerXSS/releases/latest/download/PowerXSS-Windows-ARM64.exe) |

> [!NOTE]
> macOS builds are ad-hoc signed and not notarized. After dragging `PowerXSS.app` to `/Applications`, run `xattr -cr /Applications/PowerXSS.app` once if Gatekeeper blocks first launch.

## Directories

- `macos/`: native SwiftUI menu bar app supporting both `arm64` Apple Silicon (tested on macOS 26.6.2 Tahoe; native `PowerUI.framework` limit requires macOS 26.4+; optional `com.powerxss.helper` v2 SMC daemon) and `x86_64` Hackintosh (zero root; `VirtualSMC` RAPL + Lenovo `YogaSMC` `IdeaVPC`, tested on Legion Pro 5 16IAX10, macOS 26.7.3).
- `windows/`: Avalonia `11.3.17` / `.NET 10` system tray app for bare-metal Windows 11 ARM64 on Apple Silicon, talking directly to `AppleSmcGpio 0.7.9.0+` from `KSLengYu/win11-m1pro`, plus an optional v4 driver patch.

## What works on J316s (M1 Pro 16-inch)

### macOS

- Two-column direct Sankey flow: adapter and battery discharge directly to SoC (`CPU` P/E clusters, `GPU`, `DRAM`, `ANE` via `IOReport`), built-in display (`PDBR`), board/other, and battery charge. Click nodes for PD profiles or 3-cell voltage delta.
- Dual charge-limit engines: native `PowerUI.framework` (`80-100%`, 5% steps, no root) and hardware SMC (`20-100%`, 1% step via `com.powerxss.helper` writing allowlisted `CHTE`/`CHIE`/`ACLC`).
- Protection and automation: sailing mode hysteresis (charge to the limit, then let it drift down before recharging), auto-discharge above limit, clamshell discharge toggle, thermal pause/resume hysteresis (3°C), prevent-sleep until limit, raw hardware percentage mode (`BRSC` / raw mAh), 5-stage calibration FSM, weekday schedules, and `powerxss://` URL actions.
- Verified with `build.sh` (`8.13s`, 0 warnings) and `test.sh` (14 C safety assertions, Swift logic tests, `com.powerxss.helper --probe` returning `OK v2 chgCap=ok adpCap=ok ledCap=ok`, and 6 `--self-test-live` checks).

### macOS Hackintosh (x86_64)

- Generic x86_64 Hackintosh (`VirtualSMC` + `SMCProcessor` + `SMCBatteryManager`, zero root): RAPL power flow (`PCPT`/`PCPC`/`PCPG` and derived Uncore), per-core temps, `Vcore`, normalized battery percentage (`BatteryData.StateOfCharge` / raw mAh), health history, top energy processes, and prevent-sleep while charging.
- Lenovo Hackintosh (`YogaSMC` / `IdeaVPC`, zero root): Conservation Mode (~75-80% hardware bypass), Rapid Charge (turns Conservation Mode off automatically), Always-On USB, and Fn Lock. Automatically coordinates with `com.kslengyu.legion-conservation` when installed, or re-applies Conservation Mode 3s after wake when absent.
- Optional Legion extensions (hidden automatically when absent): `LYLegionECMode` 5-mode switching (`debug.legionec.mode`, zero root) showing live `PL1/PL2`, `SEN1` skin temp, and `EPP`, plus `LY-NullMoth` `NVRM` read-only RTD3 status (never calls `nvgpu_stat` while `nvrm-pm` is `suspended`).
- Verified on Lenovo Legion Pro 5 16IAX10 (Core Ultra 7 255HX, macOS 26.7.3): `PCPT=28.72W`, 20 core temps, `IdeaVPC` flags read/write, `LegionECMode` balanced `70/125W`, and `NVRM` kept in `RTD3 suspended`.

### Windows 11 ARM64 (bare metal)

- Connects directly to `GUID_DEVINTERFACE_APPLE_SMC` (`7f3ea6f2-96a4-4c0f-b6a8-2a8a55e0be26`) via `IOCTL 0x00480008`, `DIAG_VERSION = 3` (24-byte input, 80-byte output), no separate background service needed.
- Live read-only probe reported `SessionUp=True`, `Keys=2052`, `CHTE/CHIE/ACLC/CHLS/CHLT`, `PSTR/PDTR/PHPC/PDBR`, `BCF0` (`B0RM=BE`), battery telemetry, temps, and both fans (`F0`, `F1`).
- Charge limit via existing `FN 7` (`CHLS`), sailing mode hysteresis, thermal pause/resume hysteresis, 5-stage calibration FSM, weekday schedules, `powercfg` scheme switcher, `HKCU` launch-at-login, process CPU-delta list, and JSONL health history under `%LOCALAPPDATA%\PowerXSS\`.
- Falls back to `GUID_DEVICE_BATTERY` + `GetSystemPowerStatus` when `AppleSmcGpio` is absent, and falls back to `GENERIC_READ` if non-elevated.
- Verified with `PowerXSS.Tests` (`38` assertions), live read-only probe, and single-file ARM64 publish (~44 MiB **PowerXSS.exe**).

## macOS privileged helper

`com.powerxss.helper` is optional and only needed for hardware SMC mode (`20-100%`). Native `PowerUI.framework` mode (`80-100%`) runs without root or any daemon.

- Install: click the install button in the Control or Settings tab. It installs `/Library/PrivilegedHelperTools/com.powerxss.helper` and `/Library/LaunchDaemons/com.powerxss.helper.plist` via macOS administrator prompt.
- Uninstall and reset: click the reset-and-uninstall button in Settings, or run:

```bash
sudo /Library/PrivilegedHelperTools/com.powerxss.helper --reset-now
sudo launchctl bootout system /Library/LaunchDaemons/com.powerxss.helper.plist
sudo rm -f /Library/LaunchDaemons/com.powerxss.helper.plist /Library/PrivilegedHelperTools/com.powerxss.helper /var/run/com.powerxss.helper.sock
```

- What happens if it quits or crashes: `Release on quit` defaults to `false` on macOS (so closing the app keeps your active limit) and `true` on Windows (restoring normal charging on exit). When enabled on macOS, exiting the app writes normal-charging defaults back to `CHTE`/`CHIE`/`ACLC`. If the helper crashes while charging is inhibited, the SMC keeps the last written state until you run `--reset-now`, restart the app, or reboot the Mac.

## Build and test

macOS:

```bash
cd macos
chmod +x build.sh test.sh
./build.sh                  # native host arch
./build.sh --arch x86_64    # cross-build Hackintosh app on Apple Silicon
./test.sh
open dist/PowerXSS.app
```

Windows 11 ARM64:

```powershell
dotnet run --project windows/tests/PowerXSS.Tests/PowerXSS.Tests.csproj -c Release
dotnet run --project windows/tests/PowerXSS.Tests/PowerXSS.Tests.csproj -c Release -- --live-probe
dotnet publish windows/src/PowerXSS.Windows/PowerXSS.Windows.csproj -c Release -r win-arm64 --self-contained true -p:PublishSingleFile=true -o dist/win-arm64
```

Optional driver patch for `KSLengYu/win11-m1pro` (`CHTE`/`CHIE`/`ACLC` writes on `J316s` Tahoe firmware): see `windows/driver-patch/README.md`.

## Limitations

- Real Intel Mac `BCLM` charge control is not implemented; `x86_64` charge control targets Lenovo `YogaSMC` (`IdeaVPC` Conservation Mode ~75-80% and Rapid Charge, without arbitrary 1% limit or force-discharge).
- On `x86_64` Hackintosh, wall input (`PSTR`) and backlight watts (`PDBR`) are unavailable on AC, so AC Sankey shows measured RAPL plus battery charge only; DC battery mode computes board/display remainder from battery discharge minus CPU cores and Intel iGPU.
- `x86_64` Hackintosh build has been hardware-tested on Lenovo Legion Pro 5 16IAX10 (macOS 26.7.3) only; other Lenovo/Intel Hackintoshes have not been tested on hardware yet.
- macOS builds are ad-hoc signed (`codesign --sign -`) and not notarized by Apple, so Gatekeeper blocks quarantined copies transferred from another Mac. If you built the app yourself or trust the binary, clear the quarantine attribute before first launch with `xattr -cr /Applications/PowerXSS.app`.
- Tested on macOS 26.6.2 (Tahoe) only; older macOS versions are untested. On macOS < 26.4, the native `PowerUI` limit is unavailable (the SMC helper limit and power-flow view do not rely on `PowerUI`, though they have not been verified on older macOS releases).
- macOS per-process energy ranking estimates from `proc_pid_rusage` CPU time and wakeups; macOS does not expose exact per-process hardware watts.
- `windows/driver-patch/applesmcgpio-powerxss-v4.patch` passed host C planner checks (`19` assertions) and has not been compiled into a signed `AppleSmcGpio.sys` or tested on hardware yet.
- Bare-metal Windows has no `IOReport` breakdown for P/E/GPU/DRAM/ANE watts, so the chip node shows SMC `PHPC` only.
- On stock `AppleSmcGpio 0.7.9.0`, `CHLS` drives discharge above limit; finer `CHTE`/`CHIE`/`ACLC` control requires the v4 driver patch.
- Fan speed control stays in `AppleSmcGpio` / `smc-fan-ctl`; PowerXSS only displays live RPM.

## Credits

- [luyexuan0319/PowerSankey](https://github.com/luyexuan0319/PowerSankey): UI inspiration for the live power Sankey layout (no code ported).
- [KSLengYu/win11-m1pro](https://github.com/KSLengYu/win11-m1pro) and [aurora-silicon/Glass](https://github.com/aurora-silicon/Glass): Windows `AppleSmcGpio` driver and IOCTL ABI.
- [Asahi Linux macsmc](https://github.com/AsahiLinux/linux): public SMC key documentation and naming reference only (no GPL code copied).
- [acidanthera/VirtualSMC](https://github.com/acidanthera/VirtualSMC) and [zhen-zen/YogaSMC](https://github.com/zhen-zen/YogaSMC): x86_64 RAPL keys and `IdeaVPC` battery/power property interface.
- [KSLengYu/LYLegionECMode](https://github.com/KSLengYu/LYLegionECMode) and [KSLengYu/LY-NullMoth](https://github.com/KSLengYu/LY-NullMoth): Legion EC mode sysctl and `NVRM` RTD3 status interface.

## License

Apache-2.0. See [LICENSE](LICENSE).
