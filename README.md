# LocalSend Shelf

面向 Windows 11 的轻量级开源桌面图片中转助手，配合 [LocalSend](https://localsend.org/) 使用。

当 iPhone 拍照或截图通过 LocalSend 传至电脑时，LocalSend Shelf 在桌面右下角**不抢焦点**地快速滑出缩略图架，让你直接拖入或复制粘贴到微信、AI 对话框、网页和文档，用完自然收起。

## 核心特性（MVP）

- **静默感知与目录定位**：自动定位 LocalSend 接收目录并过滤静态图片，规避写入竞态。
- **不打扰桌面体验**：纯托盘常驻不占任务栏，单击右下角托盘唤出（绝无屏幕边缘误触），自动弹出不抢焦点，用完自动收起（支持 Pin 钉住）。
- **开箱解决 iPhone HEIC 兼容**：内置 HEIC 解码与 EXIF 方向 / Display P3 色彩还原，拖出自动提供兼容图片，同时支持同轮多图**一键拖出本轮全部**。
- **社媒 / AI / 网页优先复制**：一键复制可直接 `Ctrl+V` 贴图至聊天软件与网页编辑器。
- **原文件安全边界**：内部缓存自动清理；原文件默认只读不删，手动及可选定时清理均仅移入 Windows 回收站且需显式授权。

## 技术栈

- **运行时**：.NET 8 LTS (Windows 11 x64)
- **界面框架**：WPF + Win11 DWM Fluent 材质 + Win32 P/Invoke
- **图片管线**：内置 HEIC/静态图解码与双层 LRU 缓存

## 项目文档

- [00-collaboration-guide.md](docs/00-collaboration-guide.md) — 项目协作与通俗沟通规范（Vibe Coding 指南）
- [01-prd.md](docs/01-prd.md) — 产品需求与 MVP 边界
- [02-adr-tech-stack.md](docs/02-adr-tech-stack.md) — 技术选型与架构决策记录
- [03-architecture-and-contracts.md](docs/03-architecture-and-contracts.md) — 模块边界与多 Agent 接口契约
- [04-poc-verification.md](docs/04-poc-verification.md) — 核心技术验证与跨应用兼容矩阵
- [05-milestones-and-acceptance.md](docs/05-milestones-and-acceptance.md) — 迭代计划与验收清单

## 开发环境要求

- Windows 11 (x64)
- .NET 8 SDK

## 开源协议

MIT License（第三方原生编解码依赖说明见后续 `THIRD-PARTY-NOTICES.md`）。
