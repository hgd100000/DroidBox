# 卓盒 (DroidBox)

一款轻量、免安装、Windows 原生风格的便携式 Android 刷机与 ADB 管理工具。

> **作者**：蓬莱ニート ([@hgd100000](https://github.com/hgd100000))  
> **当前版本**：`v0.5.6`（Windows x64 便携版）

---

## 核心声明

> **防倒卖声明**：本软件完全免费，严禁任何形式的倒卖、付费代发或捆绑分发。如你通过付费渠道购得本软件，请立即退款并举报。

> **免责声明**：刷机、解锁 Bootloader、调整分区及 Root 操作均存在变砖、失去保修或数据永久丢失的风险。本工具仅作为 `adb` / `fastboot` 命令的图形化辅助封装，操作前请务必自行核对机型与镜像并备份重要数据。因使用本工具导致的任何设备损坏或数据丢失，作者不承担任何责任。

---

## 主要功能

- **多模式设备概览**：自动识别 ADB（有线 / 无线）/ Bootloader / Fastbootd，支持多设备切换与快捷重启（系统 / Bootloader / Fastbootd / Recovery / EDL）。
- **全架构自适应线刷**：
  - 自动适配 **物理 A-only / 动态 A-only / 物理 A/B / 动态 A/B / VAB (Virtual A/B)**。
  - 支持直接选择 OTA `.zip`（含 `payload.bin`、老式 `.img` 及 `.new.dat[.br]` 完整包）自动解包。
  - 内置 **欧加真 (OPPO / OnePlus / realme)** 安全刷入顺序与 XBL 内存版本防砖确认。
  - **严格分区保护**：始终跳过 `persist` / 射频串号 / 解锁状态 / `reserve1~5` 等核心分区；保数据模式下另跳过 `userdata` / `metadata` / `cache`。
  - 支持自定义替换任意分区镜像、选择目标槽位、关闭 `vbmeta` AVB 校验、刷完自动重启。
- **ROM 解包与 ARB 防回滚检测**：
  - 多线程并行解包，支持断点/未完成标记与重新解包确认。
  - 零拷贝流式读取 Stored ZIP 内 `payload.bin`，解析高通 **MBNv6 / MBNv7** 真实硬件 ARB 版本与 `AVB0 rollback_index`。
- **分区管理**：Bootloader / Fastbootd 自动加载物理与动态分区；ADB + Root (`su`) 支持读取精确分区大小与导出 `.img`；内置 COW / VAB 快照清理与动态分区扩缩容。
- **Bootloader 解锁 & Boot / Init_boot 修补**：常用解锁命令、解锁文件/解锁码、一键推送与安装管理器 APK。
- **应用管理 (ADB)**：用户 / 系统双页、异步加载真实中文应用名与图标、前台 Activity 识别、批量启动/停止/冻结/解冻/卸载/重装；默认优先 Root (`su`) 安装，ColorOS 非 Root 自动推送至 `Download` 并拉起 `DocumentsUI`。
- **文件管理 (ADB)**：支持拖入推送 / 拖出拉取、Root (`su`) 模式、`chmod` 九宫格权限编辑、常用快捷键与鼠标侧键前进后退。
- **原生交互终端**：基于 Windows `ConPTY` + `cmd.exe`（免 `.\` 前缀、支持中文 IME、Tab 补全与拖入脚本），危险操作期间自动切换为只读实时日志。
- **安全与体验**：危险操作「连续点击 3 次终止（3 秒重置）」、刷机锁定防误触、控制台分级着色（1500 行上限）、浅色/深色/跟随系统主题、单实例自动聚焦。

---

## 快速使用

1. 前往 [Releases](https://github.com/hgd100000/DroidBox/releases) 下载 `DroidBox-vX.Y.Z-portable.zip`。
2. 解压至任意英文或无特殊符号目录（内置官方 Google `platform-tools`，无需配置环境变量）。
3. 双击 `DroidBox.exe` 即可使用（全部配置与缓存均控制在程序目录内，不写注册表）。

```text
DroidBox/
├── DroidBox.exe / ...
├── PlatformTools/          # 内置官方 Google platform-tools
├── CustomPlatformTools/    # 可选：放入第三方工具链子目录即可切换
├── data/                   # 便携配置文件（config.json）
└── image/                  # ROM 解包与临时目录
```

---

## 运行要求

- Windows 10 1809+ / Windows 11（x64）
- 如需免安装运行，请确保系统已安装 **.NET 10 Desktop Runtime**（或后续提供自包含版本）。

---

## 关于开发

本项目由 **蓬莱ニート ([@hgd100000](https://github.com/hgd100000))** 主导策划、真机测试与功能验收，并借助 **Google Gemini** 辅助完成代码实现与文档整理。

工具持续按实际玩机需求打磨，如遇到问题或有功能建议，欢迎在 Issues 中反馈。
