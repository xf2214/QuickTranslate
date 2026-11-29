# OCR 模型来源与自定义大模型翻译

更新于 2026-10-26。优化决策与其他 OCR 方案见 [调研与优化记录](optimization-2026-10-26.md)。

## OCR 模型

### 默认模型 PP-OCRv6 Small

| 文件 | 来源 | 说明 |
|------|------|------|
| `det.onnx` | PaddlePaddle 官方 Small 检测模型 | 文本检测，9,880,512 字节 |
| `rec.onnx` | PaddlePaddle 官方 Small 识别模型 | 文本识别，21,159,378 字节，18,710 个输出类别 |
| `ppocr_keys.txt` | 清单指定的 ZIP 中 `inference.yml` 的 `PostProcess.character_dict` | 18,708 个字符，UTF-8 无 BOM、LF 换行 |
| `cls.onnx` | `paddleocr.bj.bcebos.com` 直链，可选 | 180° 方向分类；缺失不阻断主流程 |
| `version.json` | 随应用分发、复制到下载目录 | 检测、识别、字符字典的 SHA-256 清单 |

具体模型版本、地址和 SHA-256 见随包分发的 [模型清单](../assets/models/version.json)。

开发资产放 `assets/models/`，随包资产放 `BaseDirectory/assets/models/`，应用下载器写入用户数据目录的 `models/`。引擎使用随包清单校验每套模型，用户目录和随包目录都可以提供匹配的文件。没有随包清单的旧安装仍可加载完整模型。

### 推理约定

- CTC 标签：`0 = blank`，`1..N = 字典字符`，`N+1 = 空格`。类别数必须满足 `C = 字典行数 + 2`。
- 检测预处理维持模型要求的 BGR 通道序；不以另一模型的 RGB 约定替换。
- `CtcGreedyDecoder` 直接读取连续 Tensor 的内存，并校验 shape 与字符表长度；非连续 Tensor 保留安全回退。
- 识别结果不再因焦点区域选择器的固定 8 行上限而截断。
- 模型在本地运行，屏幕截图不发送到翻译服务。

### 下载和校验

源码环境运行：

```powershell
.\scripts\download-v6-final.ps1
```

脚本默认写入仓库 `assets/models/`，也可传 `-TargetDir`。脚本和应用下载器都按同一清单读取下载地址，从指定压缩包的 YAML 生成字符字典。方向分类器为可选资产，已有文件可以保留。

下载器会自动重取缺失或哈希失配的必需文件，在临时目录校验完整集合后再安装。若下载或校验失败，原文件仍可恢复。可在 Windows 运行 `Category=Model` 的测试，确认实际模型和字符表匹配。

## 自定义 OpenAI 兼容翻译

### 配置项

| 设置 | 字段 | 默认值与用途 |
|------|------|--------------|
| 翻译引擎 | `TranslationProvider` | `CustomOpenAi`；另保留 `QwenMt` |
| API 地址 | `CustomLlmBaseUrl` | 基础地址或完整 `/chat/completions` 地址 |
| 模型名称 | `CustomLlmModel` | 使用服务实际提供的模型 ID |
| 需要 API Key | `CustomLlmRequireApiKey` | `true`；关闭后完全不发送 Authorization，即使之前保存过 Key |
| 启用流式 | `CustomLlmUseStreaming` | `true`；可关闭以请求普通 JSON 回复 |
| 发送 temperature | `CustomLlmSendTemperature` | `true`；关闭时从请求体省略该字段 |
| API Key | `ApiKey` | Bearer 鉴权；仍使用 Windows DPAPI 存储 |

新增三个开关默认均为 `true`，保持原配置的请求方式。设置保存采用同一份翻译配置快照，请求不会混用修改前后的 URL、模型、Key 与开关；配置版本和缓存身份也包含这三个开关。API Key 不进入缓存键或普通 JSON 设置文件。

### 地址拼接示例

| 输入 | 实际请求 URL |
|------|--------------|
| `https://example.com/v1` | `https://example.com/v1/chat/completions` |
| `https://example.com/custom/v1/` | `https://example.com/custom/v1/chat/completions` |
| `https://example.com/custom/v1/chat/completions` | 保留原端点，不重复追加 |
| `https://example.com/v1?api-version=example` | `https://example.com/v1/chat/completions?api-version=example` |
| `127.0.0.1:11434/v1` | `http://127.0.0.1:11434/v1/chat/completions` |
| `example.com` | `https://example.com/chat/completions`；不会猜测并追加 `/v1` |

仅允许 HTTP / HTTPS，拒绝 URL 用户信息和 fragment。省略协议时，精确的 `localhost` 或 loopback IP 使用 HTTP，其余地址使用 HTTPS；`localhost.example.com` 不会被当成本地地址。

本地 Ollama 示例：API 地址 `http://127.0.0.1:11434/v1`，模型填写本地实际已安装的模型 ID，关闭“需要 API Key”。[Ollama 官方说明](https://docs.ollama.com/api/authentication)指出本地 API 不需要鉴权；云端服务需使用对应鉴权设置。

### 响应与超时

- 超时覆盖响应头和完整响应正文；连接返回响应头后挂起也会结束。用户取消与超时分开处理。
- SSE 支持多行 `data:`、CR / LF / CRLF、注释心跳；遇到 `[DONE]` 或正常 `finish_reason` 后立即结束，无需等待服务器关闭连接。
- 按响应的 Content-Type 选择 SSE 或 JSON；服务忽略 `stream` 而返回合法 JSON 时仍可解析。
- 空回复、畸形响应、未正常结束的流、输出被截断或过滤，不作为成功译文写入缓存。
- 响应有大小上限；HTTP 和解析错误只显示安全分类，不回显服务器的任意错误正文。
- “测试连接”使用同一份 URL、模型、鉴权和请求选项。
- URL、模型与上述开关保存后影响新请求；**系统代理设置需要重启应用**。长生命周期 HTTP 连接每 5 分钟轮换，以便后续连接刷新 DNS。

### 范围

此适配器支持文本 `/chat/completions`、Bearer 或匿名鉴权；不是所有厂商协议的通用适配器。不提供任意自定义 Header、Azure 专用 `api-key` 头、Responses API、工具调用或多模态请求。`CustomLlmMaxContextLines` 目前仍未用于多轮上下文。`QwenMt` 保持非流式请求并复用安全的 HTTP / JSON 处理。
