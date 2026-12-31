# LocalSend Shelf v1.1.0

> **零体积负担、零重型引擎，把视频 / PDF / iPhone 实况照片体验再推进一步**
> *Zero-bloat upgrades for videos, PDFs, and iPhone Live Photos — still under 0.74 MB lightweight with zero third-party native engines.*

---

## 本次更新亮点（What's New）

- **视频时长 & PDF 页数轻量化角标**：
  - 视频卡片右下角自动显示播放时长（如 `0:32`、`1:05:12`），复用 Windows Shell `IShellItem2` 属性并内置流式 ISO BMFF `mvhd` 兜底；
  - PDF 卡片右下角自动显示页数（如 `12 页` / `12p`），采用有界纯托管解析，不把大 PDF 整份加载进内存，零 FFmpeg / PDFium 依赖；
  - 单击复制弹出 `✓ 已复制` 胶囊时自动避让，绝不叠字。
- **顶部智能类型筛选胶囊（仅混杂类型时按需出现）**：
  - 面板只有照片时保持极简隐藏；当同时收到图片 + 视频 / PDF / 文档时自动展开 **`全部 / 图片 / 视频 / 文档`** 筛选胶囊（带数量统计）；
  - 筛选态下批次的 **「拖出本轮全部」**、**「移出」** 与 **「回收站」** 均精准作用于当前筛选结果；新文件抵达其他分类时自动切回「全部」，绝不漏看。
- **iPhone 实况照片（Live Photo）双向自动折叠**：
  - 同目录、同前缀的 `.HEIC`/`.JPG` 与短 `.MOV`（≤ 30 MB、15 秒内，无论谁先到达）自动合为一张带 **`LIVE`** 徽标的卡片；
  - 主点击/拖拽仍保持秒复制高清图与拖出兼容 JPG；右键支持 **「复制实况视频 (.MOV)」**、**「播放实况视频」** 与 **「展开为独立卡片」**（展开状态跨重启持久保留）；
  - 移出面板与移入回收站均安全联动伴生 `.MOV`，且可在 **设置 → 自动折叠实况照片** 随时开关。
- **一键系统原生快速预览（保持单击 0 延迟秒复制）**：
  - 单击卡片依然零延迟立即复制；通过 **视频缩略图居中 ▶ 播放按钮**、**卡片悬停预览图标** 或 **右键「用默认应用打开」** 后台异步唤起系统默认应用预览；
  - 强制采用**本地固定盘符 + 父目录符号链接检查 + 严格安全预览白名单**（仅允许已知安全图片/视频/音频与无宏文档），彻底阻断 UNC、NTFS ADS 与各类可执行/脚本/宏文件。
- **细节与体积坚守**：
  - 卡片悬停时自动隐藏左上角独立 Pin 徽章，消除双 Pin 冗余并释放顶栏空间；
  - 全部 4 大新特性 + 安全加固完成后，超轻量版实测仅 **`~0.74 MB`**（零新增 NuGet 或第三方原生 DLL），自动化测试提升至 **325 项全绿**。

---

## 下载选择指南（Windows 11 x64）

| 发布包 | 体积 | 推荐人群 |
| :--- | :---: | :--- |
| **`LocalSendShelf-v1.1.0-win-x64-portable.zip`** | ~67 MB | **绝大多数用户推荐（含 Win11 ARM64 转译）**：自包含 `.NET 10` 运行时，解压双击即用 |
| **`LocalSendShelf-v1.1.0-win-x64-lightweight.zip`** | ~0.74 MB | **开发者 / 进阶推荐**：需本机已装 x64 `.NET 10 Desktop Runtime` |
| **`SHA256SUMS.txt`** | < 1 KB | 纯净无 BOM UTF-8 校验清单，支持 `Get-FileHash` 与 `sha256sum -c` 直接核验 |

> **SmartScreen 提示**：开源免费软件暂未购置商业代码签名证书。若首次运行时弹出蓝色的 Windows SmartScreen 提示窗，点击 **「更多信息」→「仍要运行」** 放行一次即可。

---

## English Summary

### What's New in v1.1.0

- **Zero-Bloat Video Duration & PDF Page Badges**: Video cards show duration badges (`0:32`, `1:05:12`) via Windows Shell `IShellItem2` with a streaming ISO BMFF `mvhd` fallback; PDF cards display page counts (`12p`) using bounded stream scanning — zero FFmpeg or PDFium bloat, and badges yield cleanly while the `✓ Copied` pill is visible.
- **Smart On-Demand Category Filter Pills**: Stays completely hidden when only photos are present. When mixed file types arrive, compact filter pills (`All / Photos / Videos / Docs`) appear with live counts; batch Drag-All / Remove / Recycle scope strictly to visible filtered items, and cross-category arrivals automatically reset to `All`.
- **iPhone Live Photo Auto-Folding**: Automatically pairs matching `.HEIC`/`.JPG` stills with short `.MOV` companions (≤ 30 MB, within 15s, in either arrival order) into a single `LIVE` card. Right-click to copy/play the companion video or split into separate cards (persisted across restarts), with an optional toggle in Settings.
- **Instant Native Preview (Zero Copy Delay)**: Single-click copy stays instant (0 ms delay). Open files safely in their Windows default app via the clickable video ▶ overlay, hover preview button, or context menu — launched off the UI thread and protected by a strict local-drive, reparse-point-free, macro-free media/document allowlist.
- **Still Tiny & 100% Offline**: Zero network requests, zero telemetry, zero added NuGet packages, `~0.74 MB` lightweight archive, backed by 325 passing automated tests.

### Download Guide (Windows 11 x64)

| Package | Size | Recommended For |
| :--- | :---: | :--- |
| **`LocalSendShelf-v1.1.0-win-x64-portable.zip`** | ~67 MB | **Most users (including Win11 ARM64 via Prism)** — self-contained `.NET 10` runtime, unzip and run |
| **`LocalSendShelf-v1.1.0-win-x64-lightweight.zip`** | ~0.74 MB | **Developers** — requires x64 `.NET 10 Desktop Runtime` already installed |
| **`SHA256SUMS.txt`** | < 1 KB | UTF-8 no-BOM checksums for `Get-FileHash` or `sha256sum -c` |

```powershell
Get-FileHash .\LocalSendShelf-v1.1.0-win-x64-portable.zip -Algorithm SHA256
```

> **SmartScreen Note**: LocalSend Shelf is an unsigned indie open-source app. If Windows SmartScreen appears on first launch, click **More info → Run anyway** once.
