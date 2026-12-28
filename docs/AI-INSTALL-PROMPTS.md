# AI 助手一键代装提示词（Windows 11）

不熟悉 GitHub Releases 或手动解压？只需复制下面对应的提示词，直接发给你的桌面 AI Agent（如 **Claude Code / Antigravity / Codex / Cursor / OpenCode** 等），它就会自动从官方源下载、核验校验值并帮你安全装好。

> **安全与防坑约定**：所有提示词均内置了官方来源限定、无 BOM `SHA256SUMS.txt` 严格校验、**升级前先优雅退出旧进程（防止 DLL 文件占用锁死）**、**ARM64 架构自动兜底选便携版**，以及**通过 Windows `explorer.exe` 脱钩启动（防止 CLI Agent 的 Job Object 结束时把托盘进程连带杀掉）**。

---

## 提示词一：一键安装 / 升级 LocalSend Shelf（推荐 · 自动选包 + 校验 + 脱钩启动）

适合已经装好 LocalSend，只想快速安装或无损升级 **LocalSend Shelf** 的用户：

```text
请帮我在当前 Windows 11 电脑上下载并安全安装（或无损升级）开源工具 LocalSend Shelf。请严格按以下步骤执行：

1. 来源限定：只从官方 GitHub 仓库 https://github.com/Darien-go/localsend-shelf/releases/latest 获取最新版本（绝不使用第三方镜像或不明下载站）。
2. 自动判断架构并选对安装包：
   - 先检查系统架构（如 `$env:PROCESSOR_ARCHITECTURE`）：若为 ARM64，直接选择离线免环境便携版 `LocalSendShelf-v*-win-x64-portable.zip`（避免误判 ARM64 版 .NET 运行时导致 x64 轻量版缺库）。
   - 若为 AMD64/x64，运行 `dotnet --list-runtimes` 检查是否已安装 x64 版 `Microsoft.WindowsDesktop.App 10.x`：已安装则下载超轻量单文件版 `LocalSendShelf-v*-win-x64-lightweight.zip`（约 0.72 MB），未安装或无 `dotnet` 命令则下载离线免环境便携版 `LocalSendShelf-v*-win-x64-portable.zip`（约 67 MB，开箱即用，无需替我装运行时）。
3. 完整性校验：同时下载同一 Release 下的 `SHA256SUMS.txt`，计算压缩包的 SHA-256 并严格比对；如不一致立即中止并告知我。
4. 升级前先停旧进程再解压并移除下载标记：先检查是否有正在运行的 `LocalSendShelf` 进程，如有则先优雅退出（等待文件句柄释放），再将压缩包解压到 `%LOCALAPPDATA%\Programs\LocalSendShelf`（绝不删除或改动我的个人照片目录）；确认 SHA-256 一致后对解压目录执行 `Get-ChildItem -Path "$env:LOCALAPPDATA\Programs\LocalSendShelf" -Recurse | Unblock-File` 移除下载标记 `Zone.Identifier`（若首次运行仍弹出蓝色 SmartScreen 安全提示，告知我点「更多信息」→「仍要运行」即可），并告诉我安装路径与版本号。
5. 通过资源管理器脱钩启动并验活：不要直接用子进程启动后让工具会话回收它，请通过 `explorer.exe`（或 WScript/Shell.Application）委托 Windows 资源管理器独立拉起 `%LOCALAPPDATA%\Programs\LocalSendShelf\LocalSendShelf.exe`，等待 2 秒后确认进程仍在后台存活，然后用一句大白话告诉我怎么在右下角 `^` 托盘区找到青绿色图标以及如何开启开机自启。
```

---

## 提示词二：一键安装 LocalSend 本体（还没装 LocalSend 的用户）

适合电脑上还没有装 **LocalSend** 的用户（电脑端装完后，手机在 App Store / Google Play 搜索 `LocalSend` 安装并连同一 Wi-Fi 即可互传）：

```text
请帮我在当前 Windows 11 电脑上安全安装开源局域网传输软件 LocalSend（官方客户端）。请按以下步骤执行：

1. 优先官方通道：先检查本机是否已有 `LocalSend`，如未安装，优先通过 Windows 官方包管理器执行：
   `winget install --id LocalSend.LocalSend --exact --source winget --accept-package-agreements --accept-source-agreements`
2. 备用官方源：如果 `winget` 不可用或下载失败，请从 LocalSend 官方 GitHub 仓库 `https://github.com/localsend/localsend/releases/latest` 获取最新的 Windows x64 安装包（`.exe`）或绿色版（`.zip`），先向我展示版本号与下载链接后再安装（绝不使用第三方下载站）；若使用绿色压缩包，核验官方来源并解压后可执行 `Unblock-File` 移除下载标记 `Zone.Identifier`（如首次启动遇 SmartScreen 提示则告知我点「更多信息」→「仍要运行」）。
3. 核查接收目录：安装完成后帮我启动一次 LocalSend，确认正常运行，并告知我它的实际文件接收目录（注意识别我可能迁移到非 C 盘的 Windows 系统下载目录）。
4. 手机端配对提示：最后用简洁的话提醒我在 iPhone（App Store）或安卓端下载官方 LocalSend App，并确保手机和电脑连接在同一个 Wi-Fi 下即可秒传文件。
```

---

## 提示词三：懒人合体版（一条提示词配齐 LocalSend + LocalSend Shelf）

适合从零开始、想一步到位打通「手机传图/传视频/传文档 → 电脑右下角秒拖即用」全套体验的用户：

```text
请帮我在当前 Windows 11 电脑上一次性安全配齐 LocalSend（局域网传输本体）和 LocalSend Shelf（桌面中转架），严格只走官方渠道、不修改我的个人文件：

第一步：安装 LocalSend 电脑端
- 检查是否已安装 LocalSend；若未安装，优先用 `winget install --id LocalSend.LocalSend --exact --source winget --accept-package-agreements --accept-source-agreements` 安装（如无 winget 则从 `https://github.com/localsend/localsend/releases/latest` 获取官方 Windows x64 安装包）。

第二步：安全安装 / 升级 LocalSend Shelf
- 访问官方发布页 `https://github.com/Darien-go/localsend-shelf/releases/latest`；
- 仅在 AMD64/x64 且已安装 x64 版 `Microsoft.WindowsDesktop.App 10.x` 时选择 `*-win-x64-lightweight.zip`（约 0.72 MB），其余情况（包括无 .NET 10 或 ARM64 设备）一律选择离线免环境版 `*-win-x64-portable.zip`（约 67 MB）；
- 同时下载 `SHA256SUMS.txt` 严格校验压缩包 SHA-256；校验通过后先关闭旧版 `LocalSendShelf` 进程（如有），解压至 `%LOCALAPPDATA%\Programs\LocalSendShelf`，并执行 `Get-ChildItem -Path "$env:LOCALAPPDATA\Programs\LocalSendShelf" -Recurse | Unblock-File` 移除下载标记 `Zone.Identifier`（若首次运行仍遇 SmartScreen 提示，告知我点「更多信息」→「仍要运行」即可）；
- 通过 `explorer.exe` 委托 Windows 资源管理器脱钩启动 `LocalSendShelf.exe`，等待 2 秒确认它在后台常驻存活。

第三步：验收汇报
- 用简明的大白话向我汇报：① 两款软件的安装位置与版本号；② LocalSend 实际接收文件夹路径；③ 下一步我只需要在手机 App Store 装个 LocalSend、连同一 Wi-Fi 传一张照片或一段视频，就能在电脑右下角直接拖进微信/文档。
```
