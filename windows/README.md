# PowerXSS Windows

裸机 Windows 11 ARM64 on Apple Silicon 托盘端，针对 `KSLengYu/win11-m1pro` 的 `AppleSmcGpio 0.7.9.0+`。

## 目录

- `src/PowerXSS.Core/`：数据模型、两列直连桑基守恒构建器、滞回/温控/校准/定时引擎、`GlassAppleSmcBackend`、`Win32BatteryBackend`、JSONL 存储。
- `src/PowerXSS.Windows/`：Avalonia `11.3.17` / `.NET 10` 托盘应用与 404px 浮窗。
- `tests/PowerXSS.Tests/`：38 项逻辑与协议 ABI 测试，以及 `--live-probe` 只读硬件探针。
- `driver-patch/`：可选的 `AppleSmcGpio` v4 白名单补丁（`CHTE`/`CHIE`/`ACLC`）与主机 C 单测。

## 构建与测试

```bash
./test.sh
./build-win-arm64.sh
```

Windows 下直接跑：

```powershell
dotnet run --project tests/PowerXSS.Tests/PowerXSS.Tests.csproj -c Release
dotnet run --project tests/PowerXSS.Tests/PowerXSS.Tests.csproj -c Release -- --live-probe
dotnet publish src/PowerXSS.Windows/PowerXSS.Windows.csproj -c Release -r win-arm64 --self-contained true -p:PublishSingleFile=true -o dist/win-arm64
```

## 局限

- 驱动补丁尚未合入 `win11-m1pro` 主干或做签名上机测试。
- 裸机 Windows 无 CPU P/E/GPU/DRAM/ANE 分项功率接口，芯片节点显示 `PHPC` 总值。
- 配置文件与健康记录位于 `%LOCALAPPDATA%\PowerXSS\`。
