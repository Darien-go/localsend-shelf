<div align="center">

<img src="docs/assets/cover-hero.png" alt="LocalSend Shelf — 从手机到对话框，只差一拖" width="100%" />

<br />

# LocalSend Shelf

**从手机到对话框，只差一拖**
<br />
<sub>Photos, videos & files from your phone land quietly on Windows 11 — drag them straight into any chat, browser, or doc.</sub>

<p>
  <img src="https://img.shields.io/badge/Windows%2011-x64-0D9488?style=flat-square&logo=windows11&logoColor=white" alt="Windows 11 x64" />
  <img src="https://img.shields.io/badge/.NET-10%20LTS-0F766E?style=flat-square&logo=dotnet&logoColor=white" alt=".NET 10 LTS" />
  <img src="https://img.shields.io/badge/UI-中文%20%2F%20English-14B8A6?style=flat-square" alt="Bilingual ZH / EN" />
  <img src="https://img.shields.io/badge/License-MIT-1E293B?style=flat-square" alt="MIT License" />
</p>

<p>
  <a href="#为什么需要它">为什么需要它</a> ·
  <a href="#核心体验">核心体验</a> ·
  <a href="#快速上手普通用户">下载与上手</a> ·
  <a href="#本地构建与一键打包开发者">本地构建</a> ·
  <a href="#开源协议与第三方专利提醒">开源协议</a>
</p>

</div>

---

## 为什么需要它

