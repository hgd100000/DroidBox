# 卓盒 (DroidBox)

一款轻量、免安装、Windows 原生风格的便携式 Android 刷机与 ADB 管理工具（C# + WPF / `.NET 10`）。

> **作者**：蓬莱ニート ([@hgd100000](https://github.com/hgd100000))  
> **当前版本**：`v0.7.6`（Windows x64 便携版）  
> **开源协议**：[GNU General Public License v3.0 (GPL-3.0)](LICENSE)

---

## 核心声明

> **官方版本免费声明**：作者发布的官方版本完全免费，严禁任何形式的冒名倒卖、付费代发或捆绑广告分发。如你通过付费渠道购得本软件，请立即退款并举报。

> **免责声明**：刷机、解锁 Bootloader、EDL (9008)、调整分区及 Root 操作均存在变砖、失去保修或数据永久丢失的风险。本工具仅作为 `adb` / `fastboot` 及用户自备外置工具的图形化辅助封装，操作前请务必自行核对机型与镜像并备份重要数据。因使用本工具导致的任何设备损坏或数据丢失，作者不承担任何责任。

---

## 主要功能

- **多模式设备概览**：自动识别 ADB（有线 / 无线 / Sideload）/ Bootloader / Fastbootd，支持 `offline` / `unauthorized` 状态提示、Android 11+ 无线 ADB 配对弹窗、多设备切换与快捷重启（系统 / Bootloader / Fastbootd / Recovery / EDL）。
- **Fastboot 全架构自适应线刷**：
  - 自动适配 **物理 A-only / 动态 A-only / 物理 A/B / 动态 A/B / VAB (Virtual A/B)**。
  - 支持直接选择 OTA `.zip`（含 `payload.bin`、老式 `.img` 及 `.new.dat[.br]` 完整包）自动解包，并在解包时写入 `hashes.json`，支持**刷前 SHA-256 校验**（默认开启，自动跳过自定义替换镜像）。
  - 内置 **欧加真 (OPPO / OnePlus / realme)** 安全刷入顺序、XBL 防砖确认与 **COW / VAB 快照清理**。
  - **严格分区保护**：始终跳过 `persist` / 射频串号 / 解锁状态 / `reserve1~5` 等核心分区；保数据模式下另跳过 `userdata` / `metadata` / `cache` / `dataext`。
  - 精简复选框 + 快速悬停说明（关闭 AVB 校验、清除数据、刷前校验哈希、完成后自动重启）。
- **EDL (9008) 外置 QPST 支持**：
  - **不内置任何闭源工具或 Loader**；用户自行将 `QSaharaServer.exe` 与 `fh_loader.exe`（或 `QPST\bin\`）放入 `CustomEdlTools\qpst\` 即可启用。
  - **严格完整路径校验**（仅限 EDL 页生效），拦截中文、空格与特殊字符。
  - 支持 **Flat Build 整包线刷**（自动识别 `rawprogram_unsparse<N>.xml`、**默认保留数据临时 XML 过滤**、本地完整性预检、Firehose 会话状态跟踪与实时进度百分比）与 **GPT 分区管理**（读 GPT、备份 / 写入 / 擦除、保护分区提醒）。
- **ROM 解包与实用工具**：
  - 多线程并行解包、分区搜索与状态筛选（已解包 / 未解包 / 未完成）。
  - **ADB Sideload 卡刷**（作为危险操作锁定界面防误触）。
  - **ARB 防回滚检测**：零拷贝流式读取 Stored ZIP 内 `payload.bin`，检测高通 **MBNv6 / MBNv7** 与 `AVB0 rollback_index`（仅供参考）。
- **分区管理**：Bootloader / Fastbootd 自动加载物理与动态分区；ADB + Root (`su`) 支持读取精确分区大小与导出 `.img`；支持搜索、类型筛选（物理 / 动态 / COW）、快照清理与动态分区扩缩容。
- **Bootloader 解锁 & Boot / Init_boot 免 Root 自动修补**：
  - 借用已连接 `arm64` 手机的 `/data/local/tmp/` **免 Root 静默执行** APK 原生修补（支持 **Magisk / KernelSU / APatch**），自动拉回电脑并清理残留；
  - 修补后自动按 `su → 标准 adb install（20s 超时）→ 推 Download 拉起文件管理` 顺序安装管理器 APK，并支持刷前自动判断模式重启至 Bootloader。
- **应用管理 (ADB)**：用户 / 系统双页、异步加载真实中文应用名与图标、搜索与状态筛选、统一 **Root (`su`) 模式**（安装 / 卸载系统应用 / 卸载更新 / 冻结 / 解冻 / 重装均优先 `su` 并自动回退）、**导出 APK（支持 split APK）**、核心系统包高危卸载警告。
- **文件管理 (ADB)**：拖入推送 / 右键导出（含实时 `[ XX%]` 进度条与项数/大小日志）、右键计算目录大小、POSIX 单引号路径转义（兼容空格/特殊字符）、Root (`su`) 模式、`chmod` 九宫格权限编辑、常用快捷键与鼠标侧键。
- **原生交互终端与安全体验**：基于 Windows `ConPTY` + `cmd.exe`（免 `.\` 前缀、支持中文 IME、Tab 补全），危险操作期间自动转为只读实时日志；**启动只读驱动异常检测**（红字提示）；控制台支持「**导出日志**」、分级着色（1500 行上限）；危险操作「连续点击 3 次终止（3 秒重置）」；记忆窗口大小、控制台高度与列宽。

---

## 下载与使用

前往 [Releases](https://github.com/hgd100000/DroidBox/releases) 选择以下任一压缩包解压至无特殊符号目录后双击 `DroidBox.exe` 即可（系统要求：Windows 10 1809+ / Windows 11 x64）：

- **`DroidBox-vX.Y.Z-portable.zip`**（轻量版，约 9 MB）：需系统已安装 **.NET 10 Desktop Runtime (x64)**。
- **`DroidBox-vX.Y.Z-win-x64-standalone.zip`**（完整版，约 80 MB）：内置 `.NET 10` 便携运行时，启动器默认优先调用系统运行时，缺失时自动回退内置运行时（支持 `--portable-runtime` 强制使用内置）。

```text
DroidBox/
├── DroidBox.exe / ...
├── PlatformTools/          # 内置官方 Google platform-tools
├── CustomPlatformTools/    # 可选：第三方 adb/fastboot 工具链
├── CustomEdlTools/qpst/    # 可选：用户自备 QSaharaServer.exe + fh_loader.exe
├── data/                   # 便携配置文件（config.json）
└── image/                  # ROM 解包与临时目录
```

---

## 源码结构与自行构建

```text
DroidBox/
├── DroidBox.Core/          # 核心业务库（零 UI 依赖）
│   ├── CommandRunner.cs          # 统一命令执行器（Pipe / Streaming / su stdin）
│   ├── ConPtySession.cs          # Windows 原生 ConPTY 交互终端
│   ├── VtBuffer.cs               # VT100/ANSI 二维屏幕缓冲
│   ├── DeviceService.cs          # 设备探测、Sideload/offline/unauthorized、无线 ADB 与重启
│   ├── DriverCheckService.cs     # 启动只读 Windows PnP 驱动异常检测
│   ├── FastbootFlashService.cs   # 5 种分区架构自适应线刷引擎 + COW 清理
│   ├── EdlService.cs             # 外置 QPST 探测、严格路径校验、Flat Build 保数据与 GPT 解析
│   ├── PartitionCatalog.cs       # 分区分类、始终保护与保数据跳过集合
│   ├── PayloadReader.cs          # 零依赖 CrAU payload.bin、Stored ZIP 流式解析与 hashes.json
│   ├── LegacyZipExtractor.cs     # 老式 .img / .new.dat[.br] ZIP 还原
│   ├── ArbDetectorService.cs     # ELF32/ELF64 MBNv6/v7 硬件 ARB 与 AVB0 解析
│   ├── BootPatchService.cs       # 免 Root 借用手机执行 Magisk / KernelSU / APatch 修补
│   ├── AdbAppsService.cs         # 应用管理、helper dex 元数据、Root/ColorOS 安装与 APK 导出
│   ├── AdbFilesService.cs        # 文件管理（su / ShellQuote / 软链规范化 / chmod）
│   └── AppConfig.cs / AppPaths.cs / TempCleaner.cs / UnlockService.cs
├── DroidBox/               # WPF 原生 Windows 风格界面
├── Launcher/               # 完整版轻量启动器（.NET Framework 4.x csc 编译，优先系统运行时）
├── helper/                 # 轻量辅助 dex 源码（DroidBoxHelper.java）
├── build-portable.ps1      # 便携构建脚本
├── build-release.ps1       # 一键双包发布脚本（portable + standalone + SHA256）
├── LICENSE                 # GNU General Public License v3.0
└── NuGet.Config            # NuGet 配置
```

### 构建步骤
1. 安装 `.NET 10 SDK`（Windows x64）。
2. 构建主程序：
   ```powershell
   powershell -ExecutionPolicy Bypass -File .\build-portable.ps1 -SkipDesktopCopy
   ```
3. 一键打包双版本 Release（需要本地 `PlatformTools\` 与 `.NET 10 Desktop Runtime`）：
   ```powershell
   powershell -ExecutionPolicy Bypass -File .\build-release.ps1 -PlatformToolsDir "<path-to-platform-tools>"
   ```

---

## 关于开发

本项目由 **蓬莱ニート ([@hgd100000](https://github.com/hgd100000))** 主导策划、真机测试与功能验收，并借助 **Google Gemini** 辅助完成代码实现与文档整理。

工具持续按实际玩机需求打磨，如遇到问题或有功能建议，欢迎在 Issues / Pull Requests 中反馈。

---

## 开源协议

本项目基于 **[GNU General Public License v3.0 (GPL-3.0)](LICENSE)** 协议开源。  
任何基于本项目的修改与再分发均须同样采用 GPL-3.0 协议并保留原作者版权声明。
