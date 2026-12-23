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
| API 地址 | `CustomLlmBaseUrl` | 基础地址或完整 `/chat/completions` 地址 |
| 模型名称 | `CustomLlmModel` | 可获取模型列表或手动输入模型 ID |
| 推理强度 | `CustomLlmReasoningEffort` | 默认 `Default`，省略 `reasoning_effort` |
| 需要 API Key | `CustomLlmRequireApiKey` | `true`；关闭后完全不发送 Authorization，即使之前保存过 Key |
| 启用流式 | `CustomLlmUseStreaming` | `true`；可关闭以请求普通 JSON 回复 |
| 发送 temperature | `CustomLlmSendTemperature` | `true`；关闭时从请求体省略该字段 |
| API Key | `ApiKey` | Bearer 鉴权；仍使用 Windows DPAPI 存储 |

### 获取模型与推理强度

- 点击 **获取模型** 时，应用使用当前地址和鉴权选项调用 [GET /models](https://developers.openai.com/api/reference/resources/models/methods/list)，读取 `data[].id`。例如 `https://example.com/v1/chat/completions` 对应 `https://example.com/v1/models`。保留地址前缀和路由参数。列表只在本次设置窗口中使用，获取失败仍可手填。
- 服务默认不发送推理参数。**无** 明确发送 `none`，其他可选值为 `minimal`、`low`、`medium`、`high`、`xhigh`、`max`。并非每个模型都能用于对话或支持全部档位，详见 [Chat Completions 参数说明](https://developers.openai.com/api/reference/resources/chat/subresources/completions/methods/create)。
- 翻译质量默认 Balanced，旧版 Fast 自动按 Balanced 读取。两档文本翻译均按目标语言习惯表达，根据金融、加密货币、编程等语境选择术语，仅修正上下文能确认的 OCR 错误。Best 进一步调整句式和语气，复核数字、条件和否定关系。在线单词翻译分别最多给出 3 和 4 个释义。
- 选择最低及以上推理档位时，应用会省略 `temperature`。切回服务默认或无推理后恢复原有温度开关。翻译质量仍控制提示词。修改推理强度后，旧档位的在线译文不会被复用。
- **测试连接** 使用当前未保存的配置。保存后新翻译立即采用新配置。API Key 由 Windows DPAPI 按地址保护，不写入普通 JSON 或缓存键。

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

### 提示词缓存

单词和段落各自使用稳定的规则前缀，语言与质量选项放在规则之后，原文只出现在最后一条用户消息。请求不使用随机 ID 或时间戳作为提示词的一部分。仅向 HTTPS 默认端口的 api.openai.com 发送分模式的 `prompt_cache_key`。模型门槛、缓存保留时间和路由由服务端决定，短文本可能完全不命中。参见 [OpenAI 提示词缓存说明](https://developers.openai.com/api/docs/guides/prompt-caching/)。

打开调试日志后，在日志目录中搜索 `PromptCache`。只统计实际发出的翻译请求，排除本地词典、译文缓存和连接测试。日志不包含原文或密钥。

- 请求命中率为 `hit=True` 的次数除以返回有效统计的请求数。输入 token 复用率为 `cached` 总和除以 `input` 总和。单次请求的 `percent` 只表示该次输入的复用比例。
- `usage unavailable` 表示未获得有效数据，从上述两个分母中排除。若全部缺失，则无法估算命中率。
- 官方 OpenAI 流式翻译仅在调试时请求 `stream_options.include_usage`，在正常结束帧后最多再等 500 毫秒读取用量。其他端点只读取 JSON 或结束帧及之前已有的统计，支持 `prompt_tokens_details.cached_tokens` 和 `prompt_cache_hit_tokens`。

### 响应与超时

- 超时覆盖响应头和完整响应正文；连接返回响应头后挂起也会结束。用户取消与超时分开处理。
- SSE 支持多行 `data:`、CR / LF / CRLF、注释心跳；除上述调试统计外，遇到 `[DONE]` 或正常 `finish_reason` 后立即结束，无需等待服务器关闭连接。
- 按响应的 Content-Type 选择 SSE 或 JSON；服务忽略 `stream` 而返回合法 JSON 时仍可解析。
- 空回复、畸形响应、未正常结束的流、输出被截断或过滤，不作为成功译文写入缓存。
- 响应有大小上限；HTTP 和解析错误只显示安全分类，不回显服务器的任意错误正文。
- “测试连接”使用同一份 URL、模型、鉴权和请求选项。
- URL、模型与上述开关保存后影响新请求；**系统代理设置需要重启应用**。长生命周期 HTTP 连接每 5 分钟轮换，以便后续连接刷新 DNS。

### 范围

此适配器支持文本 `/chat/completions`、Bearer 或匿名鉴权；不是所有厂商协议的通用适配器。不提供任意自定义 Header、Azure 专用 `api-key` 头、Responses API、工具调用或多模态请求。`CustomLlmMaxContextLines` 目前仍未用于多轮上下文。
