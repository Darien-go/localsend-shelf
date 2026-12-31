<div align="center">

<img src="docs/assets/cover-hero.png" alt="LocalSend Shelf — 从手机到对话框，只差一拖" width="100%" />

<br />

# LocalSend Shelf

<p>
  <strong>简体中文</strong> · <a href="README.en.md">English</a>
</p>

<p>
  <a href="https://github.com/Darien-go/localsend-shelf/releases/latest"><img src="https://img.shields.io/github/v/release/Darien-go/localsend-shelf?style=flat-square&color=0F766E&label=Release" alt="Latest Release" /></a>
  <img src="https://img.shields.io/badge/Windows%2011-x64-0F766E?style=flat-square&logo=windows11&logoColor=white" alt="Windows 11 x64" />
  <img src="https://img.shields.io/badge/.NET-10%20LTS-0F766E?style=flat-square&logo=dotnet&logoColor=white" alt=".NET 10 LTS" />
  <img src="https://img.shields.io/badge/UI-中文%20%2F%20English-14B8A6?style=flat-square" alt="Bilingual ZH / EN" />
  <img src="https://img.shields.io/badge/License-MIT-1E293B?style=flat-square" alt="MIT License" />
</p>

<p>
  <a href="#为什么需要它">为什么需要它</a> ·
  <a href="#核心体验">核心体验</a> ·
  <a href="#快速上手">下载与上手</a> ·
  <a href="#本地构建开发者">本地构建</a> ·
  <a href="#开源协议与第三方专利提醒">开源协议</a>
</p>

</div>

---

## 为什么需要它

