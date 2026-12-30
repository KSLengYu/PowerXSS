<div align="center">
  <img width="160" height="160" src="./assets/icon.png" alt="PowerXSS">
</div>

<div align="center">
  <h1><b>PowerXSS</b></h1>
  <p><i>面向 Apple Silicon Mac（macOS 与裸机 Windows 11 ARM64）及 x86_64 黑苹果（VirtualSMC / 联想 YogaSMC）的电池限充与实时功率分流工具</i></p>

  [![Build](https://github.com/KSLengYu/PowerXSS/actions/workflows/build.yml/badge.svg?branch=main)](https://github.com/KSLengYu/PowerXSS/actions/workflows/build.yml)
  [![Release](https://img.shields.io/github/v/release/KSLengYu/PowerXSS?label=Releases)](https://github.com/KSLengYu/PowerXSS/releases/latest)
  [![License: Apache-2.0](https://img.shields.io/badge/License-Apache--2.0-blue.svg)](./LICENSE)
</div>

<p align="center">
  <a href="./README.md">English</a> | <b>简体中文</b>
</p>

仓库 `main` 分支按 `macos/` 和 `windows/` 目录区分。

<div align="center">
  <table>
    <tr>
      <td align="center">
        <picture>
          <source media="(prefers-color-scheme: dark)" srcset="./assets/preview-macos-dark.png">
          <img src="./assets/preview-macos.png" width="250" alt="PowerXSS macOS Apple Silicon">
        </picture><br />
        <sub><b>macOS</b>（Apple Silicon）</sub>
      </td>
      <td align="center">
        <picture>
          <source media="(prefers-color-scheme: dark)" srcset="./assets/preview-legion-dark.png">
          <img src="./assets/preview-legion.png" width="250" alt="PowerXSS macOS Hackintosh x86_64">
        </picture><br />
        <sub><b>macOS</b>（黑苹果 x86_64）</sub>
      </td>
      <td align="center">
        <picture>
          <source media="(prefers-color-scheme: dark)" srcset="./assets/preview-windows-dark.png">
          <img src="./assets/preview-windows.png" width="250" alt="PowerXSS Windows 11 ARM64">
        </picture><br />
        <sub><b>Windows 11 ARM64</b>（裸机）</sub>
      </td>
    </tr>
  </table>
</div>

## 下载安装包

| 安装包 | 适用平台 | 下载 |
| :---: | :--- | :---: |
| **PowerXSS-macOS-arm64.dmg** | Apple Silicon macOS（实测 macOS 26.6.2 Tahoe，旧版本未测） | [前往 Releases](https://github.com/KSLengYu/PowerXSS/releases/latest) / [直接下载](https://github.com/KSLengYu/PowerXSS/releases/latest/download/PowerXSS-macOS-arm64.dmg) |
| **PowerXSS-macOS-x86_64.dmg** | x86_64 黑苹果：`VirtualSMC` RAPL + 联想 `YogaSMC` `IdeaVPC`（实测 Legion Pro 5 16IAX10，macOS 26.7.3） | [前往 Releases](https://github.com/KSLengYu/PowerXSS/releases/latest) / [直接下载](https://github.com/KSLengYu/PowerXSS/releases/latest/download/PowerXSS-macOS-x86_64.dmg) |
| **PowerXSS-Windows-ARM64.exe** | 裸机 Windows 11 ARM64 on Apple Silicon（单文件免安装） | [前往 Releases](https://github.com/KSLengYu/PowerXSS/releases/latest) / [直接下载](https://github.com/KSLengYu/PowerXSS/releases/latest/download/PowerXSS-Windows-ARM64.exe) |

> [!NOTE]
> macOS 安装包为本地 ad-hoc 签名、未经 Apple 公证。拖进「应用程序」后若提示无法打开，在终端执行一次 `xattr -cr /Applications/PowerXSS.app`。

## 目录

- `macos/`：原生 SwiftUI 菜单栏应用，同时支持 `arm64` Apple Silicon（实测 macOS 26.6.2 Tahoe；`PowerUI.framework` 原生限充需 macOS 26.4+；附可选 `com.powerxss.helper` v2 SMC 守护进程）和 `x86_64` 黑苹果（免 root；`VirtualSMC` RAPL + 联想 `YogaSMC` `IdeaVPC`，实测 Legion Pro 5 16IAX10，macOS 26.7.3）。
- `windows/`：面向裸机 Windows 11 ARM64 on Apple Silicon 的 Avalonia `11.3.17` / `.NET 10` 系统托盘应用，直连 `KSLengYu/win11-m1pro` 的 `AppleSmcGpio 0.7.9.0+`，并附可选 v4 驱动补丁。

## J316s 实测结果（M1 Pro 16 寸）

### macOS

- 两列直连桑基图：电源和电池放电直接连向芯片（经 `IOReport` 拆出 `CPU` P/E 核、`GPU`、`DRAM`、`ANE`）、内建屏幕（`PDBR`）、主板其余负载和充入电池；点击节点展开 PD 握手档位或 3 串电芯压差。
- 双限充引擎：系统原生 `PowerUI.framework`（`80-100%`，5% 一档，免 root）和硬件 SMC（`20-100%`，1% 步进，经 `com.powerxss.helper` 写入白名单 `CHTE`/`CHIE`/`ACLC`）。
- 保护与自动化：航行模式回差（充到上限停止，掉到下限后再回充）、高于上限自动放电、合盖放电开关、高温停充与 3°C 降温迟滞、达上限前防休眠、按硬件真实电量（`BRSC` / Raw mAh）控制、5 步校准状态机、工作日定时计划以及 `powerxss://` URL 动作。
- 已通过 `build.sh`（`8.13s`，0 警告）和 `test.sh`（14 项 C 安全断言、Swift 逻辑测试、`com.powerxss.helper --probe` 返回 `OK v2 chgCap=ok adpCap=ok ledCap=ok`，6 项 `--self-test-live`）。

### macOS 黑苹果（x86_64）

- 通用 x86_64 黑苹果（`VirtualSMC` + `SMCProcessor` + `SMCBatteryManager`，免 root）：RAPL 功率分流（`PCPT`/`PCPC`/`PCPG` 与推导的 Uncore）、各核心温度、`Vcore`、兼容 mAh 单位的电量百分比（`BatteryData.StateOfCharge` / Raw mAh）、健康历史、高能耗进程与充电时防休眠。
- 联想黑苹果（`YogaSMC` / `IdeaVPC`，免 root）：电池养护模式（约 75-80% 硬件旁路）、快速充电（开启时自动关闭养护）、关机 USB 供电、Fn 键默认锁定。若检测到 `com.kslengyu.legion-conservation` 会自动联动偏好与 CLI，未安装时在唤醒 3 秒后自动补写养护状态。
- 拯救者可选扩展（未检测到驱动时自动隐藏）：`LYLegionECMode` 5 档切换（`debug.legionec.mode`，免 root）及 `PL1/PL2`、`SEN1`、`EPP` 显示；`LY-NullMoth` `NVRM` 只读 RTD3 状态条（`nvrm-pm` 为 `suspended` 时绝不调用 `nvgpu_stat`）。
- 实测机型 Lenovo Legion Pro 5 16IAX10（Core Ultra 7 255HX，macOS 26.7.3）：`PCPT=28.72W`、20 核温度、`IdeaVPC` 读写、`LegionECMode` 均衡 `70/125W`，`NVRM` 保持 `RTD3 suspended`。

### Windows 11 ARM64（裸机）

- 直连 `GUID_DEVINTERFACE_APPLE_SMC`（`7f3ea6f2-96a4-4c0f-b6a8-2a8a55e0be26`），`IOCTL 0x00480008`，`DIAG_VERSION = 3`（请求 24 字节，响应 80 字节），不需要额外安装后台服务。
- 只读探针返回 `SessionUp=True`，`Keys=2052`，读出 `CHTE/CHIE/ACLC/CHLS/CHLT`、`PSTR/PDTR/PHPC/PDBR`、`BCF0`（`B0RM=BE`）、电池遥测、温度及双风扇（`F0`/`F1`）。
- 支持调用现有 `FN 7`（`CHLS`）限充、航行模式回差、高温停充迟滞、5 步校准状态机、工作日定时计划、`powercfg` 电源模式切换、`HKCU` 开机自启、进程 CPU 增量列表和 `%LOCALAPPDATA%\PowerXSS\` 下的 JSONL 健康历史。
- 检测不到 `AppleSmcGpio` 时回退 `GUID_DEVICE_BATTERY` + `GetSystemPowerStatus`；非管理员打开失败时回退 `GENERIC_READ` 只读句柄。
- 已通过 `PowerXSS.Tests`（`38` 断言）和真机只读探针，ARM64 单文件 **PowerXSS.exe** 约 44 MiB。

## macOS 特权守护进程

`com.powerxss.helper` 为可选组件，仅在启用硬件 SMC 模式（`20-100%`）时使用。系统原生 `PowerUI.framework` 模式（`80-100%`）免 root、无需安装守护进程。

- 安装：在「控制」或「设置」页点击安装按钮，经系统管理员授权后写入 `/Library/PrivilegedHelperTools/com.powerxss.helper` 和 `/Library/LaunchDaemons/com.powerxss.helper.plist`。
- 卸载与复位：在「设置」页点击「重置并卸载特权组件」，或手动执行：

```bash
sudo /Library/PrivilegedHelperTools/com.powerxss.helper --reset-now
sudo launchctl bootout system /Library/LaunchDaemons/com.powerxss.helper.plist
sudo rm -f /Library/LaunchDaemons/com.powerxss.helper.plist /Library/PrivilegedHelperTools/com.powerxss.helper /var/run/com.powerxss.helper.sock
```

- 退出或异常时的行为：「退出时自动解除硬件限充锁定」在 macOS 端默认关闭（退出应用仍保留当前限充策略），在 Windows 端默认开启。开启后正常退出会将 `CHTE`/`CHIE`/`ACLC` 恢复为正常充电；若 helper 在停充状态意外崩溃，SMC 会保持最后一次写入的状态，执行 `--reset-now`、重启 App 或重启 Mac 即可恢复，不会永久锁死。

## 构建与测试

macOS：

```bash
cd macos
chmod +x build.sh test.sh
./build.sh                  # 本机架构
./build.sh --arch x86_64    # 在 Apple Silicon 上交叉编译黑苹果版本
./test.sh
open dist/PowerXSS.app
```

Windows 11 ARM64：

```powershell
dotnet run --project windows/tests/PowerXSS.Tests/PowerXSS.Tests.csproj -c Release
dotnet run --project windows/tests/PowerXSS.Tests/PowerXSS.Tests.csproj -c Release -- --live-probe
dotnet publish windows/src/PowerXSS.Windows/PowerXSS.Windows.csproj -c Release -r win-arm64 --self-contained true -p:PublishSingleFile=true -o dist/win-arm64
```

面向 `KSLengYu/win11-m1pro` 的可选驱动补丁（解锁 `J316s` Tahoe 固件上的 `CHTE`/`CHIE`/`ACLC` 写入）见 `windows/driver-patch/README.md`。

## 局限

- 真 Intel 白苹果的 `BCLM` 写入未实现；`x86_64` 控充仅面向联想 `YogaSMC`（`IdeaVPC` 养护模式约 75-80% 与快充，无 1% 任意上限与插电强制放电）。
- `x86_64` 黑苹果插电态无墙插总功率（`PSTR`）与背光瓦数（`PDBR`），桑基图仅展示已测 RAPL 与充入电池；拔电电池态按电池放电总瓦数减去 CPU 核心与 Intel 核显计算主板与屏幕其余负载。
- `x86_64` 版仅在 Lenovo Legion Pro 5 16IAX10（macOS 26.7.3）上实测，其他联想/Intel 黑苹果机型尚未上机验证。
- macOS 构建使用本地 ad-hoc 签名（`codesign --sign -`），未经 Apple 公证，拷贝到其他 Mac 时 Gatekeeper 会拦截隔离属性；如果你是自行构建或信任该程序，首次打开前执行 `xattr -cr /Applications/PowerXSS.app`。
- 目前仅在 macOS 26.6.2 (Tahoe) 实测，更早版本的 macOS 未上机验证；macOS 26.4 以下不支持原生 `PowerUI` 限充（SMC helper 限充与功率分流不依赖 `PowerUI`，但未在旧系统上机验证）。
- macOS 高能耗进程列表按 `proc_pid_rusage` 的 CPU 时间和唤醒次数估算，系统未公开单进程精确硬件瓦数。
- `windows/driver-patch/applesmcgpio-powerxss-v4.patch` 只在主机端跑了 C 规划器单测（`19` 断言），还没有编译进签名版 `AppleSmcGpio.sys` 或上机实测。
- 裸机 Windows 没有 `IOReport` 分项功率接口，芯片节点只显示 SMC `PHPC` 总值。
- `AppleSmcGpio 0.7.9.0` 下高于上限时由 `CHLS` 驱动放电；更细的 `CHTE`/`CHIE`/`ACLC` 控制需要合入 v4 补丁。
- 风扇转速控制仍留在 `AppleSmcGpio` / `smc-fan-ctl`，本工具只显示当前 RPM。

## 致谢

- [luyexuan0319/PowerSankey](https://github.com/luyexuan0319/PowerSankey)：实时功率桑基图布局灵感来源（未移植代码）。
- [KSLengYu/win11-m1pro](https://github.com/KSLengYu/win11-m1pro) 与 [aurora-silicon/Glass](https://github.com/aurora-silicon/Glass)：Windows `AppleSmcGpio` 驱动与 IOCTL ABI。
- [Asahi Linux macsmc](https://github.com/AsahiLinux/linux)：仅参考公开 SMC 键值文档与命名，未复制 GPL 代码。
- [acidanthera/VirtualSMC](https://github.com/acidanthera/VirtualSMC) 与 [zhen-zen/YogaSMC](https://github.com/zhen-zen/YogaSMC)：x86_64 RAPL 键值与 `IdeaVPC` 电源控制属性接口。
- [KSLengYu/LYLegionECMode](https://github.com/KSLengYu/LYLegionECMode) 与 [KSLengYu/LY-NullMoth](https://github.com/KSLengYu/LY-NullMoth)：Legion EC 模式 sysctl 与 `NVRM` RTD3 状态接口。

## 许可证

Apache-2.0，见 [LICENSE](LICENSE)。
