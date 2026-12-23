<p align="center">
  <img src="assets/icons/QuickTranslate.png" width="80" height="80" alt="QuickTranslate app icon">
</p>

<h1 align="center">QuickTranslate</h1>

<p align="center">
  <strong>Point at text on your screen, press a shortcut, and read the translation in place.</strong><br>
  Windows 10 / 11 x64 · Local OCR · Runs in the system tray
</p>

<p align="center">
  <a href="https://github.com/xf2214/QuickTranslate/releases/latest"><strong>Download for Windows x64</strong></a>
  &nbsp;·&nbsp; <a href="#quick-start">Quick start</a>
  &nbsp;·&nbsp; <a href="#default-shortcuts">Shortcuts</a>
  &nbsp;·&nbsp; <a href="README.md">简体中文</a>
</p>

<p align="center">
  <a href="https://github.com/xf2214/QuickTranslate/actions/workflows/ci.yml?query=branch%3Amaster"><img src="https://github.com/xf2214/QuickTranslate/actions/workflows/ci.yml/badge.svg?branch=master" alt="CI for the master branch"></a>
  <a href="LICENSE"><img src="https://img.shields.io/badge/License-MIT-blue.svg" alt="MIT license"></a>
</p>

Use it with papers, PDFs, video subtitles, images, and app interfaces. The built-in English-to-Chinese dictionary has about 500,000 entries. Dictionary and translation cache hits work offline.

[![Looking up “through” on a webpage opens a card with pronunciation, parts of speech, and Chinese definitions](assets/screenshots/word-demo.png)](assets/screenshots/word-demo.png)

## Quick start

