# PowerXSS

给 Apple Silicon MacBook 用的菜单栏电池限充与实时功率桑基图工具，把充电控制和硬件级功率分流放在同一个面板里。

## 功能

- 实时功率桑基图：两列直连布局，左侧外接电源与电池放电直接分流到芯片（CPU P/E 核、GPU、DRAM、ANE）、内建屏幕（SMC `PDBR`）、电池充入和主板其余负载；点击任一节点展开 USB-C PD 握手档位或 3 串电芯压差。
- 双限充引擎：
  - 系统原生模式（80%–100%，5% 一档）：调用 macOS 26.4+ `PowerUI.framework`，免 root、免装后台服务，直接与系统设置同步。
  - 硬件 SMC 模式（20%–100%，1% 步进）：通过独立 `LaunchDaemon` 写入白名单寄存器（`CHTE` / `CH0B+CH0C` 停充、`CHIE` / `CH0I` 插电放电、`ACLC` 控制 MagSafe 3 指示灯）。
- 电池保护策略：航行模式回差（充到上限停止，掉到下限后再回充）、高于上限插电自动放电、合盖外接屏放电开关、高温自动暂停充电（带 3°C 降温迟滞恢复）、达上限前阻止休眠、按硬件真实电量（`BRSC` / Raw mAh）控制。
- 自动化与校准：5 步自动电量计校准状态机、按星期和时间的定时计划、`powerxss://` 快捷指令 URL 动作、菜单栏一键切换低电量 / 自动 / 高性能模式。
- 健康与进程：SQLite 记录循环次数与满充容量趋势，按需采样当前高能耗进程并支持一键退出。
- 低后台开销：面板展开时 1 秒采样，收起后降为 6 秒轮询并暂停 `IOReport` 与动画。

## 编译与运行

环境要求：Apple Silicon Mac、macOS 14.0 及以上（实测 macOS 26.6.2 Tahoe；`PowerUI` 原生限充需 macOS 26.4+）、Xcode Command Line Tools（Swift 6.0+）。

```bash
chmod +x build.sh test.sh
./build.sh
./test.sh
open dist/PowerXSS.app
```

日常使用建议把 **dist/PowerXSS.app** 拖进 `/Applications`。终端查看当前硬件分流快照可运行：

```bash
./dist/PowerXSS.app/Contents/MacOS/PowerXSS --status
```

## 卸载特权组件

如果启用过硬件 SMC 模式，卸载 App 前在「设置 → 底层驱动通道诊断」点击「重置并卸载特权组件」，或手动执行：

```bash
sudo /Library/PrivilegedHelperTools/com.powerxss.helper --reset-now
sudo launchctl bootout system /Library/LaunchDaemons/com.powerxss.helper.plist
sudo rm -f /Library/LaunchDaemons/com.powerxss.helper.plist /Library/PrivilegedHelperTools/com.powerxss.helper /var/run/com.powerxss.helper.sock
```

## 已知局限

- `arm64` 面向 Apple Silicon Mac，`x86_64` 支持联想黑苹果（`VirtualSMC`/`IdeaVPC` 免 root）和 Intel 白苹果（经 Helper `v3` 使用 `BCLM`/`CH0B`+`CH0C`/`CH0I`/`CH0J`）。Intel 白苹果路径尚未在真机上验证。
- 在 macOS 27 部分新款机型固件上，如果苹果给 `CHTE` 加了私有 entitlement 门禁，硬件停充通道在诊断栏会显示 `gated`，此时可切回「系统原生」模式或依靠 `CHIE` 放电通道。
- 「高能耗进程」列表基于 `proc_pid_rusage` 的 CPU 时间和唤醒次数估算，macOS 未公开单进程精确硬件瓦数接口。
- 构建脚本使用本地 ad-hoc 签名（`codesign --sign -`），未经 Apple 公证，拷贝到其他 Mac 会被 Gatekeeper 拦截；确认来源可信或自行构建后，首次打开执行 `xattr -cr /Applications/PowerXSS.app`。

## License

Apache-2.0
