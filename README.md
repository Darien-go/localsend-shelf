# LocalSend Shelf

面向 **Windows 11** 的轻量级开源桌面图片中转助手，配合 [LocalSend](https://localsend.org/) 使用。

当 iPhone 拍照或截图通过 LocalSend 传至电脑时，LocalSend Shelf 在桌面右下角**不抢焦点**地滑出精致缩略图架——**点一下直接复制**、**按住直接拖进微信 / AI 网页 / 文档**，用完自然收起。

---

## 核心体验

- **不打扰桌面**：纯托盘常驻不占任务栏，单击右下角青绿雷达图标唤出（绝无屏幕边缘误触）；新图到达滑出不打断当前打字；全屏看视频/游戏/演示自动免打扰；重复双击程序自动唤醒已有面板而非静默无反应。
- **开箱支持苹果 HEIC**：常规图片（JPG/PNG/WebP/BMP/GIF）直走 Windows 11 原生 WIC 硬件/系统管线，苹果 HEIC/HEIF 优先走系统 WIC，并在未安装微软商店 HEIF/HEVC 扩展时自动回退内置纯托管 `Openize.HEIC` 软解（自动摆正竖拍方向并还原 Display P3 → sRGB 色彩）。
- **多屏混合缩放自适应**：按系统托盘所在显示器的真实物理像素定位与二次校准，跨屏不同缩放比例（如 125% + 150%）下依然稳稳贴合右下角工作区。
- **极简高效交互**：
  - **单击照片卡片**：直接复制到剪贴板，去微信 / ChatGPT / Claude / 网页按 `Ctrl+V` 即可贴图；
  - **按住卡片拖动**：直接拖出兼容图片；
  - **同轮多图整批拖出**：一次传多张照片时，按住「拖出本轮全部 (N)」即可全部拖走。
- **原图安全底线**：
  - 默认只读不删原图；内置**「定时从面板移出（仅隐藏，不删原图）」**与断电自愈的重启会话恢复；
  - 手动或可选开启的定时原图清理均走 Windows 现代 `IFileOperation` 严格移入系统回收站（二次确认显式标明授权目录路径、目录绑定授权、NTFS 唯一文件 ID / 大小 / 修改时间复核、跳过已钉住照片）。

---

## 快速上手（普通用户）

在 GitHub Releases 提供两个 Windows 11 (x64) 绿色免安装版本：

1. **离线免环境便携版（普通用户推荐）：`LocalSendShelf-v*-win-x64-portable.zip`**（约 **67 MB**）
   - 内置完整 `.NET 10` 运行环境，纯净 Windows 11 **解压双击即用**，无需另装任何运行库。
2. **超轻量版（已装 `.NET 10` 的进阶/开发者推荐）：`LocalSendShelf-v*-win-x64-lightweight.zip`**（约 **0.6 MB**，零多余 `.dll`，仅唯一单文件 `LocalSendShelf.exe`）
   - 需要系统已安装 **.NET 10 Desktop Runtime (x64)**；若未安装，首次双击时 Windows 会弹出官方下载链接。

### 首次运行说明
1. 下载后解压到任意常用文件夹，双击 `LocalSendShelf.exe`；
2. **Windows SmartScreen 提示**：开源免费软件暂未购买商业代码签名证书，首次运行若弹出「Windows 已保护你的电脑」，点击 **「更多信息」→「仍要运行」** 即可（可使用随附的 `SHA256SUMS.txt` 校验压缩包完整性）；
3. 首次启动会弹出托盘提示并自动展示一次面板，随后常驻在右下角系统托盘（青绿圆形雷达图标；若被 Win11 折叠在 `^` 里，可将其直接拖到任务栏常显）；
4. 如需随系统启动，右键托盘图标 → **设置** → 开启「开机自动启动」。

### 卸载方式
1. 如开启了开机自启，先在「设置」里关闭它；
2. 右键托盘图标 → **退出**；
3. 删除解压目录即可（配置文件与内部缩略图缓存位于 `%LOCALAPPDATA%\LocalSendShelf`，可一并删除；你的 LocalSend 原始照片不受影响）。

---

## 本地构建与一键打包（开发者）

### 环境要求
- Windows 11 (x64)
- .NET 10 SDK（长期支持版 LTS）

### 常用命令
```powershell
# 构建并运行全部自动测试
dotnet build LocalSendShelf.sln -c Release
dotnet test LocalSendShelf.sln -c Release --no-build

# 一键同时打出超轻量版 + 离线便携版 ZIP 包与 SHA-256 校验值
.\scripts\publish-portable.ps1 -Version 0.4.0 -All

# 或单独打出超轻量版（~0.6 MB）
.\scripts\publish-portable.ps1 -Version 0.4.0 -FrameworkDependent
```

---

## 项目文档

- [00-collaboration-guide.md](docs/00-collaboration-guide.md) — 协作与通俗沟通规范
- [01-prd.md](docs/01-prd.md) — 产品需求与 6 条体验红线
- [02-adr-tech-stack.md](docs/02-adr-tech-stack.md) — 技术选型与架构决策记录（含 v0.3/v0.4 演进）
- [03-architecture-and-contracts.md](docs/03-architecture-and-contracts.md) — 模块边界与接口契约
- [04-poc-verification.md](docs/04-poc-verification.md) — 技术验证与演进记录
- [05-milestones-and-acceptance.md](docs/05-milestones-and-acceptance.md) — 里程碑与验收核对表

## 开源协议与第三方专利提醒

- LocalSend Shelf 主项目源代码采用 **MIT License**（见 [LICENSE](LICENSE)）。
- 全部第三方依赖与完整上游许可证文本（`.NET 10 Runtime` MIT、`Openize.HEIC`、`MetadataExtractor` Apache-2.0、`XmpCore` BSD-3）均随发布包附带于 [licenses/](licenses/)，汇总见 [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md)。
- **HEVC 第三方专利提醒**：无微软系统扩展时的内置兜底 HEIC 解码器 `Openize.HEIC` 采用 **Openize License**（BSD-2 衍生，非 OSI MIT 协议），其条款明确声明不授予 HEVC/H.265 第三方专利许可并含相应专利责任条款（全文见 [licenses/Openize.HEIC-LICENSE.txt](licenses/Openize.HEIC-LICENSE.txt)）。如需商业或大规模再分发，请自行评估所在司法辖区的 HEVC 专利合规要求。