1. Open the [latest release](https://github.com/xf2214/QuickTranslate/releases/latest). Under **Assets**, download the ZIP whose name ends in `-win-x64.zip`.
2. Extract the whole archive and run `QuickTranslate.App.exe`. The package includes the .NET runtime, OCR models, and an English-to-Chinese dictionary. Find the app in the system tray once it starts.
3. Point at an English word and press **Alt + 1** to try the built-in dictionary.

**Set up online translation.** Right-click the tray icon and open **Settings (设置) → Translation service (翻译服务)**.

1. Enter an OpenAI-compatible API URL and key. For a local endpoint without authentication, turn off **Use API key authentication (使用 API Key 鉴权)**.
2. Click **Fetch models (获取模型)** and choose a chat model. If the service has no model list, type the model ID.
3. Leave **Reasoning effort (推理强度)** at the service default or choose a supported level. Click **Test connection (测试连接)**, then **Save settings (保存设置)**.

If you used another translation service in a previous version, review and save the endpoint, model and authentication settings. Credentials from that service are never transferred automatically.

Remote and authenticated services require HTTPS. [Provider setup guide](docs/ocr-models-and-custom-llm.md)

When upgrading to v1.3 from an earlier release, re-enter the API keys saved by the previous version. [Release notes](https://github.com/xf2214/QuickTranslate/releases/tag/v1.3.0)

## Default shortcuts

| Action | Result |
| --- | --- |
| <kbd>Alt</kbd> + <kbd>1</kbd> | Look up the word under the pointer and see its definition, pronunciation, and parts of speech when available |
| Tap <kbd>Alt</kbd> + <kbd>2</kbd> | Detect and translate the paragraph under the pointer |
| Hold <kbd>Alt</kbd> + <kbd>2</kbd> and move the pointer | Adjust the selection by line, then release the shortcut to translate |
| <kbd>Esc</kbd> | Cancel the current action or dismiss the popup |

Rebind shortcuts in **Settings → Global hotkeys (全局热键)**. Enable **Drag selection (滑动选区)** to switch block mode to a free-form rectangle. Hold the shortcut, move the pointer to draw the box, then release the shortcut to translate.

## Paragraph translation

The popup displays the translation near the source text. Copy the result or expand the recognized text for comparison. With streaming enabled on a compatible OpenAI-style endpoint, the translation appears as it arrives.

[![An English paragraph on a webpage is highlighted beside a popup containing the Chinese translation](assets/screenshots/settings-general.png)](assets/screenshots/settings-general.png)

<sub>Screenshots show the workflow. Popup appearance varies by release.</sub>

## Local recognition and privacy

- **Local OCR.** PP-OCRv6 Small recognizes text near the pointer on demand. DirectML acceleration is optional and falls back to the CPU when unavailable.
- **Network only when needed.** Dictionary and cache hits skip the translation request. Online services receive the text to translate and any required textual context. Screenshots are processed in local memory.
- **Protected keys.** Windows DPAPI encrypts API keys, which are scoped to the service and API URL. Default logs record diagnostics such as timings, lengths, and error codes.

## Development and documentation

- [Project specification and acceptance criteria](QuickTranslate_Agent_Project_Spec_v0.1.md)
- [OCR models and custom translation providers](docs/ocr-models-and-custom-llm.md)
- [Real CPU OCR performance report](docs/benchmark-results/2026-11-28-execution-performance.md) · [All benchmarks](docs/benchmark-results/)
- [OCR optimization notes](docs/optimization-2026-10-26.md) · [Drag-selection design](docs/superpowers/specs/2026-08-27-block-drag-design.md) · [Multi-monitor and high-DPI test guide](docs/per-monitor-dpi-test-guide.md)
- [Report an issue](https://github.com/xf2214/QuickTranslate/issues)

<details>
<summary>Build from source, architecture, and tests</summary>

### Build from source

Use Windows 10 / 11 x64 and the .NET 10 SDK. From the repository root, run the following commands.

```powershell
.\scripts\download-v6-final.ps1
dotnet build QuickTranslate.sln
dotnet run --project src/QuickTranslate.App
```

The downloader verifies the files against the [model manifest](assets/models/version.json). If models are missing, restore them from the release ZIP or run the download script, then restart the app.

### How it works

```text
Global shortcut → Read available selected text or capture the screen region for local OCR
                → Locate word or paragraph → Local dictionary / cache / online provider → Popup
```

| Project | Responsibility |
| --- | --- |
| [App](src/QuickTranslate.App/) | WPF windows, tray icon, interaction coordination, and popup layout |
| [Core](src/QuickTranslate.Core/) | Domain abstractions, coordinates, OCR segmentation, and settings models |
| [Infrastructure](src/QuickTranslate.Infrastructure/) | ONNX Runtime OCR, translation providers, ECDICT, in-memory LRU and SQLite caching, and DPAPI storage |
| [Platform](src/QuickTranslate.Platform/) | Win32 screen capture, global hotkeys, per-monitor DPI handling, and window styles |
| [TextToSpeech](src/QuickTranslate.TextToSpeech/) | Windows SAPI text-to-speech |
| [benchmarks](benchmarks/) · [tests](tests/) | Performance benchmarks and xUnit regression tests |

### Tests and benchmarks

```powershell
# Windows CI runs tests that need no external OCR models
dotnet test QuickTranslate.sln -c Release --filter "FullyQualifiedName!~RealOcrRecognitionTests&Category!=Model"
# The WPF-free engine suite also runs on Linux
dotnet test tests/QuickTranslate.Engine.Tests/QuickTranslate.Engine.Tests.csproj -c Release -p:EnableWindowsTargeting=true
# After downloading models, run integrity and real recognition tests separately
Remove-Item Env:QUICKTRANSLATE_DISABLE_DEV_MODEL_PATHS -ErrorAction SilentlyContinue
dotnet test QuickTranslate.sln -c Release --filter "Category=Model|FullyQualifiedName~RealOcrRecognitionTests"
# Measure preview and final selection latency with local models
dotnet run --project benchmarks/QuickTranslate.Benchmarks -c Release -p:Platform=x64 -- fast
```

The selection benchmark uses synthetic images and real OCR. Timing stops at the selection callback. See the [method and raw measurements](docs/benchmark-results/2026-11-28-execution-performance.md).

</details>

## License

The code is available under the [MIT license](LICENSE). See the [third-party notices](LICENSES.txt) for PP-OCRv6, ONNX Runtime, ECDICT, and other components.
