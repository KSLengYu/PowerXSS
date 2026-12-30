# AppleSmcGpio v4 补丁

用于扩展 `KSLengYu/win11-m1pro` 的 `Glass/drivers/AppleSmcGpio/`（`0.7.9.0`），增加 3 个白名单写功能：

- `APPLE_SMCGPIO_DIAG_SET_CHARGE_INHIBIT (9)`：`Size` 为 `0/1`，写 `CHTE`（4 字节 `00000000`/`01000000`）或回退成对写 `CH0B`/`CH0C`（1 字节 `00`/`02`）。
- `APPLE_SMCGPIO_DIAG_SET_ADAPTER_INHIBIT (10)`：`Size` 为 `0/1`，写 `CHIE`（1 字节 `00`/`08`）或回退 `CH0I`（1 字节 `00`/`01`）。
- `APPLE_SMCGPIO_DIAG_SET_MAGSAFE_LED (11)`：`Size` 为 `0..3`，写 `ACLC`（1 字节 `00` 自动 / `01` 灭 / `02` 绿 / `03` 橙）。

不开放任意 `WRITE_KEY`，写入前经 `GET_KEY_INFO` 校验键存在性与字节宽度。

## 应用补丁

在 `win11-m1pro` 根目录执行：

```bash
git apply /path/to/PowerXSS/windows/driver-patch/applesmcgpio-powerxss-v4.patch
```

之后按原有的 `Build-Arm64.ps1` 或 `build-macos.sh` 重新编译签名 `AppleSmcGpio.sys`。

## 测试

```bash
clang -O2 -Wall -Wextra -Werror powerxss_driver_core_test.c -o /tmp/pxss_drv_test && /tmp/pxss_drv_test
```
