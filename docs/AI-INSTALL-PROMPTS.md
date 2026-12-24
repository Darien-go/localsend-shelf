# AI 助手一键代装提示词（Windows 11）

不熟悉 GitHub Releases 或手动解压？只需复制下面对应的提示词，直接发给你的桌面 AI Agent（如 **Claude Code / Antigravity / Codex / Cursor / OpenCode** 等），它就会自动从官方源下载、核验校验值并帮你安全装好。

> **安全约定**：所有提示词均内置了官方来源限定、SHA-256 完整性校验与安装前路径透明提示，不会触碰或删除你的个人文件。

---

## 提示词一：一键安装 LocalSend Shelf（推荐 · 自动选包 + 校验 + 启动）

适合已经装好 LocalSend，只想快速安装 **LocalSend Shelf** 的用户：

```text
请帮我在当前 Windows 11 (x64) 电脑上下载并安装开源工具 LocalSend Shelf。请严格按以下步骤安全执行：

1. 来源限定：只从官方 GitHub 仓库 https://github.com/Darien-go/localsend-shelf/releases/latest 获取最新版本（绝不使用第三方镜像或不明下载站）。
2. 自动选对安装包：
   - 先运行 `dotnet --list-runtimes` 检查本机是否已安装 `Microsoft.WindowsDesktop.App 10.x`；
   - 如果已安装 10.x，优先下载超轻量单文件版 `LocalSendShelf-v*-win-x64-lightweight.zip`（约 0.6 MB）；
   - 如果未安装或没有 `dotnet` 命令，下载离线免环境便携版 `LocalSendShelf-v*-win-x64-portable.zip`（约 67 MB，开箱即用，无需替我装运行时）。
3. 完整性校验：同时下载同一 Release 下的 `SHA256SUMS.txt`，计算压缩包的 SHA-256 并严格比对；如不一致立即中止并告知我。
4. 解压安装：解压到 `%LOCALAPPDATA%\Programs\LocalSendShelf`（不要删除我原有的 LocalSend 照片或文档），并告诉我完整的安装路径和版本号。
5. 启动与指引：通过资源管理器独立启动 `LocalSendShelf.exe`，确认它在托盘正常存活后，用一句大白话告诉我怎么在右下角 `^` 托盘区找到青绿色图标以及如何开启开机自启。
```

---

## 提示词二：一键安装 LocalSend 本体（还没装 LocalSend 的用户）

适合电脑上还没有装 **LocalSend** 的用户（电脑端装完后，手机在 App Store / Google Play 搜索 `LocalSend` 安装并连同一 Wi-Fi 即可互传）：

```text
请帮我在当前 Windows 11 电脑上安全安装开源局域网传输软件 LocalSend（官方客户端）。请按以下步骤执行：

1. 优先官方通道：先检查本机是否已有 `LocalSend`，如未安装，优先通过 Windows 官方包管理器执行：
   `winget install --id LocalSend.LocalSend --exact --source winget --accept-package-agreements --accept-source-agreements`
2. 备用官方源：如果 `winget` 不可用或下载失败，请从 LocalSend 官方 GitHub 仓库 `https://github.com/localsend/localsend/releases/latest` 获取最新的 Windows x64 安装包（`.exe`）或绿色版（`.zip`），先向我展示版本号与下载链接后再安装（绝不使用第三方下载站）。
3. 检查防火墙与接收目录：安装完成后帮我启动一次 LocalSend，确认它正常运行，并告诉我它的默认文件保存目录路径，方便我后续传图使用。
4. 手机端配对提示：最后用简洁的话提醒我在 iPhone（App Store）或安卓端下载官方 LocalSend App，并确保手机和电脑连接在同一个 Wi-Fi 下即可秒传照片。
```

---

## 提示词三：懒人合体版（一条提示词配齐 LocalSend + LocalSend Shelf）

适合从零开始、想一步到位打通「iPhone 拍完 → 秒拖进微信/文档」全套体验的用户：

```text
请帮我在当前 Windows 11 (x64) 电脑上一次性安全配齐 LocalSend（局域网传图本体）和 LocalSend Shelf（桌面图片中转架），严格只走官方渠道、不修改我的个人文件：

第一步：安装 LocalSend 电脑端
- 检查是否已安装 LocalSend；若未安装，优先用 `winget install --id LocalSend.LocalSend --exact --source winget --accept-package-agreements --accept-source-agreements` 安装（如无 winget 则从 `https://github.com/localsend/localsend/releases/latest` 获取官方 Windows x64 安装包）。

第二步：安装 LocalSend Shelf
- 访问官方发布页 `https://github.com/Darien-go/localsend-shelf/releases/latest`；
- 检查 `dotnet --list-runtimes` 是否已有 `Microsoft.WindowsDesktop.App 10.x`：有则下载 `*-win-x64-lightweight.zip`，没有则下载免环境版 `*-win-x64-portable.zip`；
- 同时下载 `SHA256SUMS.txt` 严格校验压缩包 SHA-256，校验通过后解压到 `%LOCALAPPDATA%\Programs\LocalSendShelf`；
- 独立启动 `LocalSendShelf.exe` 并确认常驻托盘运行。

第三步：验收汇报
- 用简明的大白话向我汇报：① 两款软件的安装位置与版本号；② LocalSend 接收照片的文件夹路径；③ 下一步我只需要在手机 App Store 装个 LocalSend、连同一 Wi-Fi 传一张照片就能在电脑右下角直接拖进微信/文档。
```
