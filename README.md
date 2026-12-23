<p align="center">
  <img src="assets/icons/QuickTranslate.png" width="80" height="80" alt="QuickTranslate 应用图标">
</p>

<h1 align="center">QuickTranslate</h1>

<p align="center">
  <strong>鼠标指向屏幕文字，按快捷键，就地看翻译。</strong><br>
  Windows 10 / 11 x64 · 本地 OCR · 托盘常驻
</p>

<p align="center">
  <a href="https://github.com/xf2214/QuickTranslate/releases/latest"><strong>下载 Windows x64</strong></a>
  &nbsp;·&nbsp; <a href="#快速开始">快速开始</a>
  &nbsp;·&nbsp; <a href="#默认快捷键">快捷键</a>
  &nbsp;·&nbsp; <a href="README.en.md">English</a>
</p>

<p align="center">
  <a href="https://github.com/xf2214/QuickTranslate/actions/workflows/ci.yml?query=branch%3Amaster"><img src="https://github.com/xf2214/QuickTranslate/actions/workflows/ci.yml/badge.svg?branch=master" alt="master 分支 CI"></a>
  <a href="LICENSE"><img src="https://img.shields.io/badge/License-MIT-blue.svg" alt="MIT 许可"></a>
</p>

适合阅读论文和 PDF、查看视频字幕，或翻译图片和软件界面里的文字。内置约 50 万条英汉词条。词典或翻译缓存命中时，可以离线出结果。

[![在网页上指向 through，弹窗显示音标、词性和中文释义](assets/screenshots/word-demo.png)](assets/screenshots/word-demo.png)

## 快速开始