用开源局域网神器 [LocalSend](https://localsend.org/) 从手机传照片、录屏或文档到 Windows 11，总卡在“找文件、发不出、难清理”的最后一公里：

| 传统流程 | 使用 **LocalSend Shelf** |
| :--- | :--- |
| 切去资源管理器、翻找下载文件夹 | **右下角静默浮现卡片**，不抢夺当前打字焦点 |
| iPhone `.HEIC` 发微信/网页打不开、竖拍变横 | **拖出自动转兼容 JPG**，方向摆正、色彩准确、保留干净原文件名 |
| 同时传了照片 + 录屏/PDF，还得翻目录找视频 | **照片 + 视频 / PDF 通用卡片**，整批文件一次拖走 |
| 临时文件长期堆积，又怕误删重要原件 | **用完自然收起回托盘**，默认只读不删原文件 |

---

## 核心体验

- **纯本地离线运行**：**零联网请求、零遥测、不上传任何文件**，全部探测、解码与转换均在本机完成。
- **不打扰桌面**：纯托盘常驻不占任务栏，绝无屏幕边缘误触；新文件到达静默滑出，全屏应用自动免打扰。
- **开箱自动探测**：支持普通版、便携版与 Microsoft Store 版 LocalSend，自动跟随迁至非 C 盘的系统下载目录。
- **苹果 HEIC 秒兼容 & 实况图折叠**：单次解码快速复制到剪贴板，按住拖出标准 sRGB JPG（无哈希乱码尾缀）；iPhone Live Photo（同名前缀 `.HEIC`/`.JPG` + 短 `.MOV`）自动折叠为一张 `LIVE` 卡片，右键可复制/播放伴生视频或随时展开。
- **视频 / PDF 通用直拖与轻量元数据**：除静态图外，自动为 `.mp4` / `.mov` / `.pdf` / 文档生成系统预览、视频时长与 PDF 页数角标，混杂类型时按需展开顶部筛选胶囊，一键复制或按类型整批拖出。
- **零延迟原生预览**：单击卡片保持 0 毫秒立即复制；点击视频居中 ▶ 按钮、悬停预览图标或右键即可后台异步唤起系统默认应用预览（严格白名单与本地盘符守卫，拦截可执行/脚本/宏文件）。
- **中英双语界面**：默认跟随 Windows 系统语言，也可在设置里随时切换简体中文与 English。
- **原文件安全底线**：默认只读，移出面板仅隐藏显示；手动或可选定时清理均走 Windows 系统回收站且自动跳过已钉住条目。

<details>
<summary><b>技术实现与安全细节（展开查看）</b></summary>

- **图像管线**：常规格式直走 Windows 11 原生 WIC；HEIC 优先走系统 WIC，无微软 HEVC 扩展时自动回退内置纯托管 `Openize.HEIC`（优先读取内嵌 `thmb` 缩略图秒出预览，支持苹果 `grid` 瓦片 `iref/dimg` 色彩继承与 7 字节 `nclx` SDR 区分）。
- **多屏与交互**：按托盘所在显示器真实物理像素定位与二次校准，跨屏混合 DPI 稳稳贴边；支持弹出防误触保护期与触控板轻点收起。
- **文件安全**：删除走现代 `IFileOperation` 强制回收站模式，前置校验卷级 `NukeOnDelete` 注册表熔断（禁回收站盘直接静默中止，绝不弹窗或永久删除）；定时回收严格绑定授权目录并核对 NTFS 文件 ID、大小与修改时间。

</details>

---

## 快速上手

<img src="docs/assets/install-guide.png" alt="LocalSend Shelf 三步安装与选包指南" width="100%" />

前往 [**GitHub Releases（最新版下载）**](https://github.com/Darien-go/localsend-shelf/releases/latest) 获取两个 Windows 11 (x64) 绿色免安装版本（无第三方原生 DLL，附无 BOM `SHA256SUMS.txt` 与全部开源许可）：

| 版本 | 体积 | 适用人群 | 说明 |
| :--- | :---: | :--- | :--- |
| **离线免环境便携版**（推荐）<br/>`LocalSendShelf-v*-win-x64-portable.zip` | ~67 MB | **绝大多数 Windows 11 用户（含 ARM64 转译）** | 自包含 `.NET 10` 运行时，解压双击即用 |
| **超轻量单文件版**<br/>`LocalSendShelf-v*-win-x64-lightweight.zip` | ~0.74 MB | 已装 x64 `.NET 10 Desktop Runtime` 的开发者 | 复用系统运行时，仅单个 `LocalSendShelf.exe` |

下载后可使用 Windows 原生 PowerShell 一行核对 SHA-256（与同版本 `SHA256SUMS.txt` 比对）：

```powershell
Get-FileHash .\LocalSendShelf-v1.1.0-win-x64-portable.zip -Algorithm SHA256
```

### 懒人捷径：复制提示词让 AI 助手帮你安全装好

如果你平时使用 **Claude Code / Antigravity / Codex / Cursor**，直接复制下方任意一段提示词发送给它即可自动从官方源下载、校验哈希并脱钩启动（完整三套见 [docs/AI-INSTALL-PROMPTS.md](docs/AI-INSTALL-PROMPTS.md)）：

<details>
<summary><b>方式 A：仅安装 / 升级 LocalSend Shelf</b></summary>

```text
请帮我在当前 Windows 11 电脑上下载并安全安装（或无损升级）开源工具 LocalSend Shelf。请严格按以下步骤执行：

1. 来源限定：只从官方 GitHub 仓库 https://github.com/Darien-go/localsend-shelf/releases/latest 获取最新版本（绝不使用第三方镜像）。
2. 自动选包：若本机为 ARM64 架构直接下载 `*-win-x64-portable.zip`（约 67 MB）；若为 x64 架构先检查 `dotnet --list-runtimes` 是否已有 x64 版 `Microsoft.WindowsDesktop.App 10.x`，有则下载 `*-win-x64-lightweight.zip`（约 0.72 MB），没有则下载免环境便携版 `*-win-x64-portable.zip`。
3. 完整性校验：同时下载同版本 `SHA256SUMS.txt` 并严格核对压缩包 SHA-256，不一致则立即中止。
4. 停旧进程并解压：如有正在运行的 `LocalSendShelf` 进程先优雅退出，再解压到 `%LOCALAPPDATA%\Programs\LocalSendShelf`（绝不改动我的个人文件目录）；确认 SHA-256 一致后对解压目录执行 `Get-ChildItem -Recurse | Unblock-File` 移除下载标记 `Zone.Identifier`（若首次运行仍遇 SmartScreen 提示，告知我点「更多信息」→「仍要运行」即可）。
5. 资源管理器脱钩启动：通过 `explorer.exe` 独立拉起 `LocalSendShelf.exe`，等 2 秒确认进程常驻存活后，告诉我如何在右下角 `^` 托盘区找到图标及开启开机自启。
```

</details>

<details>
<summary><b>方式 B：还没有 LocalSend？一键安装 LocalSend 本体</b></summary>

```text
请帮我在当前 Windows 11 电脑上安全安装开源局域网传输软件 LocalSend：

1. 如未安装，优先通过 Windows 官方包管理器执行：`winget install --id LocalSend.LocalSend --exact --source winget --accept-package-agreements --accept-source-agreements`；若 winget 不可用，则从官方仓库 `https://github.com/localsend/localsend/releases/latest` 获取 Windows x64 安装包并在安装前告诉我版本号。
2. 安装后启动一次 LocalSend，确认正常运行并告诉我实际文件接收目录。
3. 最后提醒我在手机 App Store / 应用商店下载 LocalSend 并连接同一 Wi-Fi 即可互传文件。
```

</details>

<details>
<summary><b>方式 C：零基础一步到位（LocalSend + LocalSend Shelf）</b></summary>

```text
请帮我在当前 Windows 11 电脑上安全配齐 LocalSend（电脑端）和 LocalSend Shelf（桌面中转架），只走官方渠道、不触碰我的个人文件：

1. 安装 LocalSend：检查是否已装，未装则优先用 `winget install --id LocalSend.LocalSend --exact --source winget --accept-package-agreements --accept-source-agreements` 安装（无 winget 则走官方 GitHub `localsend/localsend` 最新 Windows x64 Release）。
2. 安装 / 升级 LocalSend Shelf：从 `https://github.com/Darien-go/localsend-shelf/releases/latest` 仅在 x64 且已有 x64 `.NET 10 Desktop Runtime` 时选 `lightweight.zip`（约 0.72 MB），其余选 `portable.zip`（约 67 MB）；下载 `SHA256SUMS.txt` 严格校验哈希通过后先退出旧进程，解压至 `%LOCALAPPDATA%\Programs\LocalSendShelf`，执行 `Get-ChildItem -Recurse | Unblock-File` 移除下载标记 `Zone.Identifier`（若仍遇 SmartScreen 提示点「更多信息」→「仍要运行」），最后通过 `explorer.exe` 脱钩启动并确认后台存活。
3. 用大白话告诉我两款软件的安装路径、实际接收目录，以及下一步如何用手机连同一 Wi-Fi 开始传文件。
```

</details>

### 首次运行与卸载
1. 解压后双击 `LocalSendShelf.exe`；若 Windows 弹出蓝色的 SmartScreen 提示窗（开源项目暂未购置商业签名），点击 **「更多信息」→「仍要运行」** 放行一次即可；
2. 首次启动会展示一次托盘提示与面板，后续启动保持静默；右键托盘图标 → **设置…** 可开启开机自启或切换语言；
3. **干净卸载**：关闭开机自启、右键退出并删除解压目录即可（本地配置与缓存位于 `%LOCALAPPDATA%\LocalSendShelf`，原始接收文件不受任何影响）。

---

## 本地构建（开发者）

环境要求：Windows 11 (x64) + **.NET 10 SDK**。

```powershell
# Release 构建并运行全部自动测试（Core / Image / System / UI）
dotnet build LocalSendShelf.sln -c Release
dotnet test LocalSendShelf.sln -c Release --no-build

# 一键打包轻量版 + 便携版 ZIP 与无 BOM SHA256SUMS.txt
.\scripts\publish-portable.ps1 -Version 1.1.0 -All
```

---

## 项目文档

- [架构与设计说明 (`docs/ARCHITECTURE.md`)](docs/ARCHITECTURE.md)
- [AI 一键代装提示词 (`docs/AI-INSTALL-PROMPTS.md`)](docs/AI-INSTALL-PROMPTS.md)
- [v1.1.0 发布说明 (`docs/RELEASE-NOTES-v1.1.0.md`)](docs/RELEASE-NOTES-v1.1.0.md)
- [v1.0.0 发布说明 (`docs/RELEASE-NOTES-v1.0.0.md`)](docs/RELEASE-NOTES-v1.0.0.md)
- [第三方开源许可 (`THIRD-PARTY-NOTICES.md`)](THIRD-PARTY-NOTICES.md)

## 开源协议与第三方专利提醒

- 主项目源码采用 **MIT License**（见 [LICENSE](LICENSE)）。
- 全部第三方依赖与上游许可文本均随包附带于 [licenses/](licenses/)，汇总见 [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md)。
- **HEVC 专利说明**：无微软系统扩展时的内置兜底 HEIC 解码器 `Openize.HEIC` 采用 Openize License（非 OSI MIT，不含第三方 HEVC/H.265 专利许可，全文见 [licenses/Openize.HEIC-LICENSE.txt](licenses/Openize.HEIC-LICENSE.txt)）。如需商业或大规模再分发，请自行评估所在司法辖区的 HEVC 专利合规要求。
