# LocalSend Shelf

面向 **Windows 11** 的轻量级开源桌面图片中转助手，配合 [LocalSend](https://localsend.org/) 使用。

当 iPhone 拍照或截图通过 LocalSend 传至电脑时，LocalSend Shelf 在桌面右下角**不抢焦点**地滑出精致缩略图架——**点一下直接复制**、**按住直接拖进微信 / AI 网页 / 文档**，用完自然收起。

---

## 核心体验

- **不打扰桌面**：纯托盘常驻不占任务栏，单击右下角青绿雷达图标唤出（绝无屏幕边缘误触）；新图到达滑出不打断当前打字；全屏看视频/游戏/演示自动免打扰。
- **开箱解决苹果 HEIC 兼容**：内置 `Magick.NET` (`libheif`/`libde265`)，**无需付费购买微软商店 HEVC 扩展**；自动摆正竖拍方向并还原 sRGB 色彩，拖出即用。
- **极简高效交互**：
  - **单击照片卡片**：直接复制到剪贴板，去微信 / ChatGPT / Claude / 网页按 `Ctrl+V` 即可贴图；
  - **按住卡片拖动**：直接拖出兼容图片；
  - **同轮多图整批拖出**：一次传多张照片时，按住「拖出本轮全部 (N)」即可全部拖走。
- **原图安全底线**：
  - 默认只读不删原图；内置**「定时从面板移出（仅隐藏，不删原图）」**与重启恢复未过期照片；
  - 手动或可选开启的定时原图清理均走 Windows 现代 `IFileOperation` 严格移入系统回收站（带二次确认、目录绑定授权、文件大小与修改时间复核、跳过已钉住照片）。

---

## 快速上手（普通用户）

1. 在 GitHub Releases 下载最新 `LocalSendShelf-v*-win-x64-portable.zip`（自带完整运行环境，纯净 Windows 11 解压即用，无需另装运行库）。
2. 解压到任意目录，双击 `LocalSendShelf.exe`。
3. 软件会常驻在右下角系统托盘（青绿圆形雷达图标），并自动识别你的 LocalSend 接收目录。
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

# 一键打出纯净 Win11 x64 绿色便携 ZIP 包与 SHA-256 校验值
.\scripts\publish-portable.ps1 -Version 0.2.0
```

---

## 项目文档

- [00-collaboration-guide.md](docs/00-collaboration-guide.md) — 协作与通俗沟通规范
- [01-prd.md](docs/01-prd.md) — 产品需求与 6 条体验红线
- [02-adr-tech-stack.md](docs/02-adr-tech-stack.md) — 技术选型与架构决策记录
- [03-architecture-and-contracts.md](docs/03-architecture-and-contracts.md) — 模块边界与接口契约
- [04-poc-verification.md](docs/04-poc-verification.md) — 前期技术验证报告
- [05-milestones-and-acceptance.md](docs/05-milestones-and-acceptance.md) — 里程碑与验收核对表

## 开源协议与第三方声明

本项目采用 **MIT License**（见 [LICENSE](LICENSE)）。第三方组件及 `Magick.NET` 完整上游声明见 [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md) 与 [licenses/Magick.NET-Notice.txt](licenses/Magick.NET-Notice.txt)。