1. 打开 [最新发布](https://github.com/xf2214/QuickTranslate/releases/latest)，在 **Assets** 下下载文件名以 `-win-x64.zip` 结尾的压缩包。
2. 完整解压，运行 `QuickTranslate.App.exe`。发布包内含 .NET 运行时、OCR 模型和英汉词典。应用启动后可在系统托盘找到。
3. 把鼠标移到英文单词上，按 **Alt + 1** 试用本地词典。

**启用在线翻译。** 右键托盘图标，打开 **设置 → 翻译服务**。

1. 填写 OpenAI 兼容 API 地址和 API Key。连接无需鉴权的本地服务时，关闭 **使用 API Key 鉴权**。
2. 点击 **获取模型**，选择支持对话的模型。服务不提供列表时可手动输入模型 ID。
3. **推理强度** 可保留 **服务默认**，或选择模型支持的档位。点击 **测试连接**，成功后点击 **保存设置**。

如果旧版使用其他翻译接口，请在此确认地址、模型和鉴权设置后保存。原接口的密钥不会自动转用。

远程或需鉴权的服务须使用 HTTPS。 [接入说明](docs/ocr-models-and-custom-llm.md)

从旧版升级到 v1.3 时，需要为已配置的翻译服务重新输入一次旧版保存的 API Key。 [发布说明](https://github.com/xf2214/QuickTranslate/releases/tag/v1.3.0)

## 默认快捷键

| 操作 | 效果 |
| --- | --- |
| <kbd>Alt</kbd> + <kbd>1</kbd> | 查询鼠标下的单词，查看释义及可用的音标、词性 |
| 点按 <kbd>Alt</kbd> + <kbd>2</kbd> | 自动选取鼠标所在段落并翻译 |
| 按住 <kbd>Alt</kbd> + <kbd>2</kbd> 并移动鼠标 | 按行调整选区，松开快捷键后翻译 |
| <kbd>Esc</kbd> | 取消当前操作或关闭浮窗 |

在 **设置 → 全局热键** 可重新录制快捷键。启用 **滑动选区** 后，文本块模式改为按住快捷键移动鼠标自由框选矩形，松开快捷键即翻译。

## 段落翻译

译文在原应用旁的浮窗里显示，可复制译文、展开查看 OCR 原文。使用支持流式输出的 OpenAI 兼容服务并启用流式时，译文会随返回结果逐步显示。

[![网页中的英文段落被框选，旁边的浮窗显示中文译文](assets/screenshots/settings-general.png)](assets/screenshots/settings-general.png)

<sub>截图展示了实际操作，浮窗样式随版本更新。</sub>

## 本地识别与隐私

- **本地 OCR。** PP-OCRv6 Small 在本机按需识别鼠标附近的文字。可选 DirectML 加速，加速不可用时自动回退 CPU。
- **按需联网。** 本地词典和缓存命中时无需发起翻译请求。调用在线服务时仅发送待翻译的文字及必要的文本上下文。截图仅在本机内存中处理。
- **密钥保护。** API Key 使用 Windows DPAPI 加密，并与服务及其 API 地址绑定。默认日志记录耗时、长度和错误码等诊断信息。

## 开发与文档

- [项目规范与验收标准](QuickTranslate_Agent_Project_Spec_v0.1.md)
- [OCR 模型与自定义翻译服务](docs/ocr-models-and-custom-llm.md)
- [真实 CPU OCR 性能报告](docs/benchmark-results/2026-11-28-execution-performance.md) · [全部基准](docs/benchmark-results/)
- [OCR 优化记录](docs/optimization-2026-10-26.md) · [拖选设计](docs/superpowers/specs/2026-08-27-block-drag-design.md) · [多显示器与高 DPI 测试指引](docs/per-monitor-dpi-test-guide.md)
- [反馈问题](https://github.com/xf2214/QuickTranslate/issues)

<details>
<summary>源码构建、架构与测试</summary>

### 源码构建

使用 Windows 10 / 11 x64 和 .NET 10 SDK，从仓库根目录运行。

```powershell
.\scripts\download-v6-final.ps1
dotnet build QuickTranslate.sln
dotnet run --project src/QuickTranslate.App
```

模型下载器按 [模型清单](assets/models/version.json) 校验文件。模型缺失时，可从发布包恢复文件或执行下载脚本，然后重启应用。

### 工作原理

```text
全局热键 → 读取可用的已选文本，或按需截图并执行本地 OCR
         → 定位单词或文本块 → 本地词典 / 缓存 / 在线翻译 → 结果浮窗
```

| 项目 | 职责 |
| --- | --- |
| [App](src/QuickTranslate.App/) | WPF 窗口、托盘、交互协调、浮窗布局 |
| [Core](src/QuickTranslate.Core/) | 领域抽象、坐标、OCR 分段、选项模型 |
| [Infrastructure](src/QuickTranslate.Infrastructure/) | ONNX Runtime OCR、翻译服务、ECDICT 词典、内存 LRU 和 SQLite 缓存、DPAPI 存储 |
| [Platform](src/QuickTranslate.Platform/) | Win32 截图、全局热键、多显示器 DPI 适配与窗口样式 |
| [TextToSpeech](src/QuickTranslate.TextToSpeech/) | Windows SAPI 朗读 |
| [benchmarks](benchmarks/) · [tests](tests/) | 性能基准与 xUnit 回归测试 |

### 测试与基准

```powershell
# Windows CI 使用不需要外部 OCR 模型的测试
dotnet test QuickTranslate.sln -c Release --filter "FullyQualifiedName!~RealOcrRecognitionTests&Category!=Model"
# 无 WPF 的核心测试也可在 Linux 上运行
dotnet test tests/QuickTranslate.Engine.Tests/QuickTranslate.Engine.Tests.csproj -c Release -p:EnableWindowsTargeting=true
# 下载模型后，另行运行模型完整性与真实识别测试
Remove-Item Env:QUICKTRANSLATE_DISABLE_DEV_MODEL_PATHS -ErrorAction SilentlyContinue
dotnet test QuickTranslate.sln -c Release --filter "Category=Model|FullyQualifiedName~RealOcrRecognitionTests"
# 使用本机模型测量预览与最终选框耗时
dotnet run --project benchmarks/QuickTranslate.Benchmarks -c Release -p:Platform=x64 -- fast
```

选框基准使用合成画面和真实 OCR。计时截止于选框回调，范围见 [测量方法与原始数据](docs/benchmark-results/2026-11-28-execution-performance.md)。

</details>

## 许可

代码采用 [MIT 许可](LICENSE)。PP-OCRv6、ONNX Runtime、ECDICT 等组件的许可及致谢见 [第三方声明](LICENSES.txt)。
