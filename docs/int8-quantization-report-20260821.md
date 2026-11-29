# PP-OCRv6 rec INT8 动态量化验证报告（2026-08-21）

## 结论（TL;DR）

**动态量化对当前 PP-OCRv6 medium rec 模型没有实际收益，不建议接入应用。**

- 精度：26/26 完全一致（零回归）✅
- 速度：**1.01~1.04x（噪声级，无收益）** ❌
- 体积：73.0MB → 60.2MB（-17.5%）⚠️ 唯一收益
- 根因：**rec 延迟的 ~98% 在 62 层卷积骨干，matmul 仅占 ~2%**，动态量化只作用于 matmul，打不到痛点

## 实测数据

环境：16 核 CPU，onnxruntime 1.20.1 CPU EP，`ORT_ENABLE_ALL`，与 C# 端会话配置一致。

### 精度（26 条合成文字行：英文 16 + 中文 8 + 深色背景 2，Arial/ArialBD/Times/微软雅黑/宋体，字号 20~40）

| 模型 | 完全匹配 | 字符准确率 |
|------|---------|-----------|
| rec fp32 | 26/26 | 1.000 |
| rec int8 (MatMulInteger) | 26/26 | 1.000 |

### 速度（端到端识别，compare.py）

| 模型 | 平均延迟 | p50 |
|------|---------|-----|
| rec fp32 | 26.8ms | 26.9ms |
| rec int8 | 26.2ms | 26.4ms |

### 消融实验（ablation.py，随机输入压测）

| 输入宽度 | fp32-full | conv-only* | int8mi | matmul 占比 |
|---------|-----------|-----------|--------|------------|
| W=320 | 35.5ms | 35.7ms | 34.2ms | ~0% |
| W=1280 | 151.2ms | 148.5ms | 149.1ms | **2%** |

\* conv-only = matmul 权重全部置零的变体，full − conv-only 即 matmul 实际耗时。

### 计算量拆分（flops.py，真实中间 shape 逐算子累加）

| 输入宽度 | 总 FLOPs | Conv | MatMul | 其中被量化部分 |
|---------|---------|------|--------|---------------|
| W=320 | 11.37 GFLOP | 11.00（96.8%） | 0.36（3.2%） | 0.36 GFLOP |
| W=1280 | 45.49 GFLOP | 44.02（96.8%） | 1.47（3.2%） | 1.43 GFLOP（3.1%） |

量化不改变乘加次数（总 FLOPs 不变），只把 matmul 的 fp32 MAC 换成 int8 MAC（吞吐约 2~4x）：
总耗时下降上限 ≈ 3.1% × (1 − 1/2~1/4) ≈ **1~1.5%**，与实测 1.02x 吻合。
数据量口径：matmul 权重 17.1MB → 4.3MB（-75%），整模 73.0 → 60.2MB（-17.5%）。

### det 对照

det 为纯卷积网络（0 个 MatMul/Gemm 权重），动态量化无任何改动，延迟不变（380ms 级，1280×720 全帧）。符合预期。

## 关键发现与踩坑记录

1. **DQL 写法无效**：第一版「权重 int8 + DequantizeLinear」指望 ORT 自动融合成 int8 内核——dump 优化图证实 ORT CPU EP **不会**做此融合（图里仍是 DQL + fp32 MatMul），实测反而慢 7%。
2. **MatMulInteger 才是有效结构**：改写为 `DynamicQuantizeLinear + MatMulInteger + Cast + Mul(scale)` 后，优化图出现 9 个 `DynamicQuantizeMatMul`（真 int8 内核），int8 确实生效了——但 matmul 本身只占 2%，所以总延迟纹丝不动。
3. **环境坑**：本机 System32 的 `vcruntime140.dll`/`msvcp140.dll` 是 VS2015 旧版（14.00.24215），导致 onnx C++ schema 注册表（`defs.get_all_schemas`/`shape_inference`）访问违规崩溃，官方 `onnxruntime.quantization` 工具链不可用，故采用手工量化器（仅依赖可用的 onnx.load/save + numpy_helper）。
4. 此前「末端 18710 类全连接很大」的推断被证伪：`linear_8.w_0` 仅 13.7MB，且 rec 瓶颈在卷积骨干（最大 conv 权重 4.5MB × 多层）。

## 对后续优化的建议（修正版）

| 方案 | 预期 | 建议 |
|------|------|------|
| rec 动态量化 | 无速度收益，体积 -13MB | ❌ 不接入（除非发布体积是硬约束） |
| det/rec **静态量化（QDQ，含 conv int8）** | 打卷积骨干，理论收益大 | ⚠️ 唯一有希望的量化路线，但需校准集 + 本机 onnx 工具链不可用，成本高 |
| DirectML GPU EP | conv 天然受益 | ✅ 优先级应高于量化 |
| 降档 mobile 模型 | rec/det 大幅提速 | ⚠️ 精度风险，需 A/B |

## 文件清单

| 文件 | 说明 |
|------|------|
| `quantize.py` | 量化器 v1（DQL 写法，实测无效，保留作反例） |
| `quantize_matmul_integer.py` | 量化器 v2（MatMulInteger 结构，int8 真实生效） |
| `compare.py` | 精度/速度对比（预处理与 CTC 解码复刻 PaddleOcrV6Engine.cs） |
| `ablation.py` | 消融实验（matmul 占比测定） |
| `flops.py` / `flops_log.txt` | FLOPs 逐算子统计（含日志） |
| `rec.int8.onnx` / `rec.int8mi.onnx` / `det.int8.onnx` | 量化产物 |
| `rec_conv_only.onnx` | 消融用变体（matmul 权重置零） |
| `compare_log.txt` / `quant_log.txt` | 原始运行日志 |
| `rec_int8_opt.onnx` / `rec_mi_opt.onnx` | ORT 优化图 dump（诊断用，可手动删除） |
| `.venv/` | 独立 Python 环境（onnxruntime 1.20.1 + numpy 1.26.4 + onnx 1.18） |

复现：`.\.venv\Scripts\python.exe compare.py` / `ablation.py`
