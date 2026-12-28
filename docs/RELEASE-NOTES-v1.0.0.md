# LocalSend Shelf v1.0.0

> **从手机到对话框，只差一拖**
> *Photos, videos & files from your phone land quietly on Windows 11 — drag them straight into any chat, browser, or doc.*

欢迎使用 **LocalSend Shelf `v1.0.0`** 首个正式版！这是一款专为 Windows 11 打造的轻量级 [LocalSend](https://localsend.org/) 桌面中转助手，帮你打通手机传图/传文件到电脑后的“最后一公里”。

---

## 核心特性（Highlights）

- **纯本地离线运行**：**零联网请求、零遥测、不上传任何文件**，全部探测、解码与转换均在本地完成。
- **静默不打扰桌面**：纯系统托盘常驻、绝无屏幕边缘误触；新文件到达自动在右下角浮现，**不抢夺当前打字焦点**，全屏看视频/演示自动免打扰。
- **开箱自动探测**：自动识别普通版、便携版与 Microsoft Store（MSIX）版 LocalSend 配置，并正确跟随迁至非 C 盘的系统下载目录。
- **苹果 HEIC 秒兼容**：单次解码快速复制（`Ctrl+V` 贴图），按住拖出自动转为标准 sRGB JPG——自动摆正竖拍、还原 Display P3 色彩、**保留干净原始文件名（无哈希尾缀）**，无需购买微软 HEVC 扩展即可开箱使用。
- **照片 + 视频 / PDF / 文档通用直拖**：除静态图外，自动为 `.mp4` / `.mov` / `.pdf` / 文档生成 Windows Shell 缩略图或清晰图标卡片，支持单击复制与整批原生直拖。
- **中英双语界面（简体中文 / English）**：默认跟随 Windows 系统语言，也可在设置页随时手动切换，并配有与主面板风格一致的深色托盘右键菜单。
- **原文件安全底线**：默认只读不删原文件，移出面板仅隐藏显示；手动或可选开启的定时清理均走 Windows 系统回收站（前置校验卷级回收站状态，自动跳过已钉住条目，绝不弹窗或永久删除）。

---

## 下载选择指南（Windows 11 x64）

| 发布包 | 体积 | 推荐人群 |
| :--- | :---: | :--- |
| **`LocalSendShelf-v1.0.0-win-x64-portable.zip`** | ~67 MB | **绝大多数用户推荐（含 Win11 ARM64 转译）**：自包含 `.NET 10` 运行时，解压双击即用 |
| **`LocalSendShelf-v1.0.0-win-x64-lightweight.zip`** | ~0.72 MB | **开发者 / 进阶推荐**：需本机已装 x64 `.NET 10 Desktop Runtime` |
| **`SHA256SUMS.txt`** | < 1 KB | 纯净无 BOM UTF-8 校验清单，支持 `Get-FileHash` 与 `sha256sum -c` 直接核验 |

> **SmartScreen 提示**：开源免费软件暂未购置商业代码签名证书。若首次运行时弹出蓝色的 Windows SmartScreen 提示窗，点击 **「更多信息」→「仍要运行」** 放行一次即可。

---

## 开源许可与第三方声明

- 主程序源码采用 **MIT License**；发布包随附全部上游开源许可文本（`.NET 10 Runtime`、`Openize.HEIC`、`MetadataExtractor`、`XmpCore`）。
- 无微软系统扩展时的内置兜底 HEIC 解码器 `Openize.HEIC` 采用 Openize License（不含第三方 HEVC/H.265 专利许可），详情请见 `THIRD-PARTY-NOTICES.md` 与 `licenses/Openize.HEIC-LICENSE.txt`。

---

## English Summary

### Highlights

- **100% Offline & Local-Only**: Zero network requests, zero telemetry, and zero file uploads — everything runs locally on Windows 11.
- **Calm & Focus-Safe**: Lives quietly in the system tray (no taskbar button, no accidental screen-edge triggers), slides out in the bottom-right without stealing keyboard focus, and pauses automatically during fullscreen apps.
- **Zero-Config Discovery**: Detects standard, portable, and Microsoft Store (MSIX) LocalSend installations, including Windows Downloads folders moved off `C:`.
- **Instant Apple HEIC Support**: Single-pass copy (`Ctrl+V`) and clean drag-out sRGB JPEG conversion (correct orientation, Display P3 → sRGB color, original filename preserved without hash suffixes), working out of the box even without paid Microsoft HEVC codecs.
- **Photos, Videos, PDFs & Docs**: Generates native Windows Shell thumbnails/icons for `.mp4`, `.mov`, `.pdf`, and documents for one-click copy or batch drag-and-drop.
- **Bilingual UI & Safety-First Handling**: Follows Windows display language (English / 简体中文) with manual override in Settings. Original files remain strictly read-only by default; manual or optional scheduled cleanup uses the Windows Recycle Bin with per-volume safety checks and pinned-item protection.

### Download Guide (Windows 11 x64)

| Package | Size | Recommended For |
| :--- | :---: | :--- |
| **`LocalSendShelf-v1.0.0-win-x64-portable.zip`** | ~67 MB | **Most users (including Win11 ARM64 via Prism)** — self-contained `.NET 10` runtime, unzip and run |
| **`LocalSendShelf-v1.0.0-win-x64-lightweight.zip`** | ~0.72 MB | **Developers** — requires x64 `.NET 10 Desktop Runtime` already installed |
| **`SHA256SUMS.txt`** | < 1 KB | UTF-8 no-BOM checksums for `Get-FileHash` or `sha256sum -c` |

```powershell
Get-FileHash .\LocalSendShelf-v1.0.0-win-x64-portable.zip -Algorithm SHA256
```

> **SmartScreen Note**: LocalSend Shelf is an unsigned indie open-source app. If Windows SmartScreen appears on first launch, click **More info → Run anyway** once.