配合开源局域网传输神器 [LocalSend](https://localsend.org/) 使用时，手机传文件到 Windows 电脑往往卡在“最后一公里”：

| 传统流程 | 使用 **LocalSend Shelf** |
| :--- | :--- |
| 传完切去资源管理器、翻找下载文件夹 | **右下角静默浮现卡片**，绝不抢夺当前打字焦点 |
| iPhone `.HEIC` 照片发微信/网页打不开、竖拍变横 | **拖拽/复制自动转码兼容**，自动摆正方向、保留干净原文件名与准确色彩 |
| 同时传了照片 + 录屏/PDF，还得回去翻文件夹找视频 | **图片精修预览 + 视频/PDF/文档通用直拖卡片**，一轮文件一次带走 |
| 用完的临时文件长期堆积，又怕误删重要原件 | **用完自然收起回托盘，默认原件只读**，移出绝不删原文件 |
| 后台常驻软件动辄几百 MB、弹窗烦人 | **原生 WPF 纯托盘常驻、零第三方原生 DLL**，绝无屏幕边缘误触 |

---

## 核心体验

- **静默不打扰桌面**：纯系统托盘常驻不占任务栏，单击右下角青绿雷达图标唤出（绝无屏幕边缘误触）；新文件到达滑出不打断当前输入，并自带弹出防误触保护期；全屏看视频/游戏/演示自动免打扰；重复双击程序自动唤醒已有面板。
- **开箱即用探测 LocalSend**：自动识别运行中 / 安装版 / 便携版 / **Microsoft Store（MSIX）版** LocalSend 配置，并正确跟随已迁移至非 C 盘（如 `D:\Downloads`）的 Windows 系统下载目录。
- **开箱兼容苹果 HEIC**：常规图片（JPG/PNG/WebP/BMP/GIF）直走 Windows 11 原生 WIC 管线；苹果 HEIC/HEIF 优先走系统 WIC，未安装微软商店 HEIF/HEVC 扩展时自动回退内置纯托管 `Openize.HEIC` 软解——首屏秒出内嵌缩略图、兼容 JPG 预热落盘并保留原汁原味文件名（无哈希尾缀）、支持苹果 `grid` 瓦片色彩回溯与 SDR/HDR 精准区分。
- **图片 + 视频 / PDF / 任意文件无缝接管**：图片单击即刻单次解码入剪贴板（零重复软解），按住直拖兼容格式；视频（`.mp4` / `.mov`）、PDF、压缩包与文档自动生成 Windows Shell 缩略图/图标卡片，同样支持单击复制与按住原生直拖（可在设置中按需切回纯图片模式）。
- **中英双语界面（中文 / English）**：默认自动跟随 Windows 系统语言，也可在设置里随时手动切换简体中文或英文。
- **原图安全底线**：
  - 默认只读不删原文件；内置**「定时从面板移出（仅隐藏，不删原件）」**与断电自愈的会话持久化；
  - 手动或可选开启的定时原件清理均走 Windows 现代 `IFileOperation` 严格移入系统回收站（自动检测目标盘是否禁用回收站并前置熔断、严禁弹出“永久删除”确认框、二次确认显式标明授权目录路径、NTFS 文件 ID / 大小 / 修改时间三重复核、跳过已钉住条目）。

---

## 快速上手（普通用户）

<img src="docs/assets/install-guide.png" alt="LocalSend Shelf 三步安装与选包指南" width="100%" />

在 **GitHub Releases** 提供两个 Windows 11 (x64) 绿色免安装版本（纯净无第三方原生 DLL，均随包附带完整第三方许可与无 BOM `SHA256SUMS.txt`）：

| 版本 | 压缩包体积 | 适用人群 | 说明 |
| :--- | :---: | :--- | :--- |
| **离线免环境便携版**（普通用户推荐）<br/>`LocalSendShelf-v*-win-x64-portable.zip` | ~67 MB | **绝大多数 Windows 11 用户（含 ARM64 转译）** | 自包含完整 `.NET 10` 运行时，**解压双击即用**，无需另装任何运行库 |
| **超轻量单文件版**（开发者/进阶推荐）<br/>`LocalSendShelf-v*-win-x64-lightweight.zip` | **~0.65 MB** | 本机已装 x64 `.NET 10 Desktop Runtime` 的用户 | 复用系统已装 `.NET 10` 运行时，仅单个 `LocalSendShelf.exe` |

### 懒人捷径：让 AI 助手帮你一键安装（复制即用）

如果你不擅长手动找包、校验和解压，直接复制下面任意一段提示词，发给你的桌面 AI Agent（如 **Claude Code / Antigravity / Codex / Cursor**），它会自动从官方源下载、核对 SHA-256、安全停止旧版并通过资源管理器脱钩启动（完整三套提示词见 [docs/AI-INSTALL-PROMPTS.md](docs/AI-INSTALL-PROMPTS.md)）：

<details>
<summary><b>方式 A：仅安装 / 升级 LocalSend Shelf（自动判断架构选包 + SHA-256 校验 + 脱钩启动）</b></summary>

```text
请帮我在当前 Windows 11 电脑上下载并安全安装（或无损升级）开源工具 LocalSend Shelf。请严格按以下步骤执行：

1. 来源限定：只从官方 GitHub 仓库 https://github.com/Darien-go/localsend-shelf/releases/latest 获取最新版本（绝不使用第三方镜像）。
2. 自动选包：若本机为 ARM64 架构直接下载 `*-win-x64-portable.zip`；若为 x64 架构先检查 `dotnet --list-runtimes` 是否已有 x64 版 `Microsoft.WindowsDesktop.App 10.x`，有则下载 `*-win-x64-lightweight.zip`，没有则下载免环境便携版 `*-win-x64-portable.zip`。
3. 完整性校验：同时下载同版本 `SHA256SUMS.txt` 并严格核对压缩包 SHA-256，不一致则立即中止。
4. 停旧进程并解压：如有正在运行的 `LocalSendShelf` 进程先优雅退出，再解压到 `%LOCALAPPDATA%\Programs\LocalSendShelf`（绝不改动我的个人照片目录）。
5. 资源管理器脱钩启动：通过 `explorer.exe` 独立拉起 `LocalSendShelf.exe`，等 2 秒确认进程常驻存活后，告诉我如何在右下角 `^` 托盘区找到图标及开启开机自启。
```

</details>

<details>
<summary><b>方式 B：还没有 LocalSend？一键安装 LocalSend 电脑端本体</b></summary>

```text
请帮我在当前 Windows 11 电脑上安全安装开源局域网传输软件 LocalSend：

1. 如未安装，优先通过 Windows 官方包管理器执行：`winget install --id LocalSend.LocalSend --exact --source winget --accept-package-agreements --accept-source-agreements`；若 winget 不可用，则从官方仓库 `https://github.com/localsend/localsend/releases/latest` 获取 Windows x64 安装包并在安装前告诉我版本号。
2. 安装后启动一次 LocalSend，确认正常运行并告诉我实际文件接收目录。
3. 最后提醒我在手机 App Store / 应用商店下载 LocalSend 并连接同一 Wi-Fi 即可互传文件。
```

</details>

<details>
<summary><b>方式 C：零基础一步到位（一条提示词同时配齐 LocalSend + LocalSend Shelf）</b></summary>

```text
请帮我在当前 Windows 11 电脑上安全配齐 LocalSend（电脑端）和 LocalSend Shelf（桌面中转架），只走官方渠道、不触碰我的个人文件：

1. 安装 LocalSend：检查是否已装，未装则优先用 `winget install --id LocalSend.LocalSend --exact --source winget --accept-package-agreements --accept-source-agreements` 安装（无 winget 则走官方 GitHub `localsend/localsend` 最新 Windows x64 Release）。
2. 安装 / 升级 LocalSend Shelf：从 `https://github.com/Darien-go/localsend-shelf/releases/latest` 仅在 x64 且已有 x64 `.NET 10 Desktop Runtime` 时选 `lightweight.zip`，其余选 `portable.zip`；下载 `SHA256SUMS.txt` 严格校验哈希通过后先退出旧进程，解压至 `%LOCALAPPDATA%\Programs\LocalSendShelf`，通过 `explorer.exe` 脱钩启动并确认后台存活。
3. 用大白话告诉我两款软件的安装路径、实际接收目录，以及下一步如何用手机连同一 Wi-Fi 开始传图。
```

</details>

### 首次运行说明
1. 下载后解压到任意常用文件夹，双击 `LocalSendShelf.exe`；
2. **Windows SmartScreen 提示**：开源免费软件暂未购买商业代码签名证书，首次运行若弹出「Windows 已保护你的电脑」，点击 **「更多信息」→「仍要运行」** 即可（可使用随附的无 BOM `SHA256SUMS.txt` 校验压缩包完整性）；
3. 首次启动会弹出托盘提示并自动展示一次面板（后续启动保持静默，不再重复弹窗），常驻在右下角系统托盘（青绿圆形雷达图标；若被 Win11 折叠在 `^` 里，可将其拖到任务栏常显）；
4. 如需随系统启动或切换英文界面，右键托盘图标 → **设置 / Settings** 即可配置。

### 干净卸载
1. 如开启了开机自启，先在「设置」里关闭它；
2. 右键托盘图标 → **退出 / Exit**；
3. 删除解压目录即可（配置与内部缓存位于 `%LOCALAPPDATA%\LocalSendShelf`，可一并删除；你的 LocalSend 原始文件不受任何影响）。

---

## 本地构建与一键打包（开发者）

### 环境要求
- Windows 11 (x64)
- .NET 10 SDK（长期支持版 LTS）

### 常用命令
```powershell
# Release 构建并运行全部自动测试（Core / Image / System / UI）
dotnet build LocalSendShelf.sln -c Release
dotnet test LocalSendShelf.sln -c Release --no-build

# 一键同时打出超轻量版 + 离线便携版 ZIP 包与无 BOM SHA-256 校验清单
.\scripts\publish-portable.ps1 -Version 0.5.0 -All

# 或单独打出超轻量版
.\scripts\publish-portable.ps1 -Version 0.5.0 -FrameworkDependent
```

---

## 项目文档

- [00-collaboration-guide.md](docs/00-collaboration-guide.md) — 协作与通俗沟通规范
- [01-prd.md](docs/01-prd.md) — 产品需求与 6 条体验红线
- [02-adr-tech-stack.md](docs/02-adr-tech-stack.md) — 技术选型与架构决策记录
- [03-architecture-and-contracts.md](docs/03-architecture-and-contracts.md) — 模块边界与接口契约
- [04-poc-verification.md](docs/04-poc-verification.md) — 技术验证与演进记录
- [05-milestones-and-acceptance.md](docs/05-milestones-and-acceptance.md) — 里程碑与验收核对表

## 开源协议与第三方专利提醒

- LocalSend Shelf 主项目源代码采用 **MIT License**（见 [LICENSE](LICENSE)）。
- 全部第三方依赖与完整上游许可证文本（`.NET 10 Runtime` MIT、`Openize.HEIC`、`MetadataExtractor` Apache-2.0、`XmpCore` BSD-3）均随发布包附带于 [licenses/](licenses/)，汇总见 [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md)。
- **HEVC 第三方专利提醒**：无微软系统扩展时的内置兜底 HEIC 解码器 `Openize.HEIC` 采用 **Openize License**（BSD-2 衍生，非 OSI MIT 协议），其条款明确声明不授予 HEVC/H.265 第三方专利许可并含相应专利责任条款（全文见 [licenses/Openize.HEIC-LICENSE.txt](licenses/Openize.HEIC-LICENSE.txt)）。如需商业或大规模再分发，请自行评估所在司法辖区的 HEVC 专利合规要求。
