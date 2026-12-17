# Cost-bar Plus

**明日方舟费用尺 · v1.0.0**  
馋老呸_1203 (Bilibili) & 基维鸡尾酒 (Bilibili)

Cost-bar Plus 在 Windows 上读取明日方舟的战斗画面，显示时间与帧数。可以在暂停时校准地图，记录干员、召唤物、道具的落点与朝向，记录技能和撤退，把确认过的操作设为 Next Step 提示轴。计时面板可用于 OBS 窗口捕获和浏览器来源。

基于 Z_06 的 [ArknightsCostBarRuler](https://github.com/ZeroAd-06/ArknightsCostBarRuler/tree/70d3826298927ba15d6145b0bd92dca8b62fa603) 修改。这里的 v1.0.0 是 Cost-bar Plus 的版本号，Rust 计时核心沿用上游包版本。

[使用说明](docs/使用说明.md) · [识别与计时](docs/识别与计时.md) · [开发与测试](docs/开发与测试.md) · [第三方材料](THIRD_PARTY.md)

## 在 Windows x64 上构建

准备 64 位 PowerShell、.NET Framework 4.8、Visual Studio 2022 或对应的 Build Tools（勾选“使用 C++ 的桌面开发”和 Windows SDK），以及 [Rust MSVC 工具链](https://rustup.rs/)。本次验证使用 Rust 1.95.0。建议在较短的路径解压，保留整个目录结构。

从仓库根目录执行以下命令，第一次运行需要下载 Cargo 依赖、中文识别模型和 ONNX Runtime。

```powershell
.\build.ps1 -Test
```

成功后双击 **`dist\Cost-bar-Plus\ruler-app.exe`**。保留同目录的计时核心、OCR 资源、字体和图标。只需打开这个主程序。操作记录默认关闭。

默认构建从固定版本的 MaaCommonAssets 和微软 NuGet 包获取文件，验证 SHA-256 后放入本地缓存。默认使用 CPU 运行库。已持有 v1.0.0 的开发者也可以从原版文件夹导入四个经校验的 OCR 文件，生成独立的 `dist\Cost-bar-Plus-local`。

```powershell
.\build.ps1 -OcrSource '..\Cost-bar Plus v1.0.0' -Test
```

上面的路径仅为示例，可以指向软件根目录或其中的 `maa_resource`。两种方式使用相同的识别模型和字表，运行库来源不同。详细版本及校验逻辑见 [依赖脚本](tools/prepare-ocr.ps1)。

## 源码结构

| 路径 | 内容 |
| --- | --- |
| [src](src) | C# WinForms 主程序、窗口选择、部署与技能识别、地图、对局保存和提示轴 |
| [native](native) | C++ 的 FastRec OCR 接口、ONNX Runtime 头文件和许可 |
| [timer](timer) | Rust 工作区，包含计时器、Slint 界面、捕获和分析核心、离线录制与校验工具 |
| [tests](tests) | C# 回归用例。普通测试使用合成输入，额外验证可读取自己的游戏样本 |
| [assets](assets) | OBS 本地页面、初始配置、标准校准和应用图标 |
| [tools](tools) | 固定版本依赖获取、应用图标生成代码 |

## 记录与隐私

操作记录需手动开启。录制期间，识别模块根据游戏前台窗口内的鼠标操作与画面判断部署、技能和撤退。关闭记录后，计时与提示可以继续使用。默认配置关闭遥测与调试录屏。对局 JSON 可能内嵌地图缩略图，分享提示轴或报告问题前请检查内容。

识别依赖实际采到的画面，遮挡、掉帧、非标准分辨率和过快操作都可能造成漏记或误记。测试通过数不能换算成实战识别率。

提交到 GitHub 时请保留根目录的隐藏文件、[LICENSE](LICENSE) 和各组件的许可文件。请勿提交运行目录、日志、对局记录或个人配置。
