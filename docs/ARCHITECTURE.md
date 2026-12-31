# LocalSend Shelf 架构与设计说明

本文档面向开源社区读者与贡献者，说明 **LocalSend Shelf `v1.1.0`** 的模块分层、核心技术路径与本地构建方式。

---

## 1. 项目定位与设计原则

**LocalSend Shelf** 是面向 Windows 11 的轻量级 [LocalSend](https://localsend.org/) 桌面中转面板，专注于解决手机传图、录屏、PDF 与文档到电脑后的“最后一公里”取用体验。

项目坚持四条核心设计原则：

1. **纯本地离线、零联网零遥测**：应用本身不发起任何网络请求，不采集使用统计或崩溃遥测，所有探测、解码、缩略图缓存与文件操作全部在本地完成。
2. **静默不打扰**：纯系统托盘常驻、不占任务栏、不设屏幕边缘悬停触发；新文件抵达时以无焦点方式在右下角浮现，不打断当前输入，并在全屏应用或演示场景下自动免打扰。
3. **默认原文件只读**：卡片移出面板仅隐藏显示，绝不修改或删除 LocalSend 原始接收文件；手动删除或用户主动开启的定时回收均严格走 Windows 系统回收站，并跳过已钉住条目。
4. **轻量零重型原生依赖**：优先复用 Windows 11 原生系统能力（WIC、`IShellItemImageFactory`、`IFileOperation`、`SHGetKnownFolderPath`），仅在缺少系统 HEIC/HEVC 扩展时回退到纯托管解码器，保证绿色免安装与体积克制。

---

## 2. 解决方案分层

解决方案文件 `LocalSendShelf.sln` 共包含 **9 个项目**（5 个源码项目 + 4 个自动化测试项目）：

```text
LocalSendShelf.App   (入口、单实例控制与依赖组装)
  ├── LocalSendShelf.UI     (WPF Fluent 风格无焦点浮出面板、设置窗体与会话状态机)
  ├── LocalSendShelf.System (Win11 托盘、无焦点窗口定位、LocalSend 探测、监听、剪贴板/拖拽与文件安全)
  ├── LocalSendShelf.Image  (WIC 优先 + HEIC 托管兜底管线、色彩空间转换与缩略图缓存)
  └── LocalSendShelf.Core   (零 UI/Win32 依赖的领域模型、服务接口契约、常量与双语字符串)
```

| 项目名称 | 层级职责 | 核心文件 |
| :--- | :--- | :--- |
| **`LocalSendShelf.Core`** | 领域模型、抽象契约、配置结构、应用常量与中英双语资源 | `ShelfModels.cs`、`IImagePipelineService.cs`、`ISystemServices.cs`、`IShelfShellCoordinator.cs`、`AppConstants.cs`、`UiStrings.cs` |
| **`LocalSendShelf.Image`** | 图像与 HEIC 解码、EXIF 方向归正、Display P3 → sRGB 色彩转换、干净文件名 JPEG 导出与磁盘缓存复用 | `ImagePipelineService.cs`、`WicImageCodec.cs`、`HeicFallbackDecoder.cs`、`JpegMetadataCodec.cs`、`CacheFiles.cs`、`SharedRequest.cs` |
| **`LocalSendShelf.System`** | Windows 11 系统集成：LocalSend 目录自动探测、文件监听与落盘防抖、托盘图标与菜单、混合 DPI 定位、剪贴板、拖拽、Shell 缩略图、轻量视频/PDF 元数据探测与回收站安全服务 | `LocalSendDiscoveryService.cs`、`FileWatcherService.cs`、`WindowIntegrationService.cs`、`TrayService.cs`、`ClipboardService.cs`、`DragDropService.cs`、`FileSafetyService.cs`、`MediaMetadataProbe.cs`、`JsonSettingsStore.cs` |
| **`LocalSendShelf.UI`** | WPF 深色 Fluent 浮出面板、卡片列表与批量多选拖拽、设置窗体、会话队列状态机与 Shell 调度协调 | `ShelfWindow.xaml/.cs`、`SettingsWindow.xaml/.cs`、`ShelfSession.cs`、`ShelfShellCoordinator.cs`、`WindowTheme.cs`、`Fluent.xaml` |
| **`LocalSendShelf.App`** | 应用生命周期入口、单实例互斥锁、全局服务装配与清单配置 | `App.xaml/.cs`、`app.manifest` |
| **`LocalSendShelf.Core.Tests`** | 核心模型、常量与契约行为单元测试 | `CoreContractTests.cs` |
| **`LocalSendShelf.Image.Tests`** | WIC / HEIC 兜底解码、缩略图、方向与色彩管线测试 | `ImagePipelineServiceTests.cs` |
| **`LocalSendShelf.System.Tests`** | 文件监听、设置持久化、双语服务、媒体元数据与安全打开、Windows 集成与回收站安全熔断测试 | `FileSafetyTests.cs`、`FileWatcherTests.cs`、`MediaMetadataAndOpenTests.cs`、`SettingsTests.cs`、`WindowsIntegrationTests.cs`、`BilingualServiceTests.cs` |
| **`LocalSendShelf.UI.Tests`** | 面板会话状态机、钉住/隐藏/批量交互与协调器逻辑测试 | `ShelfSessionTests.cs`、`ShelfShellCoordinatorTests.cs` |

---

## 3. 关键技术路径

### 3.1 Win11 无焦点托盘窗体与混合 DPI 贴边定位

- **无焦点弹出**：`ShelfWindow` 与 `WindowIntegrationService` 结合 `WS_EX_NOACTIVATE` 等窗口样式，在新文件滑出时保持不抢占当前前台窗口的输入焦点；同时在弹出后设置短时防误触保护期，并支持触控板轻点外部自然收起。
- **纯托盘常驻与全屏免打扰**：由 `TrayService` 管理通知区域图标与同风格深色右键菜单，应用不出现在任务栏与 `Alt+Tab` 切换列表中；通过全屏状态检测在游戏、全屏视频或演示模式下静默压制自动弹窗。
- **跨屏混合 DPI 精准定位**：按托盘图标所在显示器的真实物理像素工作区计算停靠位置，并在窗体显示后执行二次 DPI 坐标校准，确保多显示器不同缩放比例下仍稳稳贴边。

### 3.2 LocalSend 配置自动探测与文件监听

- **多发行形态探测**：`LocalSendDiscoveryService` 自动扫描并解析标准安装版、绿色便携版及 Microsoft Store（MSIX）版 LocalSend 的本地配置文件，识别用户自定义的接收目录。
- **迁移下载目录识别**：当 LocalSend 使用默认下载目录时，通过 Windows 原生 `SHGetKnownFolderPath`（`FOLDERID_Downloads`）读取真实系统下载路径，避免硬编码 `%USERPROFILE%\Downloads` 在下载目录迁移至非 `C:` 盘时失效。
- **落盘防抖与入列**：`FileWatcherService` 对接收目录进行监听与写入完成稳定期校验，过滤未写完的临时文件，再按顺序通知上层会话入列。

### 3.3 图像管线与 HEIC 兼容（WIC 优先 + `Openize.HEIC` 兜底）

- **常规格式**：JPEG / PNG / WebP / BMP 等静态图由 `WicImageCodec` 直接走 Windows 11 原生 WIC（Windows Imaging Component），低内存、零外部依赖。
- **HEIC 双引擎策略**：`ImagePipelineService` 优先尝试系统 WIC（充分利用已安装的微软 HEIF/HEVC 扩展）；当系统缺少扩展导致 WIC 无法解码时，自动无缝回退到纯托管的 `HeicFallbackDecoder`（基于 `Openize.HEIC`）。
- **缩略图加速与色彩准确**：
  - 优先提取 HEIC 容器内嵌的 `thmb` 缩略图，实现卡片秒开；
  - 支持苹果 `grid` 瓦片通过 `iref/dimg` 继承主图色彩配置，并结合 7 字节 `nclx` 校验区分 SDR 与色域，将 Display P3 正确转换为标准 sRGB；
  - 统一处理 EXIF 方向旋转（竖拍自动摆正），导出兼容 JPG 时使用独立子目录保留干净的原始文件名（不拼接哈希尾缀），并通过 `SharedRequest` 避免并发重复解码。

### 3.4 视频、PDF、Live Photo 折叠与零重型依赖直拖

- 针对 `.mp4` / `.mov` / `.pdf` 及各类办公文档、压缩包，`FileSafetyService` 直接调用 Windows Shell COM 接口 `IShellItemImageFactory` 提取系统原生缩略图或高清文件类型图标，`MediaMetadataProbe` 复用 `IShellItem2`（附流式 ISO BMFF `mvhd` 兜底）与有界 PDF 页数解析提供时长和页数角标，全程零 FFmpeg / PDFium 原生依赖。
- 面向 iPhone Live Photo，`ShelfSession` 支持同目录同前缀 `.HEIC`/`.JPG` 与短 `.MOV`（≤ 30 MB、15 秒内）双向自动折叠为 `LIVE` 卡片，支持按需筛选胶囊、右键复制/播放伴生视频、持久化拆分与联动安全回收。
- 通过 `DragDropService` 与 `ClipboardService` 复用标准 `CF_HDROP` 数据对象实现零拷贝整批直拖；默认应用预览采用**本地固定盘符 + 父目录符号链接检查 + 安全媒体/无宏文档白名单**并在后台线程异步拉起，彻底隔离可执行与脚本文件。

### 3.5 原文件只读底线与回收站 `NukeOnDelete` 安全熔断

- **默认只读**：关闭或移出面板卡片仅影响内存/界面状态，绝不触碰磁盘原件。
- **现代回收站接口与卷级熔断**：在 `FileSafetyService` 中，用户主动触发的“移至回收站”或可选开启的定时回收均通过 COM `IFileOperation` 强制启用回收站模式；执行前会先读取对应磁盘卷的注册表项 `BitBucket\Volume\{GUID}\NukeOnDelete`——若该磁盘禁用了回收站（配置为直接永久删除），程序立即静默熔断中止，绝不弹窗确认、绝不退化为永久删除。
- **定时回收多重校验**：可选的定时回收严格限定在当前授权接收目录内，自动跳过已钉住（Pin）条目，并在回收前再次核对 NTFS 文件身份、文件大小与修改时间，防止误删同名替换文件。

---

## 4. 本地构建与测试

### 环境要求

- Windows 11 (x64)
- [.NET 10 SDK](https://dotnet.microsoft.com/download)

### 常用命令

```powershell
# 1. Release 构建整个解决方案
dotnet build LocalSendShelf.sln -c Release

# 2. 运行全部 4 个测试项目（Core / Image / System / UI）
dotnet test LocalSendShelf.sln -c Release --no-build

# 3. 打包发布轻量版 + 便携版 ZIP 及无 BOM SHA256SUMS.txt（输出至 publish/ 目录）
.\scripts\publish-portable.ps1 -Version 1.1.0 -All
```

### 运行期本地数据目录

- 本地配置、日志与转换缓存均存放在 `%LOCALAPPDATA%\LocalSendShelf`，卸载时删除程序目录及该目录即可完全清理，不改动任何已接收的原始文件。
