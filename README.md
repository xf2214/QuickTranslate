# QuickTranslate

[![ci](https://github.com/xf2214/QuickTranslate/actions/workflows/ci.yml/badge.svg)](https://github.com/xf2214/QuickTranslate/actions/workflows/ci.yml)
[![License: MIT](https://img.shields.io/badge/License-MIT-blue.svg)](LICENSE)

> **鼠标指向屏幕上的任何文字，按一下快捷键，原地出翻译。**
>
> 不选中、不复制、不切窗口。

[English](./README.en.md)

***

## 你是否也遇到过？

- 📄 看英文论文 / PDF，文字**根本选不中、复制不了**？

- 🎞️ 视频字幕、软件界面、图片里的英文，只能一个字母一个字母手敲去查？

- 🔁 复制 → 切到翻译网页 → 粘贴 → 看结果 → 切回来…… 一天重复几十次，思路全断？

- ☁️ 用在线截图翻译，又担心**整个屏幕内容被上传到云端**？

QuickTranslate 的解法只有一步：**鼠标指上去，按一下。**

![单词翻译](assets/screenshots/word-demo.png)

***

## 三个快捷键，覆盖所有场景

|        快捷键        | 场景   | 效果               |
| :---------------: | ---- | ---------------- |
|    **Alt + 1**    | 查单词  | 小卡片：音标 + 词性 + 释义 |
|  **Alt + 2**（点按）  | 翻段落  | 自动识别整段，流式输出译文    |
| **长按 Alt + 2 拖动** | 选哪翻哪 | 手动框选任意行范围，松开即翻   |
|      **Esc**      | —    | 取消操作 / 关闭浮窗      |

***

## 功能一览

### 🔤 单词模式 —— 读文献时的生词，指一下就够

鼠标悬停在单词上按 **Alt + 1**，本地 OCR 识别后弹出小卡片：音标、词性、中文释义、复制按钮。命中本地词典时顶部显示绿色「词典」标签，**零网络、毫秒级响应**，完全不打断阅读节奏。

![单词模式：论文中查 Transformer](assets/screenshots/word-paper-demo.png)

### 📑 文本块模式 —— 整段翻译，流式呈现

把鼠标放在段落里按 **Alt + 2**，程序自动把整段「生长」出来并框选，下方弹出译文卡片。在线翻译时先显示「正在翻译…」加载提示，随后**译文流式逐段输出**：

![翻译中：流式输出加载指示](assets/screenshots/loading-demo.png)

完成后卡片内**上方译文、下方原文**对照展示，可一键复制、点击外部自动关闭，弹窗全程不抢焦点：

![文本块翻译结果](assets/screenshots/block-mode-demo.png)

### ✋ 拖选模式 —— 自动选不准？范围自己定

自动段落识别不合心意时，**长按 Alt + 2 向下拖**：虚线选区随鼠标逐行实时扩展，想选几行选几行，松开即翻译。超出初始截屏范围会自动扩大识别区域，长段落也能一次翻完。

### ⚙️ 设置窗口 —— 一次配置，永久生效

托盘右键打开设置。顶部状态栏实时显示 **OCR 引擎可用性、热键注册状态、程序版本**：

![设置：翻译服务](assets/screenshots/settings-engine.png)

- **翻译服务**：任意 OpenAI 兼容端点（DeepSeek / 智谱 / Moonshot / 本地 Ollama…），填 API 地址 + 模型名；支持按服务配置 API Key、流式和 temperature，带「测试连接」一键验证；Key 经 **DPAPI 加密存储，绝不明文落盘**

- **翻译与显示**：目标语言、翻译质量三档（**Fast 速度优先 / Balanced 均衡 / Best 最佳质量**）、弹窗显示样式（详细 / 简洁）

![设置：选项与性能](assets/screenshots/settings-general.png)

- **选项**：开机启动、启用朗读、点击外部自动关闭弹窗、Debug 日志

- **性能**：**核显加速（AMD/Intel DirectML）**——OCR 可用 GPU 推理提速，失败自动回退 CPU，无需手动切换

- **全局热键**：点「录制」直接按新组合即可改键，实时显示可用状态

***

## 为什么是 QuickTranslate？

|     <br />    | <br />                                        |
| :-----------: | --------------------------------------------- |
|    ⚡ **快**    | 本地词典和多级缓存命中时零网络请求；实测范围见性能基准                |
| 🧠 **本地 OCR** | PP-OCRv6 全链路在本机推理，离线也能识别；可选核显加速（DirectML）     |
|   🔒 **真隐私**  | 截图只在内存、用完即毁；只上传识别出的文字；Key 用 Windows DPAPI 加密  |
|  🧩 **模型自由**  | 不被任何厂商绑定，OpenAI 兼容端点随便换                       |
|   🪶 **轻量**   | 无主窗口托盘常驻，按需执行识别；内存取决于加载的 OCR 模型                 |
| 🖥️ **高分屏友好** | PerMonitorV2，多显示器 / 125% / 150% / 200% 缩放定位精准 |

***

## 快速开始

### 方式一：下载即用

到 [Releases](https://github.com/xf2214/QuickTranslate/releases) 下载最新 `win-x64` 压缩包，解压运行 `QuickTranslate.App.exe` 即可（自带模型与词典，无需安装 .NET）。

### 方式二：源码构建

```powershell
# 需要 Windows 10/11 x64 + .NET 10 SDK
.\scripts\download-v6-final.ps1
dotnet build QuickTranslate.sln
dotnet run --project src/QuickTranslate.App
```

### 首次使用：配置翻译引擎

托盘右键 → **设置** → 翻译引擎卡片 → 填入你的 OpenAI 兼容端点（Base URL / Model / API Key）→ 保存。完成，开始指哪译哪。

<details>
<summary><b>🛠️ 技术细节（点击展开）：工作原理 / 技术栈 / 项目结构</b></summary>

### 工作原理

```text
热键 (Alt+1 / Alt+2 点按 / 长按拖动)
   → 协调器（Word / Block InteractionCoordinator）
   → 以鼠标为中心截屏（物理像素，仅内存 GDI BitBlt，不落盘）
   → PP-OCRv6 ONNX 本地识别（det → cls → rec → CTC 解码）
   → 单词命中 / 段落生长 / 拖动行过滤
   → 无焦点选择框（WS_EX_NOACTIVATE）
   → 翻译路由（L1 内存 LRU → ECDICT 本地词典 → L2 SQLite → 在线 Provider）
   → 弹窗展示（自动定位 + 尺寸自适应 + SSE 流式 + 可选朗读）
```

### 技术栈

| 层        | 技术                                                                |
| -------- | ----------------------------------------------------------------- |
| 语言 / 运行时 | C# / .NET 10 (`net10.0-windows`)                                  |
| UI       | WPF + Win32 P/Invoke（无焦点弹窗、全局热键、长按检测）                             |
| OCR      | PP-OCRv6 + ONNX Runtime（Session 常驻预热；可选 DirectML 核显加速，失败自动回退 CPU） |
| 缓存       | 内存 LRU (1000 项) + SQLite L2（SHA-256 索引，WAL）                       |
| 词典       | ECDICT-lite（用户 overlay → 50 万条 packed 词典；OCR 使用无结果对象的成员查询）                        |
| 翻译       | `ITranslationProvider` 抽象：自定义 OpenAI SSE 流式 / Qwen-MT             |
| 密钥       | Windows DPAPI CurrentUser + entropy.dat                           |
| 日志       | Serilog 分级过滤（默认不记录原文）                                             |
| 测试       | xUnit；GitHub Actions CI（Windows 应用测试 + Linux 核心测试；真实模型另行验证）       |

### 解决方案结构

| 项目                                  | 职责                                     |
| ----------------------------------- | -------------------------------------- |
| `src/QuickTranslate.Core`           | 领域抽象、物理/DIP 几何强类型、AppSettings          |
| `src/QuickTranslate.Platform`       | Win32 互操作：截屏、热键、PerMonitor DPI、窗口样式    |
| `src/QuickTranslate.Infrastructure` | OCR 引擎、翻译 Provider、词典/缓存、模型下载、DPAPI 存储 |
| `src/QuickTranslate.App`            | WPF UI、协调器、弹窗定位与尺寸估算                   |
| `src/QuickTranslate.TextToSpeech`   | Windows SAPI 朗读                        |
| `benchmarks/` `tests/`              | 性能基准 / xUnit 单元与集成测试                   |

### 性能基准

下表为历史 **Mock OCR + 离线翻译** 基线，不代表加载真实 ONNX 模型后的内存或端到端识别延迟。
本轮词典加载、成员查询和 CTC 解码实测见 [2026-10-26 热路径基准](docs/benchmark-results/2026-10-26-hot-paths.md)。

| 指标       |                 P50 |                 P95 |
| -------- | ------------------: | ------------------: |
| 空闲内存     |           \~24.8 MB |           \~25.2 MB |
| 空闲 CPU   |               0.00% |               0.10% |
| 按键 → 选择框 |            \~110 ms |            \~110 ms |
| 缓存读写     | \~141 µs / \~113 µs | \~277 µs / \~138 µs |

### 隐私与安全

- 截图仅存于内存，OCR 完成立即释放，**默认不落盘**

- 云端只接收识别后的**文本**，**绝不发送屏幕图像**

- API Key 按服务和 API 地址使用 DPAPI CurrentUser 加密保存。远程服务和有鉴权的服务须使用 HTTPS。升级后请在设置中为各服务重新输入一次旧版保存的 API Key。

- 日志默认只含耗时、长度、错误码等非内容指标

### 模型资产

默认模型为 **PP-OCRv6 Small**。`assets/models/version.json` 指定检测、识别与字典文件的来源和 SHA-256。下载时会保留匹配的文件，校验完整模型后再替换原文件。方向分类器可选。模型缺失时，从发布包恢复文件或下载模型后重启应用。

在源码目录运行：

```powershell
.\scripts\download-v6-final.ps1
```

### 运行测试（Windows）

CI 不下载大型 ONNX 资产，运行不依赖真实模型的测试：

```powershell
dotnet test QuickTranslate.sln -c Release --filter "FullyQualifiedName!~RealOcrRecognitionTests&Category!=Model"
```

无 WPF 的核心回归可在 Linux / Windows 运行（直接引用生产项目并链接原测试，不复制业务实现）：

```sh
dotnet test tests/QuickTranslate.Engine.Tests/QuickTranslate.Engine.Tests.csproj -c Release -p:EnableWindowsTargeting=true
```

下载模型后，在项目根目录另行运行模型完整性与真实识别测试。此时请清除 `QUICKTRANSLATE_DISABLE_DEV_MODEL_PATHS` 环境变量，以允许引擎读取开发目录中的模型：

```powershell
Remove-Item Env:QUICKTRANSLATE_DISABLE_DEV_MODEL_PATHS -ErrorAction SilentlyContinue
dotnet test QuickTranslate.sln -c Release --filter "Category=Model|FullyQualifiedName~RealOcrRecognitionTests"
```

用同一套本地模型快速测量预览与最终选框：

```powershell
dotnet run --project benchmarks/QuickTranslate.Benchmarks -c Release -- fast
```

预览、单词最终选框和段落最终选框各自报告 P50、P95 和成功次数。测试使用合成画面和实际 OCR，不含系统热键、WPF 绘制或云端请求耗时。没有成功样本时显示 `N/A`。

</details>

***

## 文档

- [QuickTranslate\_Agent\_Project\_Spec\_v0.1.md](QuickTranslate_Agent_Project_Spec_v0.1.md) — PRD + 系统设计 + 接口契约

- [docs/ocr-models-and-custom-llm.md](docs/ocr-models-and-custom-llm.md) — OCR 模型来源与自定义大模型接入

- [docs/optimization-2026-10-26.md](docs/optimization-2026-10-26.md) — OCR 方案比较、本轮优化决策与验证边界

- [docs/superpowers/specs/2026-08-27-block-drag-design.md](docs/superpowers/specs/2026-08-27-block-drag-design.md) — 长按拖选设计稿

- [docs/benchmark-results/](docs/benchmark-results/) — 性能基准报告

- [docs/per-monitor-dpi-test-guide.md](docs/per-monitor-dpi-test-guide.md) — 高 DPI 测试指引

## 许可与致谢

- 本仓库代码按 [MIT License](LICENSE) 开源

- 第三方组件许可见 [LICENSES.txt](LICENSES.txt)：PP-OCRv6 模型权重 (Apache-2.0)、ONNX Runtime (MIT)、ECDICT 词典、.NET Runtime、xUnit 等

