# 代码与资源来源

Cost-bar Plus v1.0.0 在 [ArknightsCostBarRuler](https://github.com/ZeroAd-06/ArknightsCostBarRuler/tree/70d3826298927ba15d6145b0bd92dca8b62fa603) 的基础上修改。该版本的校准菜单展示馋老呸_1203 (Bilibili) 与基维鸡尾酒 (Bilibili) 的署名。上游作者为 Z_06，原始版权信息和 MIT 文本见 [LICENSE](LICENSE)。本项目的版本号与底层计时器的版本号分开维护。

| 内容 | 来源及随附材料 |
| --- | --- |
| 战斗计时、捕获和离线测试数据 | 上述 Rust 上游。保留其 LICENSE、依赖锁文件、图标说明以及测试所需的校准样本。修改了界面、计时补偿、状态识别、进程通信和本地化。 |
| Material Symbols、Minicap、模拟器截图控制器相关材料、Bender 字体 | 上游附带的许可文本在源码的 timer/LICENSES 中。构建后同一目录复制到程序根目录的 LICENSES。 |
| 数字和中文 | [Lilita One](https://github.com/google/fonts/tree/main/ofl/lilitaone) 与 [Resource Han Rounded](https://github.com/CyanoHao/Resource-Han-Rounded/releases/tag/v0.990)。派生字体 RulerDigits、Ruler Rounded SC 的改动说明与两份 OFL 文本和字体同目录，位于源码 timer/crates/ruler-app/assets/fonts，构建后为 fonts。 |
| 计时窗背景与应用图标 | 星空背景为本项目生成的静态插图，文件名为 timer-galaxy.png。WinForms 应用图标生成代码在 tools/Icon.cs。 |
| C++ 头文件 | [ONNX Runtime C API](https://github.com/microsoft/onnxruntime/tree/v1.19.0/include/onnxruntime/core/session)，头文件接口版本 19，见 native/LICENSE-onnxruntime.txt。 |
| 默认 CPU 运行库 | [Microsoft.ML.OnnxRuntime 1.22.1](https://www.nuget.org/packages/Microsoft.ML.OnnxRuntime/1.22.1)。从固定版本 NuGet 包提取 Win-x64 DLL、LICENSE 和 ThirdPartyNotices.txt。为兼容原有加载路径，主 DLL 在输出目录使用 onnxruntime_maa.dll 文件名。 |
| 中文识别模型及字表 | [MaaCommonAssets 的 PP-OCRv6 small](https://github.com/MaaXYZ/MaaCommonAssets/tree/dabcd4681ac990dc4361de26416d986abd80e4aa/OCR/ppocr_v6/small)。保留资源仓库的许可文本 native/LICENSE-MaaCommonAssets.txt。模型上游还可参阅 [PaddleOCR](https://github.com/PaddlePaddle/PaddleOCR)。 |
| 原版运行依赖 | 本地导入模式读取既有 v1.0.0 的 onnxruntime_maa.dll、DirectML.dll、rec.onnx 和 keys.txt。源码不分发这些文件。再次分发运行包前请按实际选用的版本核对各组件的许可与通知。 |

构建时下载文件的固定网址、版本与 SHA-256 见 tools/prepare-ocr.ps1。Rust 依赖版本见 timer/Cargo.lock，可使用 `cargo metadata --locked --format-version 1` 在 timer 目录查看各包的来源和许可字段。第三方资源沿用各自的许可。
