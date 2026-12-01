using System.Buffers;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.Numerics;
using System.Runtime.InteropServices;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using QuickTranslate.Core.Abstractions;
using QuickTranslate.Core.Capture;
using QuickTranslate.Core.Geometry;
using QuickTranslate.Core.Ocr;
using QuickTranslate.Core.Options;
using QuickTranslate.Core.Selection;
using QuickTranslate.Infrastructure.AppData;
using QuickTranslate.Infrastructure.Services;

namespace QuickTranslate.Infrastructure.Ocr;

public class PaddleOcrV6Engine : IOcrEngine, IDisposable
{
    private readonly IOptions<AppSettings> _settings;
    private readonly ILogger<PaddleOcrV6Engine> _logger;
    private readonly ModelVersionVerifier _modelVerifier;
    private bool _dmlFailed;
    private bool _cpuReady;

    // B 方案双 Holder：CPU 兜底常驻，DML 按开关创建。Word 强制 CPU，Block 按开关走 DML。
    private Lazy<Task<InferenceSessionsHolder>>? _cpuInitTask;
    private Lazy<Task<InferenceSessionsHolder>>? _dmlInitTask;
    private bool _sessionCreatedRaised;
    private readonly OcrOperationGate _operationGate = new();
    private bool _disposed => _operationGate.IsStopping;
    private int _sessionGeneration;
    private readonly object _sessionRebuildLock = new();
    private string _activeExecutionProvider = "CPU";
    // 向后兼容：旧单 Holder 访问点统一走 CPU Holder
    private Lazy<Task<InferenceSessionsHolder>>? _initTask => _cpuInitTask;

    // 同帧 det 结果缓存：触带扩展会对同一截图帧再次调用识别（更宽的焦点带），
    // det 结果与焦点带无关 → 复用可省一次 det（~390ms）。
    // 缓存以（位图引用, 裁剪区）为键且支持包含式命中：新裁剪区落在已缓存裁剪区内
    // 时直接复用（盒子存帧局部坐标），带加宽重试无需重跑 det。
    private readonly object _detCacheLock = new();
    private Bitmap? _detCacheBitmap;
    private PhysicalRect _detCacheCrop;
    private List<PhysicalRect>? _detCacheBoxes;
    private DateTime _detCacheAtUtc;
    private const double DetCacheTtlSeconds = 8;

    // 同帧 rec 行级缓存：触带扩展/重试对同一帧再次识别时，已识别过的行
    // 直接复用（文本+词框+置信度），跳过 cls/rec/词框切分，只跑新进行的行。
    // 同帧命中条件：位图引用 + Region（词框是屏幕绝对坐标，Region 不同不可复用）。
    // det 在裁剪输入 vs 全帧输入下的盒子可能有数 px 抖动（实测高度差可达 5px，
    // unclip 扩展随盒高变化），因此行匹配用 IoU ≥ 0.6 而非精确相等：
    // 同一行 IoU 典型 >0.85，相邻行垂直分离 IoU ≈ 0，既不漏命中也不误认邻行。
    // 条目数上限就是单帧行数（个位数～十几），线性扫描开销可忽略。
    private readonly object _recCacheLock = new();
    private Bitmap? _recCacheBitmap;
    private PhysicalRect _recCacheRegion;
    private IReadOnlyList<PhysicalRect>? _recCacheWordDetections;
    private DateTime _recCacheAtUtc;
    private List<RecLineCacheEntry>? _recCache;
    // 最近一次 RecognizeAsync 的行级缓存命中数（供回归测试断言，非线程安全仅作诊断）
    internal int LastRecCacheHits;
    // 最近一次 RecognizeAsync 的 det 缓存是否命中（供回归测试做确定性断言，
    // 替代耗时比较——并行测试负载下耗时断言会偶发翻转）
    internal bool LastDetCacheHit;
    private const double RecCacheMinIou = 0.6;

    private sealed record RecLineCacheEntry(
        PhysicalRect Box,
        string? Text,
        IReadOnlyList<OcrWord> Words,
        string Strategy,
        float Angle,
        float Confidence,
        PhysicalRect RecBox);

    private static double BoxIou(PhysicalRect a, PhysicalRect b)
    {
        int ix1 = Math.Max(a.X, b.X);
        int iy1 = Math.Max(a.Y, b.Y);
        int ix2 = Math.Min(a.Right, b.Right);
        int iy2 = Math.Min(a.Bottom, b.Bottom);
        int iw = ix2 - ix1, ih = iy2 - iy1;
        if (iw <= 0 || ih <= 0) return 0;
        long inter = (long)iw * ih;
        long union = (long)a.Width * a.Height + (long)b.Width * b.Height - inter;
        return union <= 0 ? 0 : (double)inter / union;
    }

    // 主墨水带裁剪的上下 padding（像素）：保留少量字形上下伸部余量，
    // 避免贴边裁切抗锯齿过渡带。
    private const int RecBandPaddingPx = 2;

    public string EngineName => "PP-OCRv6-ONNX";
    public bool IsAvailable => Volatile.Read(ref _cpuReady);
    public bool HasCompletedInitialization
    {
        get
        {
            var current = _cpuInitTask;
            return current is { IsValueCreated: true } && current.Value.IsCompleted;
        }
    }

    /// <summary>当前生效的 ONNX Execution Provider：DML 或 CPU，供 UI/日志可观测。</summary>
    public string ActiveExecutionProvider => Volatile.Read(ref _activeExecutionProvider);

    // 小图阈值：面积 &lt; 320*320 时 DML 调度/拷贝开销可能超过收益，Word 强制走 CPU。
    // B 方案分流点：RecognizeAsync 入口按输入面积与焦点带高度决定走 CPU 还是 DML。
    private const int SmallImageThresholdArea = 320 * 320;
    // Word 焦点带高度阈值：Word 触带约 60px，Block 带约 1200px；≤80 视为 Word 强制 CPU。
    private const int WordFocusBandHeightThreshold = 200;

    public event EventHandler? SessionCreated;

    /// <summary>词合理性检查器（通常由 ECDICT 词典背书）：粘连词拆分（unfuse）前裁决
    /// token/片段是否为合理词，防止正常单词被字距缝隙拦腰切断（如 commit→com|mit）。
    /// null = 不做词汇佐证（保持纯几何判定）。</summary>
    private readonly Func<string, bool>? _isPlausibleWord;
    private readonly IWordSelector _wordSelector;

    public PaddleOcrV6Engine(
        IOptions<AppSettings> settings,
        IAppDataProvider appDataProvider,
        ILogger<PaddleOcrV6Engine> logger,
        Func<string, bool>? isPlausibleWord = null,
        ModelVersionVerifier? modelVerifier = null,
        IWordSelector? wordSelector = null)
    {
        _settings = settings;
        _logger = logger;
        _isPlausibleWord = isPlausibleWord;
        _wordSelector = wordSelector ?? new WordSelector(new DefaultWordBoxResolver());
        _modelVerifier = modelVerifier ?? new ModelVersionVerifier(appDataProvider, logger: Microsoft.Extensions.Logging.Abstractions.NullLogger<ModelVersionVerifier>.Instance);

        _cpuInitTask = new Lazy<Task<InferenceSessionsHolder>>(
            () => InitializeSessionsAsync(useDml: false, generation: 0));
        if (_settings.Value.UseHardwareAcceleration)
        {
            _dmlInitTask = new Lazy<Task<InferenceSessionsHolder>>(
                () => InitializeSessionsAsync(useDml: true, generation: 0));
        }
    }

    private bool TryGetDetCache(Bitmap bitmap, PhysicalRect crop, out List<PhysicalRect>? boxes)
    {
        lock (_detCacheLock)
        {
            if (_detCacheBitmap != null
                && ReferenceEquals(_detCacheBitmap, bitmap)
                && _detCacheBoxes != null
                && (DateTime.UtcNow - _detCacheAtUtc).TotalSeconds <= DetCacheTtlSeconds
                && ContainsRect(_detCacheCrop, crop))
            {
                boxes = _detCacheBoxes;
                return true;
            }
        }
        boxes = null;
        return false;
    }

    private static bool ContainsRect(PhysicalRect outer, PhysicalRect inner)
    {
        return inner.X >= outer.X && inner.Y >= outer.Y
            && inner.Right <= outer.Right && inner.Bottom <= outer.Bottom;
    }

    private void SetDetCache(Bitmap bitmap, PhysicalRect crop, List<PhysicalRect> boxes)
    {
        lock (_detCacheLock)
        {
            _detCacheBitmap = bitmap;
            _detCacheCrop = crop;
            _detCacheBoxes = boxes;
            _detCacheAtUtc = DateTime.UtcNow;
        }
    }

    private bool TryGetRecLineCache(Bitmap bitmap, PhysicalRect region, PhysicalRect box,
        IReadOnlyList<PhysicalRect>? wordDetections, out RecLineCacheEntry? entry)
    {
        lock (_recCacheLock)
        {
            entry = null;
            if (_recCacheBitmap == null
                || !ReferenceEquals(_recCacheBitmap, bitmap)
                || _recCacheRegion != region
                || !ReferenceEquals(_recCacheWordDetections, wordDetections)
                || _recCache == null
                || (DateTime.UtcNow - _recCacheAtUtc).TotalSeconds > DetCacheTtlSeconds)
            {
                return false;
            }

            foreach (var e in _recCache)
            {
                if (MatchesRecCacheBox(box, e.Box, exactBox: wordDetections != null))
                {
                    entry = e;
                    return true;
                }
            }
            return false;
        }
    }

    private void SetRecLineCache(Bitmap bitmap, PhysicalRect region,
        IReadOnlyList<PhysicalRect>? wordDetections, RecLineCacheEntry entry)
    {
        lock (_recCacheLock)
        {
            // 帧换代 → 清空重建（与 det 缓存同生命周期策略）
            if (!ReferenceEquals(_recCacheBitmap, bitmap) || _recCacheRegion != region ||
                !ReferenceEquals(_recCacheWordDetections, wordDetections))
            {
                _recCacheBitmap = bitmap;
                _recCacheRegion = region;
                _recCacheWordDetections = wordDetections;
                _recCache = new List<RecLineCacheEntry>();
                _recCacheAtUtc = DateTime.UtcNow;
            }

            // TTL 过期：不逐条清理，下次帧换代时整体重建
            if ((DateTime.UtcNow - _recCacheAtUtc).TotalSeconds > DetCacheTtlSeconds)
            {
                _recCacheAtUtc = DateTime.UtcNow;
                _recCache.Clear();
            }

            // 同行（IoU 容差内）更新而非重复追加
            for (int i = 0; i < _recCache.Count; i++)
            {
                if (MatchesRecCacheBox(entry.Box, _recCache[i].Box, exactBox: wordDetections != null))
                {
                    _recCache[i] = entry;
                    return;
                }
            }
            _recCache.Add(entry);
        }
    }

    private static bool MatchesRecCacheBox(PhysicalRect box, PhysicalRect cachedBox, bool exactBox)
        => box == cachedBox || (!exactBox && BoxIou(box, cachedBox) >= RecCacheMinIou);

    /// <summary>
    /// 计算 det 输入裁剪区（帧局部坐标）：有焦点带时取带 ± 20% 帧高边距，
    /// 边距覆盖超高行跨界与带的少量偏移；裁剪收益不明显（≥95% 帧高）时直接全帧，
    /// 避免裁剪本身的拷贝开销。带加宽重试尽量落在首次裁剪区内（配合包含式缓存）。
    /// </summary>
    private static PhysicalRect ComputeDetCrop(ScreenFrame frame, PhysicalRect? focusBand)
    {
        var full = new PhysicalRect(0, 0, frame.Bitmap.Width, frame.Bitmap.Height);
        if (!focusBand.HasValue) return full;

        int h = frame.Bitmap.Height;
        var fb = focusBand.Value;
        int bandTop = fb.Y - frame.Region.Y;
        int bandBottom = fb.Bottom - frame.Region.Y;
        int margin = h / 5;
        int top = Math.Clamp(bandTop - margin, 0, h);
        int bottom = Math.Clamp(bandBottom + margin, 0, h);
        if (bottom - top <= 0 || bottom - top >= h * 0.95) return full;
        return new PhysicalRect(0, top, frame.Bitmap.Width, bottom - top);
    }

    // B 方案：Word 强制 CPU，Block 按开关走 DML。启发式：
    // - 面积 < SmallImageThresholdArea (102400) 视为 Word → CPU
    // - focusBand 高度 ≤ 80 视为 Word → CPU（Word 带 ~60，Block 带 ~1200 或 null）
    // 其余视为块，若 DML 可用则走 DML。
    internal bool ShouldUseGpu(ScreenFrame frame, PhysicalRect? focusBand)
    {
        if (!_settings.Value.UseHardwareAcceleration) return false;
        if (_dmlInitTask == null || _dmlFailed) return false;
        long area = (long)frame.Bitmap.Width * frame.Bitmap.Height;
        if (area < SmallImageThresholdArea) return false;
        if (focusBand.HasValue && focusBand.Value.Height <= WordFocusBandHeightThreshold) return false;
        return true;
    }

    private async Task<InferenceSessionsHolder> GetCpuHolderAsync(CancellationToken ct)
    {
        var task = _cpuInitTask ?? throw OcrException.ModelLoadFailed("CPU holder not initialized");
        try
        {
            return await task.Value.WaitAsync(ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not OcrException)
        {
            throw OcrException.ModelLoadFailed(ex.Message, ex);
        }
    }

    private async Task<InferenceSessionsHolder?> TryGetDmlHolderAsync(CancellationToken ct)
    {
        var task = _dmlInitTask;
        if (task == null) return null;
        try
        {
            var holder = await task.Value.WaitAsync(ct).ConfigureAwait(false);
            if (holder.DetSession == null || holder.RecSession == null) return null;
            return holder;
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "OCR DML holder unavailable, fallback to CPU");
            return null;
        }
    }

    private async Task<InferenceSessionsHolder> InitializeSessionsAsync(bool useDml, int generation)
    {
        var modelsDirectory = await _modelVerifier.VerifyAsync().ConfigureAwait(false);
        var holder = new InferenceSessionsHolder();

        try
        {
            if (modelsDirectory != null)
            {
                var detPath = Path.Combine(modelsDirectory, "det.onnx");
                var clsPath = Path.Combine(modelsDirectory, "cls.onnx");
                var recPath = Path.Combine(modelsDirectory, "rec.onnx");

                if (useDml)
                {
                    // 仅 DML 分支：失败不回退到 CPU（CPU Holder 独立常驻，上层调度会回退）
                    try
                    {
                        var detTask = Task.Run(() =>
                        {
                            using var so = CreateDmlSessionOptions();
                            return new InferenceSession(detPath, so);
                        });
                        var recTask = Task.Run(() =>
                        {
                            using var so = CreateDmlSessionOptions();
                            return new InferenceSession(recPath, so);
                        });
                        Task<InferenceSession?> clsTask;
                        if (File.Exists(clsPath))
                        {
                            clsTask = Task.Run<InferenceSession?>(() =>
                            {
                                try
                                {
                                    using var so = CreateDmlSessionOptions();
                                    return new InferenceSession(clsPath, so);
                                }
                                catch (Exception clsEx)
                                {
                                    _logger.LogInformation(clsEx, "cls.onnx optional session skipped: {Msg}", clsEx.Message);
                                    return null;
                                }
                            });
                        }
                        else
                        {
                            _logger.LogInformation("cls.onnx not found; angle classification step skipped");
                            clsTask = Task.FromResult<InferenceSession?>(null);
                        }

                        try
                        {
                            await Task.WhenAll((Task)detTask, (Task)recTask, (Task)clsTask);
                        }
                        finally
                        {
                            // WhenAll waits for every constructor, including on failure.
                            // Keep all successful results reachable for partial cleanup.
                            holder.DetSession = detTask.IsCompletedSuccessfully ? detTask.Result : null;
                            holder.RecSession = recTask.IsCompletedSuccessfully ? recTask.Result : null;
                            holder.ClsSession = clsTask.IsCompletedSuccessfully ? clsTask.Result : null;
                        }
                        _logger.LogInformation("OCR DML holder created (device_id=0 primary adapter)");
                    }
                    catch (Exception dmlEx)
                    {
                        _logger.LogWarning(dmlEx, "OCR DML holder creation failed: {Reason}", dmlEx.Message);
                        try { holder.DetSession?.Dispose(); } catch { }
                        try { holder.ClsSession?.Dispose(); } catch { }
                        try { holder.RecSession?.Dispose(); } catch { }
                        holder.DetSession = null;
                        holder.ClsSession = null;
                        holder.RecSession = null;
                        // 不抛，保持 holder 空让上层回退到 CPU
                    }
                }
                else
                {
                    using var cpuSo = new SessionOptions
                    {
                        GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL,
                        ExecutionMode = ExecutionMode.ORT_SEQUENTIAL
                    };
                    try { cpuSo.AppendExecutionProvider_CPU(0); } catch { }

                    try
                    {
                        var cpuDetTask = Task.Run(() => new InferenceSession(detPath, cpuSo));
                        var cpuRecTask = Task.Run(() => new InferenceSession(recPath, cpuSo));
                        Task<InferenceSession?> cpuClsTask;
                        if (File.Exists(clsPath))
                        {
                            cpuClsTask = Task.Run<InferenceSession?>(() =>
                            {
                                try { return new InferenceSession(clsPath, cpuSo); }
                                catch (Exception clsEx)
                                {
                                    _logger.LogInformation(clsEx, "cls.onnx optional session skipped: {Msg}", clsEx.Message);
                                    return null;
                                }
                            });
                        }
                        else
                        {
                            _logger.LogInformation("cls.onnx not found; angle classification step skipped");
                            cpuClsTask = Task.FromResult<InferenceSession?>(null);
                        }

                        try
                        {
                            await Task.WhenAll((Task)cpuDetTask, (Task)cpuRecTask, (Task)cpuClsTask);
                        }
                        finally
                        {
                            holder.DetSession = cpuDetTask.IsCompletedSuccessfully ? cpuDetTask.Result : null;
                            holder.RecSession = cpuRecTask.IsCompletedSuccessfully ? cpuRecTask.Result : null;
                            holder.ClsSession = cpuClsTask.IsCompletedSuccessfully ? cpuClsTask.Result : null;
                        }
                        // 仅当非 DML 模式时更新 ActiveExecutionProvider 为 CPU，避免覆盖 DML 状态
                        PublishProvider(generation, "CPU", onlyWithoutDml: true);
                        _logger.LogInformation("OCR CPU holder created (UseHardwareAcceleration={Flag})", _settings.Value.UseHardwareAcceleration);
                    }
                    catch (Exception ex)
                    {
                        _logger.LogWarning(ex, "ONNX Runtime CPU session creation failed; running in skeleton mode");
                        DisposeSessions(holder);
                        holder.DetSession = null;
                        holder.ClsSession = null;
                        holder.RecSession = null;
                        PublishProvider(generation, "CPU", onlyWithoutDml: true);
                    }
                }

                if (holder.RecSession != null)
                {
                    var lines = await File.ReadAllLinesAsync(Path.Combine(modelsDirectory, "ppocr_keys.txt")).ConfigureAwait(false);
                    holder.CharDictionary = BuildCharDictionary(lines);
                    var dimensions = holder.RecSession.OutputMetadata.Values.First().Dimensions;
                    if (dimensions.Length > 0 && dimensions[^1] > 0 && dimensions[^1] != holder.CharDictionary.Length)
                    {
                        throw OcrException.ModelLoadFailed("OCR 字典与识别模型不匹配，请重新安装同一版本的模型文件。");
                    }
                    if (holder.CharDictionary.Length <= 2)
                        throw OcrException.ModelLoadFailed("OCR character dictionary is empty.");
                    if (useDml) PublishProvider(generation, "DML");
                    else
                    {
                        lock (_sessionRebuildLock)
                        {
                            if (generation == _sessionGeneration && !_disposed)
                                Volatile.Write(ref _cpuReady, true);
                        }
                    }
                }
            }
        }
        catch
        {
            DisposeSessions(holder);
            throw;
        }
        finally
        {
            bool raiseCreated;
            lock (_sessionRebuildLock)
            {
                raiseCreated = holder.DetSession != null && holder.RecSession != null &&
                    holder.CharDictionary.Length > 2 && generation == _sessionGeneration && !_disposed && !_sessionCreatedRaised;
                if (raiseCreated) _sessionCreatedRaised = true;
            }
            if (raiseCreated)
            {
                _logger.LogInformation("OCR Session created (EP={EP})", _activeExecutionProvider);
                SessionCreated?.Invoke(this, EventArgs.Empty);
            }
        }

        return holder;
    }

    /// <summary>
    /// 运行时响应 AppSettings.UseHardwareAcceleration 变化重建 Session。
    /// 与识别/预热共享异步租期；旧初始化无论是否完成都保留清理责任。
    /// </summary>
    public async Task RebuildSessionsAsync(CancellationToken ct = default)
    {
        using var lease = await _operationGate.EnterAsync(ct).ConfigureAwait(false);
        await RebuildSessionsCoreAsync(ct).ConfigureAwait(false);
    }

    private async Task RebuildSessionsCoreAsync(CancellationToken ct)
    {
        if (_disposed || await _modelVerifier.VerifyAsync(ct).ConfigureAwait(false) == null) return;
        Lazy<Task<InferenceSessionsHolder>>? oldCpu;
        Lazy<Task<InferenceSessionsHolder>>? oldDml;
        lock (_sessionRebuildLock)
        {
            oldCpu = _cpuInitTask;
            oldDml = _dmlInitTask;
            int generation = ++_sessionGeneration;

            _cpuInitTask = new Lazy<Task<InferenceSessionsHolder>>(() => InitializeSessionsAsync(useDml: false, generation),
                LazyThreadSafetyMode.ExecutionAndPublication);
            bool wantsDml = _settings.Value.UseHardwareAcceleration;
            if (wantsDml)
            {
                _dmlInitTask = new Lazy<Task<InferenceSessionsHolder>>(() => InitializeSessionsAsync(useDml: true, generation),
                    LazyThreadSafetyMode.ExecutionAndPublication);
            }
            else
            {
                _dmlInitTask = null;
            }
            _activeExecutionProvider = "CPU";
            _dmlFailed = false;
            Volatile.Write(ref _cpuReady, false);
            _sessionCreatedRaised = false;
        }
        DisposeLazy(oldCpu);
        DisposeLazy(oldDml);
        _logger.LogInformation("OCR RebuildSessions: CPU/DML holders reset (UseHardwareAcceleration={Flag})", _settings.Value.UseHardwareAcceleration);

        try
        {
            var cpuHolder = await _cpuInitTask.Value.WaitAsync(ct).ConfigureAwait(false);
            if (cpuHolder.DetSession == null)
                throw OcrException.ModelLoadFailed("CPU Det session not initialized after rebuild");
            if (_dmlInitTask != null)
            {
                try
                {
                    var dmlHolder = await _dmlInitTask.Value.WaitAsync(ct).ConfigureAwait(false);
                    if (dmlHolder.DetSession != null)
                        _logger.LogInformation("OCR DML holder rebuilt OK");
                    else
                        _logger.LogWarning("OCR DML holder rebuilt but sessions null, will fallback to CPU");
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception dmlEx)
                {
                    _logger.LogWarning(dmlEx, "OCR DML holder rebuild failed, CPU fallback remains");
                }
            }
        }
        catch (OperationCanceledException) { throw; }
        catch (OcrException) { throw; }
        catch (Exception ex) { throw OcrException.ModelLoadFailed(ex.Message, ex); }
    }

    /// <summary>仅当 EP 与当前设置不一致时重建（供 Settings 保存后调用）。</summary>
    public Task RebuildSessionsIfNeededAsync(CancellationToken ct = default)
    {
        bool wantsDml = _settings.Value.UseHardwareAcceleration;
        bool hasDml = _dmlInitTask != null;
        if (wantsDml == hasDml) return Task.CompletedTask;
        return RebuildSessionsAsync(ct);
    }

    private static string[] BuildCharDictionary(string[] rawLines)
    {
        // PP-OCR CTC 标签布局（与 PaddleOCR CTCLabelDecode 一致）：
        //   label 0        = blank（不输出字符）
        //   label 1..N     = 字典文件第 1..N 行（每行一个字符）
        //   label N+1(末位) = 空格（use_space_char=True 追加在末尾）
        // rec.onnx 输出类别数 C = N + 2（v6 medium: 18708 + 2 = 18710）。
        // 历史 Bug：旧实现把空格插在首位且假设 blank 在末尾，导致所有字符
        // 按字典整体偏移一位被解码成相邻字符（识别结果全是乱码/错字）。
        var list = new List<string>(rawLines.Length + 2) { string.Empty }; // index 0: blank 占位
        foreach (var rawLine in rawLines)
        {
            // 字典行即字符本身；仅剥离 BOM 与行尾符，内容中的空白（如全角空格）必须原样保留
            var line = rawLine.TrimEnd('\r', '\n');
            if (line.Length > 0 && line[0] == '﻿')
            {
                line = line.Substring(1);
            }
            // 兼容 "index\tchar" 格式的字典文件（若有）；空行保留为空条目以维持标签对齐
            var tab = line.IndexOf('\t');
            var ch = tab >= 0 ? line.Substring(tab + 1) : line;
            list.Add(ch);
        }
        list.Add(" "); // 末位：空格类
        return list.ToArray();
    }

    public async Task WarmUpAsync(CancellationToken ct = default)
    {
        using var lease = await _operationGate.EnterAsync(ct).ConfigureAwait(false);
        await WarmUpCoreAsync(ct).ConfigureAwait(false);
    }

    private async Task WarmUpCoreAsync(CancellationToken ct)
    {
        if (await _modelVerifier.VerifyAsync(ct).ConfigureAwait(false) == null || _cpuInitTask == null) return;

        try
        {
            var cpuHolder = await _cpuInitTask.Value.WaitAsync(ct).ConfigureAwait(false);
            if (cpuHolder.DetSession == null)
                throw OcrException.ModelLoadFailed("CPU Det session not initialized");
            _logger.LogInformation("OCR WarmUp: CPU holder ready (EP={EP})", _activeExecutionProvider);
            if (_dmlInitTask != null)
            {
                try
                {
                    var dmlHolder = await _dmlInitTask.Value.WaitAsync(ct).ConfigureAwait(false);
                    if (dmlHolder.DetSession != null)
                        _logger.LogInformation("OCR WarmUp: DML holder ready");
                    else
                        _logger.LogWarning("OCR WarmUp: DML holder sessions null, CPU fallback");
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception dmlEx)
                {
                    _logger.LogWarning(dmlEx, "OCR WarmUp: DML holder failed, CPU fallback");
                }
            }
        }
        catch (OperationCanceledException oce)
        {
            throw OcrException.Cancelled(oce.Message, oce);
        }
        catch (OcrException)
        {
            throw;
        }
        catch (Exception ex)
        {
            throw OcrException.ModelLoadFailed(ex.Message, ex);
        }
    }

    public Task<OcrLayoutResult> RecognizeAsync(ScreenFrame frame, CancellationToken ct = default, bool forceCpu = false)
        => RecognizeAsync(frame, null, ct, forceCpu);

    public Task<OcrLayoutResult> RecognizeAsync(ScreenFrame frame, PhysicalRect? focusBand, CancellationToken ct = default, bool forceCpu = false)
        => RecognizeWithGateAsync(frame, focusBand, forceCpu, explicitRectangle: false, ct);

    public Task<OcrLayoutResult> RecognizeWordAsync(ScreenFrame frame, PhysicalPoint anchor, PhysicalRect focusBand, CancellationToken ct = default)
        => RecognizeWithGateAsync(frame, focusBand, forceCpu: true, explicitRectangle: false, ct, anchor);

    public Task<OcrLayoutResult> RecognizeSelectionAsync(ScreenFrame frame, CancellationToken ct = default)
        => RecognizeWithGateAsync(frame, null, forceCpu: false, explicitRectangle: true, ct);

    private async Task<OcrLayoutResult> RecognizeWithGateAsync(ScreenFrame frame, PhysicalRect? focusBand,
        bool forceCpu, bool explicitRectangle, CancellationToken ct, PhysicalPoint? wordAnchor = null)
    {
        try
        {
            using var lease = await _operationGate.EnterAsync(ct).ConfigureAwait(false);
            return await RecognizeCoreAsync(frame, focusBand, forceCpu, explicitRectangle, ct, wordAnchor).ConfigureAwait(false);
        }
        catch (OperationCanceledException oce)
        {
            throw OcrException.Cancelled(oce.Message, oce);
        }
    }

    private async Task<OcrLayoutResult> RecognizeCoreAsync(ScreenFrame frame, PhysicalRect? focusBand,
        bool forceCpu, bool explicitRectangle, CancellationToken ct, PhysicalPoint? wordAnchor = null,
        OcrTimings? anchorPassTimings = null)
    {
        bool attemptedDml = false;
        try
        {
            if (await _modelVerifier.VerifyAsync(ct).ConfigureAwait(false) == null)
                throw OcrException.ModelLoadFailed("OCR models are missing or failed integrity verification. Reinstall the complete model assets and restart QuickTranslate.");

            InferenceSessionsHolder? holder = null;
            if (!forceCpu && ShouldUseGpu(frame, focusBand))
            {
                holder = await TryGetDmlHolderAsync(ct).ConfigureAwait(false);
                attemptedDml = holder != null;
            }
            holder ??= await GetCpuHolderAsync(ct).ConfigureAwait(false);

            if (holder.DetSession == null || holder.RecSession == null || holder.CharDictionary.Length <= 2)
                throw OcrException.ModelLoadFailed("ONNX sessions or OCR dictionary failed to load. Reinstall the complete model assets.");

            _logger.LogDebug("OCR recognition using {Provider} (forceCpu={ForceCpu})", attemptedDml ? "DML" : "CPU", forceCpu);

            var sw = Stopwatch.StartNew();
            ct.ThrowIfCancellationRequested();

            // ===== PREPROCESS + DETECTOR（同帧缓存命中时跳过） =====
            TimeSpan preprocess = TimeSpan.Zero;
            TimeSpan detectorElapsed = TimeSpan.Zero;
            TimeSpan postprocessAccum = TimeSpan.Zero;
            List<PhysicalRect> detBoxes;
            // 有焦点带时只在「带 ± 20% 帧高」区域跑 det，降低大帧 det 输入面积；
            // 盒子统一平移到帧局部坐标，后续管线不感知裁剪。
            var detCrop = ComputeDetCrop(frame, focusBand);
            bool useDetectionRegions = explicitRectangle && SelectionDetectionRegions.UsesRegions(frame.Bitmap.Width, frame.Bitmap.Height);
            LastDetCacheHit = false;
            if (useDetectionRegions)
            {
                var planStart = sw.Elapsed;
                var regions = SelectionDetectionRegions.Plan(frame.Bitmap, ct);
                preprocess += sw.Elapsed - planStart;
                var detections = new List<SelectionDetectionRegions.Detection>();
                foreach (var region in regions)
                {
                    foreach (var box in DetectRegion(region))
                        detections.Add(new SelectionDetectionRegions.Detection(region, box));
                }

                var mergeStart = sw.Elapsed;
                detBoxes = SelectionDetectionRegions.MergeDetections(detections, ct);
                postprocessAccum += sw.Elapsed - mergeStart;
            }
            else if (TryGetDetCache(frame.Bitmap, detCrop, out var cachedBoxes))
            {
                LastDetCacheHit = true;
                detBoxes = cachedBoxes!;
                if (_logger.IsEnabled(LogLevel.Debug))
                    _logger.LogDebug("DetCache: hit, reused {Count} det boxes for same frame", detBoxes.Count);
            }
            else
            {
                detBoxes = DetectRegion(detCrop);
                SetDetCache(frame.Bitmap, detCrop, detBoxes);
            }

            List<PhysicalRect> DetectRegion(PhysicalRect region)
            {
                ct.ThrowIfCancellationRequested();
                var preprocessStart = sw.Elapsed;
                bool cropped = region.X != 0 || region.Y != 0 ||
                               region.Width != frame.Bitmap.Width || region.Height != frame.Bitmap.Height;
                using var cropBmp = cropped
                    ? CropBitmap(frame.Bitmap, region) ?? throw OcrException.InferenceFailed("Invalid OCR detection region")
                    : null;
                var detSource = cropBmp ?? frame.Bitmap;
                var (detInput, detScaleW, detScaleH, detInputW, detInputH) = PreprocessDet(detSource);
                preprocess += sw.Elapsed - preprocessStart;
                try
                {
                    ct.ThrowIfCancellationRequested();
                    var detectorStart = sw.Elapsed;
                    using var outputs = RunDetectorInference(holder.DetSession, detInput, detInputW, detInputH);
                    detectorElapsed += sw.Elapsed - detectorStart;
                    ct.ThrowIfCancellationRequested();

                    var dbStart = sw.Elapsed;
                    var boxes = DbPostprocess(outputs.First().AsTensor<float>(), detInputW, detInputH, detScaleW, detScaleH,
                        detSource.Width, detSource.Height);

                    if (cropped)
                    {
                        for (int i = 0; i < boxes.Count; i++)
                        {
                            var box = boxes[i];
                            boxes[i] = new PhysicalRect(box.X + region.X, box.Y + region.Y, box.Width, box.Height);
                        }
                    }

                    postprocessAccum += sw.Elapsed - dbStart;
                    return boxes;
                }
                finally
                {
                    ArrayPool<float>.Shared.Return(detInput);
                }
            }

            // 诊断日志：检测框原始尺寸（定位框太扁/偏离问题）
            if (_logger.IsEnabled(LogLevel.Debug))
            {
                _logger.LogDebug("DetBoxes: count={Count} frameRegion=({RX},{RY},{RW}x{RH})",
                    detBoxes.Count, frame.Region.X, frame.Region.Y, frame.Region.Width, frame.Region.Height);
                foreach (var db in detBoxes)
                {
                    _logger.LogDebug("  DetBox: ({X},{Y},{W}x{H})", db.X, db.Y, db.Width, db.Height);
                }
            }

            // 焦点带过滤：只识别与焦点带垂直相交的行。
            // Block 截图含大量与目标句子无关的行（工具栏/侧栏/远处代码），全部识别既慢
            // （每行 rec ~100ms）又给块选择引入噪声。焦点带由调用方按光标位置 ± 若干行高给出。
            // Word geometry depends on neighboring rows and therefore on this exact detection result.
            // Using the original list as the cache key also includes neighbors outside the focus band.
            var wordDetections = wordAnchor.HasValue || anchorPassTimings is not null ? detBoxes : null;
            int recognizedTotal = detBoxes.Count;
            detBoxes = OcrRegionSelector.FilterByFocusBand(detBoxes, frame.Region, focusBand);
            if (focusBand.HasValue && _logger.IsEnabled(LogLevel.Debug))
                _logger.LogDebug("FocusBand: kept {Kept}/{Total} lines band={Band}",
                    detBoxes.Count, recognizedTotal, focusBand.Value);

            int anchorLine = wordAnchor is { } anchor && detBoxes.Count > 1
                ? OcrRegionSelector.FindUniqueAnchorLine(detBoxes, frame.Region, anchor)
                : -1;
            ct.ThrowIfCancellationRequested();

            // ===== CLASSIFIER + RECOGNIZER (per box) =====
            // 串行执行：ORT 单次推理已用满 CPU 核（AppendExecutionProvider_CPU 默认 intra-op），
            // 低核数机器上多行并行反而因线程超订导致 RecognizerMs 恶化 3-4 倍（实测 8-16s）。
            // 提速改由焦点带过滤（减少行数）承担。
            var recCacheHits = 0;

            // RecBox = 词框/行框坐标系实际对应的框（原 det 框或主墨水带裁剪后的子框，
            // 帧局部坐标）；词框坐标由它平移而来，组装 OcrLine 时必须用它而非原 det 框。
            var lineResults = new (string? Text, IReadOnlyList<OcrWord> Words, string Strategy, float Angle, float Confidence, PhysicalRect RecBox)[detBoxes.Count];
            var classifierTotal = TimeSpan.Zero;
            var recognizerTotal = TimeSpan.Zero;

            // 待识别行候选（已过缓存、增强、主墨水带裁剪与可选 CLS 处理）
            var prepLines = new List<(
                int LineIdx,
                PhysicalRect Box,
                Bitmap BaseSource,
                PhysicalRect RecBox,
                float ClsAngle,
                bool ClsNeedRotate,
                Bitmap? BandBmp,
                Bitmap? OrientedBmp)>();

            try
            {
                for (int lineIdx = 0; lineIdx < detBoxes.Count; lineIdx++)
                {
                    ct.ThrowIfCancellationRequested();
                    if (anchorLine >= 0 && lineIdx != anchorLine) continue;
                    var box = detBoxes[lineIdx];

                    // 行级缓存命中：文本/词框/置信度整体复用，跳过 cls+rec+词框切分
                    if (TryGetRecLineCache(frame.Bitmap, frame.Region, box, wordDetections, out var cachedEntry))
                    {
                        recCacheHits++;
                        var ce = cachedEntry!;
                        if (ce.Text != null)
                            lineResults[lineIdx] = (ce.Text, ce.Words, ce.Strategy, ce.Angle, ce.Confidence, ce.RecBox);
                        continue;
                    }

                    using var lineBmp = CropBitmap(frame.Bitmap, box);
                    if (lineBmp == null) continue;

                    // ===== rec 输入增强：背景色距离灰度化（保留色度对比 + 自动浅底深字极性）=====
                    using var enhancedBmp = EnhanceForRec(lineBmp, out bool darkInverted);
                    if (darkInverted && _logger.IsEnabled(LogLevel.Debug))
                        _logger.LogDebug("RecEnhance: dark background normalized (line {Idx})", lineIdx);

                    // ===== 主墨水带垂直裁剪 =====
                    // det 框高度归一化会把行框撑大，紧凑行距时邻行墨水会渗入裁剪图；
                    // 混入的邻行内容让 cls/rec 读到"一行半"而输出乱码（日志实测：
                    // 'ive commnte'），词框也会被致密的邻行渗漏带劫持压成细条。
                    // 先按行墨水剖面定位本行文字的主导墨水带（InkBandSelector，
                    // 含短密渗漏带防劫持规则），仅对带区（± RecBandPaddingPx）跑 cls/rec。
                    int bandTop = 0, bandBottom = enhancedBmp.Height;
                    var bandRowInk = ComputeRowInkOnLightBackground(enhancedBmp);
                    var dominantBand = InkBandSelector.SelectDominant(
                        bandRowInk, InkBandSelector.DefaultNoiseFloor(enhancedBmp.Height));
                    if (dominantBand.HasValue)
                    {
                        int padTop = Math.Max(0, dominantBand.Value.Top - RecBandPaddingPx);
                        int padBottom = Math.Min(enhancedBmp.Height, dominantBand.Value.Bottom + RecBandPaddingPx);
                        // 只要主墨水带上下存在与邻行重叠的渗漏行 (padTop > 0 或 padBottom < Height)
                        // 且有效高度合格 (>= 6px)，就进行垂直裁剪，绝不让上一行下伸笔画进入 rec/cls
                        if ((padTop > 0 || padBottom < enhancedBmp.Height) && padBottom - padTop >= 6)
                        {
                            if (_logger.IsEnabled(LogLevel.Debug))
                                _logger.LogDebug(
                                    "RecBandCrop: rows [0,{H}) -> [{T},{B}) (line {Idx})",
                                    enhancedBmp.Height, padTop, padBottom, lineIdx);
                            bandTop = padTop;
                            bandBottom = padBottom;
                        }
                    }

                    bool bandCropped = bandTop > 0 || bandBottom < enhancedBmp.Height;
                    var recBox = box;

                    Bitmap? bandBmp = null;
                    Bitmap? orientedBmp = null;
                    Bitmap baseSource = enhancedBmp;
                    if (bandCropped)
                    {
                        bandBmp = CropBitmap(
                            enhancedBmp,
                            new PhysicalRect(0, bandTop, enhancedBmp.Width, bandBottom - bandTop));
                        if (bandBmp != null)
                        {
                            baseSource = bandBmp;
                            // 词框坐标系同步收缩：后续投影切分/比例兜底/OcrLine 都以 recBox 为基准
                            recBox = new PhysicalRect(box.X, box.Y + bandTop, box.Width, bandBottom - bandTop);
                        }
                        else
                        {
                            bandCropped = false; // 裁剪失败退回整框
                        }
                    }

                    // ===== CLASSIFIER (optional) =====
                    var clsStart = sw.Elapsed;
                    float clsAngle = 0f;
                    bool clsNeedRotate = false;
                    if (holder.ClsSession != null)
                    {
                        var clsInput = PreprocessCls(baseSource);
                        try
                        {
                            (clsAngle, clsNeedRotate) = RunClassifier(holder.ClsSession, clsInput);
                        }
                        finally
                        {
                            // [池化] chw 归还：RunClassifier 内 using 已释放 outputs，数组再无引用。
                            ArrayPool<float>.Shared.Return(clsInput);
                        }
                    }
                    classifierTotal += sw.Elapsed - clsStart;

                    if (clsNeedRotate) orientedBmp = Rotate180(baseSource);
                    var recSource = orientedBmp ?? (bandBmp != null ? bandBmp : (Bitmap)enhancedBmp.Clone());

                    prepLines.Add((lineIdx, box, recSource, recBox, clsAngle, clsNeedRotate, bandBmp, orientedBmp));
                }

                LastRecCacheHits = recCacheHits;
                if (recCacheHits > 0 && _logger.IsEnabled(LogLevel.Debug))
                    _logger.LogDebug("RecCache: {Hits}/{Total} lines reused from same-frame line cache", recCacheHits, detBoxes.Count);

                // ===== 批处理 RECOGNIZER (分批，支持动态 Batch 维度 [-1, 3, 48, -1]) =====
                int[]? recognitionOrder = null;
                if (explicitRectangle && prepLines.Count > MaxRecBatchSize)
                {
                    ct.ThrowIfCancellationRequested();
                    var widths = prepLines.Select(line => GetRecognizerInputWidth(line.BaseSource, out _)).ToArray();
                    recognitionOrder = RecognizerBatchPlanner.TryGroupByWidth(widths, MaxRecBatchSize);
                }

                for (int bStart = 0; bStart < prepLines.Count; bStart += MaxRecBatchSize)
                {
                    ct.ThrowIfCancellationRequested();
                    int bCount = Math.Min(MaxRecBatchSize, prepLines.Count - bStart);

                    var recInputs = new (float[] Input, int Width)[bCount];
                    (string Text, float Confidence)[] batchDecoded;
                    TimeSpan recStart;
                    try
                    {
                        for (int k = 0; k < bCount; k++)
                        {
                            ct.ThrowIfCancellationRequested();
                            int prepIndex = recognitionOrder?[bStart + k] ?? bStart + k;
                            recInputs[k] = PreprocessRec(prepLines[prepIndex].BaseSource);
                        }

                        ct.ThrowIfCancellationRequested();
                        recStart = sw.Elapsed;
                        batchDecoded = RunRecognizerBatch(holder.RecSession, recInputs, holder.CharDictionary);
                    }
                    finally
                    {
                        foreach (var ri in recInputs)
                        {
                            if (ri.Input is not null) ArrayPool<float>.Shared.Return(ri.Input);
                        }
                    }
                    recognizerTotal += sw.Elapsed - recStart;

                    for (int k = 0; k < bCount; k++)
                    {
                        ct.ThrowIfCancellationRequested();
                        int prepIndex = recognitionOrder?[bStart + k] ?? bStart + k;
                        var item = prepLines[prepIndex];
                        var (recText, recConfidence) = batchDecoded[k];

                        string? cacheText = string.IsNullOrWhiteSpace(recText) ? null : recText;
                        if (cacheText == null)
                        {
                            // 空结果同样入缓存：避免带扩展重试时空行再跑一遍 rec
                            SetRecLineCache(frame.Bitmap, frame.Region, wordDetections,
                                new RecLineCacheEntry(item.Box, null, Array.Empty<OcrWord>(), "none", item.ClsAngle, recConfidence, item.RecBox));
                            continue;
                        }

                        // 词框解析三级策略（spec 8.3）：
                        // 1) 垂直投影精确切分（含自适应阈值重试 + 多余段合并修复）；
                        // 2) 受约束最优切分（DP 在墨水最少处下刀，处理粘连/噪声）；
                        // 3) 加权比例法兜底（字符区间估计，置信度最低）。
                        IReadOnlyList<OcrWord> words;
                        string wordStrategy;
                        var segmentationBox = wordDetections != null && !item.ClsNeedRotate
                            ? OcrRegionSelector.ClipWordGeometryToParallelRow(wordDetections, item.Box, item.RecBox)
                            : item.RecBox;
                        using var segmentationBitmap = segmentationBox != item.RecBox
                            ? CropBitmap(item.BaseSource, new PhysicalRect(0, segmentationBox.Y - item.RecBox.Y,
                                segmentationBox.Width, segmentationBox.Height))
                            : null;
                        if (segmentationBitmap == null) segmentationBox = item.RecBox;

                        bool hasSegments = ProjectionWordSegmenter.TrySegmentOrConstrained(
                            segmentationBitmap ?? item.BaseSource, recText, segmentationBox, frame.Region,
                            item.ClsNeedRotate, item.LineIdx, _isPlausibleWord, out var segWords, out var segDetail);
                        if (!hasSegments && segmentationBitmap != null)
                        {
                            // Preserve the original segmentation fallback if the narrower band has no usable ink.
                            segmentationBox = item.RecBox;
                            hasSegments = ProjectionWordSegmenter.TrySegmentOrConstrained(
                                item.BaseSource, recText, segmentationBox, frame.Region,
                                item.ClsNeedRotate, item.LineIdx, _isPlausibleWord, out segWords, out segDetail);
                        }
                        if (hasSegments)
                        {
                            words = segWords;
                            wordStrategy = segDetail == "constrained" ? "constrained" : $"projection({segDetail})";
                        }
                        else
                        {
                            // 比例法兜底的词框需屏幕绝对坐标（与投影/受约束切分一致）
                            var lineScreenBox = new PhysicalRect(
                                item.RecBox.X + frame.Region.X, item.RecBox.Y + frame.Region.Y, item.RecBox.Width, item.RecBox.Height);
                            words = BuildWords(recText, lineScreenBox, item.LineIdx);
                            wordStrategy = "proportional";
                        }
                        lineResults[item.LineIdx] = (recText, words, wordStrategy, item.ClsAngle, recConfidence, segmentationBox);
                        SetRecLineCache(frame.Bitmap, frame.Region, wordDetections,
                            new RecLineCacheEntry(item.Box, recText, words, wordStrategy, item.ClsAngle, recConfidence, segmentationBox));
                    }
                }
            }
            finally
            {
                foreach (var item in prepLines)
                {
                    item.BaseSource.Dispose();
                    item.BandBmp?.Dispose();
                    item.OrientedBmp?.Dispose();
                }
            }

            // 按检测顺序组装行，保证日志与行序稳定
            var lines = new List<OcrLine>();
            for (int lineIdx = 0; lineIdx < detBoxes.Count; lineIdx++)
            {
                var res = lineResults[lineIdx];
                if (res.Text == null) continue;

                // detBoxes 是截图位图内的 0-based 局部坐标（DbPostprocess 按位图尺寸计算）。
                // 而 WordSelector 用屏幕绝对坐标的鼠标比对，若直接返回局部坐标将永远 miss →
                // “未检测到可翻译的单词 / 单词识别不可用”。因此：
                //   - CropBitmap 用局部 box（它相对 frame.Bitmap 裁剪）；
                //   - OcrLine/OcrWord 用平移到屏幕绝对坐标的 screenBox（frame.Region 是屏幕坐标）。
                // 注意用 RecBox（主墨水带裁剪后的实际识别框），词框坐标系与它一致。
                var recBox = res.RecBox;
                var screenBox = new PhysicalRect(
                    recBox.X + frame.Region.X,
                    recBox.Y + frame.Region.Y,
                    recBox.Width,
                    recBox.Height);

                if (_logger.IsEnabled(Microsoft.Extensions.Logging.LogLevel.Debug))
                {
                    // Keep geometry and length available for diagnosis without logging recognized content.
                    var detail = string.Join(" | ",
                        res.Words.Select(w => $"len={w.Text.Length}({w.Box.X},{w.Box.Y} {w.Box.Width}x{w.Box.Height})"));
                    _logger.LogDebug(
                        "WordBox: strategy={Strategy} words={Count} confidence={Confidence:F3} line={Idx} lineBox=({X},{Y} {W}x{H}) detail=[{Detail}]",
                        res.Strategy, res.Words.Count, res.Confidence, lineIdx,
                        screenBox.X, screenBox.Y, screenBox.Width, screenBox.Height, detail);
                }
                lines.Add(new OcrLine(screenBox, res.Words, res.Text, res.Angle, res.Confidence));
            }

            // det 偶尔把相隔大片空白的两处文字合并成一个检测框（如左右两页中间隔空白），
            // 导致行框/选区横跨空白区 → 按词框间大空隙拆成独立行。
            var gapStart = sw.Elapsed;
            int beforeGapSplit = lines.Count;
            lines = LineGapSplitter.SplitLines(lines);
            postprocessAccum += sw.Elapsed - gapStart;
            if (lines.Count != beforeGapSplit && _logger.IsEnabled(LogLevel.Debug))
                _logger.LogDebug("LineGapSplit: {Before} lines split into {After}", beforeGapSplit, lines.Count);

            // 行首图标单符号清理（?/0/• 等），同步收紧行框改善选区。
            var glyphStart = sw.Elapsed;
            lines = LeadingGlyphCleaner.Clean(lines, out int glyphCleaned);
            postprocessAccum += sw.Elapsed - glyphStart;
            if (glyphCleaned > 0 && _logger.IsEnabled(LogLevel.Debug))
                _logger.LogDebug("LeadingGlyphClean: removed leading glyph on {Count} lines", glyphCleaned);

            // ===== POSTPROCESS =====
            // 真实计入 CloseMask+DbPostprocess(已累加至 postprocessAccum)+LineGapSplitter+LeadingGlyphCleaner
            // Detector 仅计 Session.Run，避免形态学/连通域开销污染推理指标
            var postprocessElapsed = postprocessAccum;

            sw.Stop();

            var timings = new OcrTimings(
                preprocess + (anchorPassTimings?.Preprocess ?? TimeSpan.Zero),
                detectorElapsed + (anchorPassTimings?.Detector ?? TimeSpan.Zero),
                classifierTotal + (anchorPassTimings?.Classifier ?? TimeSpan.Zero),
                recognizerTotal + (anchorPassTimings?.Recognizer ?? TimeSpan.Zero),
                postprocessElapsed + (anchorPassTimings?.Postprocess ?? TimeSpan.Zero));

            var result = new OcrLayoutResult(
                frame.Region,
                lines,
                timings,
                DateTimeOffset.Now,
                DpiX: 96,
                DpiY: 96,
                EngineName: EngineName,
                FromCache: false);

            if (anchorLine >= 0 && wordAnchor is { } wordPoint)
            {
                ct.ThrowIfCancellationRequested();
                var selection = _wordSelector.SelectWord(result, wordPoint);
                // Exact word hits outrank nearby words. Otherwise keep the complete
                // focus band and reuse detection and the recognized anchor line.
                if (selection.NoTextFound || !selection.Box.Contains(wordPoint))
                {
                    return await RecognizeCoreAsync(frame, focusBand, forceCpu: true, explicitRectangle: false, ct,
                        anchorPassTimings: timings).ConfigureAwait(false);
                }
            }

            _logger.LogInformation(
                "OCR finished: Engine={EngineName} Lines={LineCount} PreprocessMs={PreprocessMs} DetectorMs={DetectorMs} ClassifierMs={ClassifierMs} RecognizerMs={RecognizerMs} PostprocessMs={PostprocessMs}",
                EngineName,
                result.LineCount,
                timings.Preprocess.TotalMilliseconds,
                timings.Detector.TotalMilliseconds,
                timings.Classifier.TotalMilliseconds,
                timings.Recognizer.TotalMilliseconds,
                timings.Postprocess.TotalMilliseconds);

            return result;
        }
        catch (OnnxRuntimeException ex) when (attemptedDml)
        {
            _dmlFailed = true;
            PublishProvider(_sessionGeneration, "CPU");
            ClearFrameCaches();
            _logger.LogWarning(ex, "DirectML OCR inference failed; using CPU for OCR until the accelerator is re-enabled");
            return await RecognizeCoreAsync(frame, focusBand, forceCpu: true, explicitRectangle, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException oce)
        {
            throw OcrException.Cancelled(oce.Message, oce);
        }
        catch (OcrException)
        {
            throw;
        }
        catch (Exception ex)
        {
            throw OcrException.InferenceFailed(ex.Message, ex);
        }
    }

    private void ClearFrameCaches()
    {
        lock (_detCacheLock)
        {
            _detCacheBitmap = null;
            _detCacheBoxes = null;
        }
        lock (_recCacheLock)
        {
            _recCacheBitmap = null;
            _recCacheWordDetections = null;
            _recCache = null;
        }
    }

    // ==================== DETECTOR ====================

    private static readonly float[] DetMean = new[] { 0.485f, 0.456f, 0.406f };
    private static readonly float[] DetStd = new[] { 0.229f, 0.224f, 0.225f };
    // 自适应 det 输入上限：大截图（≥800）用 800 节省 ~30% det 耗时（1200×720 块 → 800 边长面积约 0.44×），
    // 小截图（<800，如 372×80 单词）保持 960 以保留小字号召回。
    private const int DetMaxSideLenLarge = 800;
    private const int DetMaxSideLenSmall = 960;
    private const int AdaptiveThreshold = 800;

    // HWC→CHW 归一化查表：每字节一次浮点乘减与除法预烘焙成 256 项查表，
    // 转换循环退化为纯内存拷贝，大帧预处理从 ~20ms 降到 ~5ms。
    private static readonly float[] DetLutB;
    private static readonly float[] DetLutG;
    private static readonly float[] DetLutR;

    static PaddleOcrV6Engine()
    {
        DetLutB = new float[256];
        DetLutG = new float[256];
        DetLutR = new float[256];
        for (int i = 0; i < 256; i++)
        {
            float v = i / 255f;
            DetLutB[i] = (v - DetMean[0]) / DetStd[0];
            DetLutG[i] = (v - DetMean[1]) / DetStd[1];
            DetLutR[i] = (v - DetMean[2]) / DetStd[2];
        }
    }

    private static (float[] Input, float ScaleW, float ScaleH, int InputW, int InputH) PreprocessDet(Bitmap src)
    {
        int srcW = src.Width, srcH = src.Height;

        // 自适应上限：大截图 (max(srcW,srcH)≥800) 用 800，小截图用 960。
        // 大 1200×720 块 → 800 上限 det 输入面积 800×480=384k vs 960×576=553k，节省 ~30%；
        // 小 372×80 单词保持 960 时不降采样，保留小字号召回。
        // 与上游 PaddleOCR 一致：只把大图缩放到边长上限，小帧保持原生分辨率（ratio ≤ 1）。
        // 旧实现会把小截图放大到长边 960（Word 起捕 300x100 → 960x320，面积约 10 倍），
        // det 每次多付 ~300ms；放大不带来任何信息量，只会增加计算量。
        //
        // 高 DPI 降采样比下限（0.4）：高缩放屏（如 200%）下块选首捕经 DpiScale 放大到
        // 2400x1440，固定 800 上限意味着 3x 降采样（96 DPI 仅 1.5x）——GDI+ 缩小的
        // 预滤波有限，3x 下细笔画欠采样断裂，且 pred map 量化步长放大到 12 物理px/px
        // （96 DPI 为 6px/px），det 框误差与行间隙同量级 → 行框吃进邻行 → rec 读到
        // "一行半"输出乱码（历史回归：200% 屏块选乱码/选块内容错）。
        // 0.4 折中：200% 帧 det 输入 960x576，输入内最小字高 9.6px 仍高于 96 DPI
        // 水平（8px）20%，配 HighQualityBicubic 预滤波保笔画连续；det 面积较 0.5
        // （1200x720）降 36%，耗时约 -270ms（实测 736→~470ms）。
        // 96/150 DPI 帧 ratio≥0.4 完全不受影响。
        int limit = (srcW >= AdaptiveThreshold || srcH >= AdaptiveThreshold) ? DetMaxSideLenLarge : DetMaxSideLenSmall;
        limit = Math.Max(limit, (int)Math.Ceiling(Math.Max(srcW, srcH) * 0.4));
        float ratio = Math.Min(1f, Math.Min((float)limit / srcW, (float)limit / srcH));
        int resizeW = Math.Max(1, (int)Math.Round(srcW * ratio));
        int resizeH = Math.Max(1, (int)Math.Round(srcH * ratio));

        // PP-OCR det expects multiples of 32
        int inputW = (resizeW + 31) / 32 * 32;
        int inputH = (resizeH + 31) / 32 * 32;

        float scaleW = (float)resizeW / srcW;
        float scaleH = (float)resizeH / srcH;

        using var resized = new Bitmap(inputW, inputH, PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(resized))
        {
            // HighQualityBicubic：缩小方向内置盒式预滤波（Bilinear 为纯点采样，
            // 高倍缩小会欠采样采断细笔画——200% 屏 3x 降采样乱码的成因之一）
            g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
            g.Clear(Color.Black);
            g.DrawImage(src, new Rectangle(0, 0, resizeW, resizeH), 0, 0, srcW, srcH, GraphicsUnit.Pixel);
        }

        // [池化] byte 租借：仅方法内生命周期，LockBits 拷贝进 chw 后即还池。
        // det 输入最大 ~960×992×4 ≈ 3.8MB，此前每次热键全新分配，是 Gen0 压力主源之一。
        // 注意 Marshal.Copy 长度用精确像素字节数而非 Rent 后的数组长度。
        var bytes = ArrayPool<byte>.Shared.Rent(inputW * inputH * 4);
        float[] chw;
        try
        {
            var bmpData = resized.LockBits(new Rectangle(0, 0, inputW, inputH), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
            try
            {
                Marshal.Copy(bmpData.Scan0, bytes, 0, inputW * inputH * 4);
            }
            finally
            {
                resized.UnlockBits(bmpData);
            }

            // HWC (BGRA32) -> CHW，通道顺序 BGR（与 PaddleOCR DecodeImage img_mode=BGR 一致）。
            // 注意：PaddleOCR 对 BGR 图像直接按 [0.485, 0.456, 0.406] 逐通道归一化，
            // 即 B 通道用 0.485、R 通道用 0.406（历史怪癖，勿"修正"成 RGB 顺序，
            // 否则与模型训练分布不符，检测框召回率明显下降）。
            // 单遍线性循环 + 查表：字节序与三平面索引同步递增，无乘法索引重算；
            // 归一化预烘焙为 LUT，内循环仅剩 3 次查表写入。
            // [池化] chw 租借：数组逃逸给 RunDetector→DenseTensor（零拷贝包装，
            // 允许超长后备数组），由调用方在 session.Run 完成后归还
            // （见 RecognizeAsync det 分支的 pooledDetInput finally）。
            chw = ArrayPool<float>.Shared.Rent(3 * inputH * inputW);
            int hw = inputH * inputW;
            int plane2 = 2 * hw;
            int srcIdx = 0;
            for (int chwIdx = 0; chwIdx < hw; chwIdx++, srcIdx += 4)
            {
                chw[chwIdx] = DetLutB[bytes[srcIdx]];
                chw[hw + chwIdx] = DetLutG[bytes[srcIdx + 1]];
                chw[plane2 + chwIdx] = DetLutR[bytes[srcIdx + 2]];
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(bytes);
        }

        return (chw, scaleW, scaleH, inputW, inputH);
    }

    private static IDisposableReadOnlyCollection<DisposableNamedOnnxValue> RunDetectorInference(
        InferenceSession session, float[] input,
        int inputW, int inputH)
    {
        var inputMeta = session.InputMetadata;
        var inputName = inputMeta.Keys.First();
        var dims = new[] { 1, 3, inputH, inputW };

        var tensor = new DenseTensor<float>(input.AsMemory(0, 3 * inputH * inputW), dims);
        var inputValues = NamedOnnxValue.CreateFromTensor(inputName, tensor);
        return session.Run(new[] { inputValues });
    }

    internal static List<PhysicalRect> DbPostprocess(
        Tensor<float> prediction, int inputW, int inputH,
        float scaleW, float scaleH,
        int origW, int origH)
    {
        var shape = prediction.Dimensions;
        if (shape.Length is < 2 or > 4) return [];

        // Consume the contiguous ORT buffer while its owning outputs are alive.
        ReadOnlySpan<float> map = prediction is DenseTensor<float> dense && !dense.IsReversedStride
            ? dense.Buffer.Span
            : prediction.ToArray();
        return DbPostprocess(map, shape[^1], shape[^2], inputW, inputH, scaleW, scaleH, origW, origH);
    }

    internal static List<PhysicalRect> DbPostprocess(
        ReadOnlySpan<float> predMap, int outW, int outH,
        int inputW, int inputH,
        float scaleW, float scaleH,
        int origW, int origH)
    {
        // Simple DB threshold + box extraction
        // 阈值与 PP-OCRv6_medium_det inference.yml 的 DBPostProcess 一致：
        // thresh=0.2, box_thresh=0.45, unclip_ratio=1.4
        const float thresh = 0.2f;
        const float boxThresh = 0.45f;
        const int minSize = 3;

        // 1. Threshold: create binary mask
        var mask = new byte[outH * outW];
        for (int i = 0; i < predMap.Length && i < mask.Length; i++)
        {
            mask[i] = predMap[i] > thresh ? (byte)1 : (byte)0;
        }

        // 形态学闭运算（先膨胀后腐蚀，3×3 一轮）：桥接细体字/小字号在低分辨率
        // 缩放下的 ≤2px 笔画断缝，避免连通域提取把同一行切成多个碎片。
        // 闭运算不改变大连通域外轮廓；行间空隙通常 ≥6px（输入尺度），不会粘连相邻行。
        mask = CloseMask(mask, outW, outH);

        // 2. Simple connected components via flood-fill (bounding boxes per component)
        // Consume each foreground pixel as it enters the queue.
        var frontier = new Queue<(int X, int Y)>();
        var boxes = new List<PhysicalRect>();

        // Downscale factor from det input to pred map
        float predScaleX = (float)inputW / outW;
        float predScaleY = (float)inputH / outH;

        for (int y = 0; y < outH; y++)
        {
            for (int x = 0; x < outW; x++)
            {
                int idx = y * outW + x;
                if (mask[idx] == 0) continue;

                // BFS flood fill
                frontier.Enqueue((x, y));
                mask[idx] = 0;
                int minX = x, maxX = x, minY = y, maxY = y;
                float sumVal = 0;
                int count = 0;

                while (frontier.TryDequeue(out var point))
                {
                    var (cx, cy) = point;
                    var ci = cy * outW + cx;
                    if (ci < predMap.Length) sumVal += predMap[ci];
                    count++;
                    if (cx < minX) minX = cx;
                    if (cx > maxX) maxX = cx;
                    if (cy < minY) minY = cy;
                    if (cy > maxY) maxY = cy;

                    // 4 neighbors
                    if (cx > 0)
                    {
                        var ni = cy * outW + cx - 1;
                        if (mask[ni] == 1) { mask[ni] = 0; frontier.Enqueue((cx - 1, cy)); }
                    }
                    if (cx < outW - 1)
                    {
                        var ni = cy * outW + cx + 1;
                        if (mask[ni] == 1) { mask[ni] = 0; frontier.Enqueue((cx + 1, cy)); }
                    }
                    if (cy > 0)
                    {
                        var ni = (cy - 1) * outW + cx;
                        if (mask[ni] == 1) { mask[ni] = 0; frontier.Enqueue((cx, cy - 1)); }
                    }
                    if (cy < outH - 1)
                    {
                        var ni = (cy + 1) * outW + cx;
                        if (mask[ni] == 1) { mask[ni] = 0; frontier.Enqueue((cx, cy + 1)); }
                    }
                }

                if (count == 0) continue;
                if ((maxX - minX + 1) < minSize || (maxY - minY + 1) < minSize) continue;
                if (sumVal / count < boxThresh) continue;

                // Map back to original image coordinates:
                // pred coords -> det input coords (via predScale) -> scaled resize coords (via 1/scale)
                int rx1 = (int)Math.Round(minX * predScaleX / scaleW);
                int ry1 = (int)Math.Round(minY * predScaleY / scaleH);
                int rx2 = (int)Math.Round((maxX + 1) * predScaleX / scaleW);
                int ry2 = (int)Math.Round((maxY + 1) * predScaleY / scaleH);

                // Unclip: PP-OCR standard expands box around its centroid.
                // DB threshold yields a tight pixel-stroke bounding box (e.g. 9-13px height
                // for 24px text). Standard formula (per PaddleOCR ppocr/postprocess/db_postprocess.py):
                //   perimeter = 2*(w+h), area = w*h, dist = area * unclip_ratio / perimeter
                // unclip_ratio=1.4 与 inference.yml DBPostProcess 一致。
                int w0 = rx2 - rx1, h0 = ry2 - ry1;
                if (w0 <= 0 || h0 <= 0) continue;
                float perimeter = 2f * (w0 + h0);
                float area = (float)w0 * h0;
                float unclipRatio = 1.4f;
                float dist = (area * unclipRatio) / Math.Max(perimeter, 1f);
                int dx = (int)Math.Round(dist);
                int dy = (int)Math.Round(dist);
                // Minimum vertical expansion: ensure we cover at least a typical glyph margin.
                // For very thin boxes (h=6-12px) the dist formula still gives a small value,
                // so clamp dy to at least half the original height to guarantee expansion.
                int minDy = (int)Math.Round(h0 * 0.75);
                dy = Math.Max(dy, minDy);
                rx1 = Math.Max(0, rx1 - dx);
                ry1 = Math.Max(0, ry1 - dy);
                rx2 = Math.Min(origW, rx2 + dx);
                ry2 = Math.Min(origH, ry2 + dy);

                int w = rx2 - rx1, h = ry2 - ry1;
                if (w <= 0 || h <= 0) continue;
                boxes.Add(new PhysicalRect(rx1, ry1, w, h));
            }
        }

        // Merge vertically-overlapping boxes that belong to the same text line.
        // Flood-fill tends to fragment a single line into multiple thin slivers;
        // merge any two boxes whose vertical ranges overlap significantly.
        // 水平间距约束：仅限同一行内的分片（词间空隙级别）才允许合并；
        // 无约束时垂直范围重叠的两处分离文字（分栏/被图隔开的两段文字）会被
        // 链式合并成横跨大片空白的巨型框，导致选区“中间断开却连通到附近其他文本”。
        boxes.Sort((a, b) =>
        {
            int dx = a.X.CompareTo(b.X);
            if (dx != 0) return dx;
            return a.Y.CompareTo(b.Y);
        });

        var merged = new List<PhysicalRect>();
        foreach (var b in boxes)
        {
            bool absorbed = false;
            for (int i = 0; i < merged.Count; i++)
            {
                var m = merged[i];
                // Vertical overlap ratio
                int vInt = Math.Min(b.Bottom, m.Bottom) - Math.Max(b.Y, m.Y);
                int vMin = Math.Min(b.Height, m.Height);
                if (vInt <= vMin * 0.3)
                    continue;

                // 同行分片水平上必然邻近：允许的水平空隙随行高缩放
                // （词间空隙约 0.2-0.5 倍行高，0.5 上限留足 unclip 后的余量）。
                int hGap = b.X - m.Right;
                int maxMergeGap = Math.Max(6, (int)Math.Round(vMin * 0.5));
                if (hGap > maxMergeGap)
                    continue;

                // Same line → union
                int nx1 = Math.Min(m.X, b.X);
                int ny1 = Math.Min(m.Y, b.Y);
                int nx2 = Math.Max(m.Right, b.Right);
                int ny2 = Math.Max(m.Bottom, b.Bottom);
                merged[i] = new PhysicalRect(nx1, ny1, nx2 - nx1, ny2 - ny1);
                absorbed = true;
                break;
            }
            if (!absorbed) merged.Add(b);
        }
        boxes = merged;

        // Final vertical fine-tune: DB 框贴字形笔画，缺 ascender/descender 余量，
        // 按盒子自身高度上下比例扩展（并带绝对像素下限）。
        // 历史教训：旧实现按固定帧高比例强制 clamp 盒高（900px 帧 → 至少 32px），
        // 小字体（12-14px 代码）被硬撑高后 crop 吃进相邻行污染 rec 输入，
        // 大标题又被上限压扣；比例扩展两头不失真。
        for (int i = 0; i < boxes.Count; i++)
        {
            var b = boxes[i];
            int pad = Math.Max(2, (int)Math.Round(b.Height * 0.25));
            int ny1 = Math.Max(0, b.Y - pad);
            int ny2 = Math.Min(origH, b.Bottom + pad);
            boxes[i] = new PhysicalRect(b.X, ny1, b.Width, ny2 - ny1);
        }

        // Sort by Y, then X (reading order)
        boxes.Sort((a, b) =>
        {
            int dy = a.Y.CompareTo(b.Y);
            if (Math.Abs(dy) > Math.Max(a.Height, b.Height) / 2) return dy;
            return a.X.CompareTo(b.X);
        });

        return boxes;
    }

    /// <summary>
    /// 3×3 形态学闭运算（先膨胀后腐蚀，一轮）：填充 ≤2px 的细缝而不改变大区域外轮廓。
    /// 膨胀时越界按背景处理（区域只向内生长）；腐蚀时越界按前景处理，
    /// 避免贴边区域被削掉 1px。
    /// </summary>
    internal static byte[] CloseMask(byte[] mask, int w, int h)
    {
        var dilated = new byte[w * h];
        if (w == 0 || h == 0) return dilated;

        var closed = new byte[w * h];
        // A centered 3×3 square is separable into vertical and horizontal three-pixel reductions.
        var padded = new byte[w + 2];
        var vertical = padded.AsSpan(1, w);
        for (int pass = 0; pass < 2; pass++)
        {
            bool dilate = pass == 0;
            var source = dilate ? mask : dilated;
            var target = dilate ? dilated : closed;
            for (int y = 0; y < h; y++)
            {
                // Repeating the edge neighbor is equivalent to omitting it for both OR and AND.
                int above = Math.Max(y - 1, 0) * w;
                int below = Math.Min(y + 1, h - 1) * w;
                Reduce(source.AsSpan(above, w), source.AsSpan(y * w, w), source.AsSpan(below, w),
                    vertical, dilate, normalize: dilate);

                padded[0] = vertical[0];
                padded[^1] = vertical[^1];
                Reduce(padded.AsSpan(0, w), vertical, padded.AsSpan(2, w), target.AsSpan(y * w, w),
                    dilate, normalize: false);
            }
        }
        return closed;

        static void Reduce(ReadOnlySpan<byte> a, ReadOnlySpan<byte> b, ReadOnlySpan<byte> c,
            Span<byte> result, bool dilate, bool normalize)
        {
            int i = 0;
            if (Vector.IsHardwareAccelerated)
            {
                int width = Vector<byte>.Count;
                for (; i <= result.Length - width; i += width)
                {
                    var va = new Vector<byte>(a[i..]);
                    var vb = new Vector<byte>(b[i..]);
                    var vc = new Vector<byte>(c[i..]);
                    // The detector mask is binary. Preserve the contract that only byte 1 is on.
                    var value = dilate ? va | vb | vc : va & vb & vc;
                    if (normalize)
                        value = (Vector.Equals(va, Vector<byte>.One) | Vector.Equals(vb, Vector<byte>.One) |
                                 Vector.Equals(vc, Vector<byte>.One)) & Vector<byte>.One;
                    value.CopyTo(result[i..]);
                }
            }
            for (; i < result.Length; i++)
            {
                if (normalize)
                    result[i] = (byte)((a[i] == 1 || b[i] == 1 || c[i] == 1) ? 1 : 0);
                else
                    result[i] = dilate ? (byte)(a[i] | b[i] | c[i]) : (byte)(a[i] & b[i] & c[i]);
            }
        }
    }

    // ==================== CLASSIFIER ====================

    private static readonly float[] ClsMean = new[] { 0.5f, 0.5f, 0.5f };
    private static readonly float[] ClsStd = new[] { 0.5f, 0.5f, 0.5f };
    // 官方 cls_image_shape = 3x48x192（ch_ppocr_mobile cls 固定输入）。
    // 等比缩放到高 48，宽不足 192 右侧补黑——勿用正方形 letterbox，
    // 否则与导出模型的固定输入 shape 不符或产生拉伸失真。
    private const int ClsW = 192;
    private const int ClsH = 48;

    private static float[] PreprocessCls(Bitmap src)
    {
        float ratio = (float)ClsH / src.Height;
        int dw = Math.Clamp((int)Math.Round(src.Width * ratio), 1, ClsW);

        using var resized = new Bitmap(ClsW, ClsH, PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(resized))
        {
            g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.Bilinear;
            g.Clear(Color.Black);
            g.DrawImage(src, new Rectangle(0, 0, dw, ClsH), 0, 0, src.Width, src.Height, GraphicsUnit.Pixel);
        }

        // [池化] 固定尺寸 192×48：byte 仅方法内使用；chw 租借后逃逸给 RunClassifier，
        // 由调用方在推理完成后归还（cls 逐行串行执行，池命中率高）。
        var bytes = ArrayPool<byte>.Shared.Rent(ClsW * ClsH * 4);
        float[] chw;
        try
        {
            var bmpData = resized.LockBits(new Rectangle(0, 0, ClsW, ClsH), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
            try { Marshal.Copy(bmpData.Scan0, bytes, 0, ClsW * ClsH * 4); }
            finally { resized.UnlockBits(bmpData); }

            chw = ArrayPool<float>.Shared.Rent(3 * ClsH * ClsW);
            int hw = ClsH * ClsW;
            for (int i = 0; i < hw; i++)
            {
                int bi = i * 4;
                byte b = bytes[bi], g = bytes[bi + 1], r = bytes[bi + 2];
                chw[i] = ((r / 255f) - ClsMean[0]) / ClsStd[0];
                chw[hw + i] = ((g / 255f) - ClsMean[1]) / ClsStd[1];
                chw[2 * hw + i] = ((b / 255f) - ClsMean[2]) / ClsStd[2];
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(bytes);
        }
        return chw;
    }

    private static (float Angle, bool NeedRotate) RunClassifier(InferenceSession session, float[] input)
    {
        var inputName = session.InputMetadata.Keys.First();
        var dims = new[] { 1, 3, ClsH, ClsW };
        // [池化] 同 RunDetector：租借数组可能超长，切片到精确张量长度后零拷贝包装。
        var tensor = new DenseTensor<float>(input.AsMemory(0, 3 * ClsH * ClsW), dims);
        var inputValues = NamedOnnxValue.CreateFromTensor(inputName, tensor);
        using var outputs = session.Run(new[] { inputValues });
        var arr = outputs.First().AsTensor<float>().ToArray();

        // Output shape [1, 2]; label 0 = 0 deg, label 1 = 180 deg
        if (arr.Length < 2) return (0f, false);
        // Softmax threshold：与官方 cls_thresh=0.9 对齐，仅高置信倒置才翻转，
        // 避免正常行被误判 180° 导致整行识别失败
        float sum = (float)(Math.Exp(arr[0]) + Math.Exp(arr[1]));
        float p0 = (float)Math.Exp(arr[0]) / sum;
        float p1 = (float)Math.Exp(arr[1]) / sum;
        const float rotateThresh = 0.9f;
        bool need = p1 > rotateThresh && p1 > p0;
        return (need ? 180f : 0f, need);
    }

    // ==================== RECOGNIZER ====================

    private static readonly float[] RecMean = new[] { 0.5f, 0.5f, 0.5f };
    private static readonly float[] RecStd = new[] { 0.5f, 0.5f, 0.5f };
    private const int RecH = 48;
    private const int RecMinW = 48;
    // 模型导出为动态宽度（TRT 配置最大 3200）。官方静态推理用 320 + 补黑，
    // 但超宽行压缩到 320 会失真；GitHub 项目描述类长行 839×17 → naturalW 2369
    // 在 1280 下被压缩 0.54 倍导致丢字（日志 520,1070,839×17 → kdaeade 0.473），
    // 放宽至 2560 保证 1200 宽以内的段落行不失真（仍 <3200 上限）。
    private const int RecMaxW = 2560;

    private static int GetRecognizerInputWidth(Bitmap src, out int naturalWidth)
    {
        float ratio = (float)RecH / src.Height;
        naturalWidth = (int)Math.Round(src.Width * ratio);
        int targetWidth = Math.Clamp(naturalWidth, RecMinW, RecMaxW);
        return (targetWidth + 3) / 4 * 4;
    }

    private static (float[] Input, int Width) PreprocessRec(Bitmap src)
    {
        // 高度固定 RecH，宽度按纵横比缩放（与 PaddleOCR RecResizeImg 一致），
        // 右侧不足部分保留黑色背景。历史 Bug：宽行被等比“压缩”到 320 宽，
        // 纵横比失真导致长句识别错误率暴涨——这里绝不能拉伸。
        // 官方训练 image_shape 为 3x48x320，超宽行 clamp 到 RecMaxW 并右侧补黑
        // （CTC 对补黑时间步输出 blank，无副作用）。
        int targetW = GetRecognizerInputWidth(src, out int naturalW);

        using var resized = new Bitmap(targetW, RecH, PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(resized))
        {
            g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.Bilinear;
            g.Clear(Color.Black);
            // 按自然比例绘制（不拉伸）；若 naturalW 超过 targetW（clamp 场景）则等比缩到 targetW
            int drawW = Math.Min(naturalW, targetW);
            g.DrawImage(src, new Rectangle(0, 0, drawW, RecH), 0, 0, src.Width, src.Height, GraphicsUnit.Pixel);
        }

        // [池化] byte 仅方法内使用；chw 租借后逃逸给 RunRecognizer，
        // 由调用方在推理完成后归还（rec 逐行串行执行，池命中率高）。
        // rec 宽度可变（48..1280，/4 对齐），ArrayPool 按容量分桶租借天然适配。
        var bytes = ArrayPool<byte>.Shared.Rent(targetW * RecH * 4);
        float[] chw;
        try
        {
            var bmpData = resized.LockBits(new Rectangle(0, 0, targetW, RecH), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
            try { Marshal.Copy(bmpData.Scan0, bytes, 0, targetW * RecH * 4); }
            finally { resized.UnlockBits(bmpData); }

            int hw = RecH * targetW;
            chw = ArrayPool<float>.Shared.Rent(3 * hw);
            for (int i = 0; i < hw; i++)
            {
                int bi = i * 4;
                byte b = bytes[bi], g = bytes[bi + 1], r = bytes[bi + 2];
                chw[i] = ((r / 255f) - RecMean[0]) / RecStd[0];
                chw[hw + i] = ((g / 255f) - RecMean[1]) / RecStd[1];
                chw[2 * hw + i] = ((b / 255f) - RecMean[2]) / RecStd[2];
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(bytes);
        }
        return (chw, targetW);
    }

    private const int MaxRecBatchSize = 8;

    private static (string Text, float Confidence)[] RunRecognizerBatch(
        InferenceSession session,
        (float[] Input, int Width)[] inputs,
        string[] dict)
    {
        if (inputs.Length == 0) return Array.Empty<(string Text, float Confidence)>();

        int batchSize = inputs.Length;
        int maxW = 0;
        for (int i = 0; i < batchSize; i++)
        {
            if (inputs[i].Width > maxW) maxW = inputs[i].Width;
        }
        maxW = Math.Max(RecMinW, RecognizerBatchPlanner.AlignTensorWidth(maxW));

        // 单样本且宽度已对齐时直接复用，零复制
        if (batchSize == 1 && inputs[0].Width == maxW)
        {
            var (singleData, w) = inputs[0];
            var inputName = session.InputMetadata.Keys.First();
            var dims = new[] { 1, 3, RecH, w };
            var tensor = new DenseTensor<float>(singleData.AsMemory(0, 3 * RecH * w), dims);
            var inputValues = NamedOnnxValue.CreateFromTensor(inputName, tensor);
            using var outputs = session.Run(new[] { inputValues });
            return CtcGreedyDecoder.DecodeBatch(outputs.First().AsTensor<float>(), dict);
        }

        int itemHw = RecH * maxW;
        int itemFloats = 3 * itemHw;
        int totalFloats = batchSize * itemFloats;
        var batchInput = ArrayPool<float>.Shared.Rent(totalFloats);

        try
        {
            float padR = (0f - RecMean[0]) / RecStd[0];
            float padG = (0f - RecMean[1]) / RecStd[1];
            float padB = (0f - RecMean[2]) / RecStd[2];

            for (int k = 0; k < batchSize; k++)
            {
                var (chw, targetW) = inputs[k];
                int itemBase = k * itemFloats;
                int hw = RecH * targetW;

                for (int c = 0; c < 3; c++)
                {
                    int srcChBase = c * hw;
                    int dstChBase = itemBase + c * itemHw;
                    float padVal = c == 0 ? padR : (c == 1 ? padG : padB);

                    for (int y = 0; y < RecH; y++)
                    {
                        int srcRow = srcChBase + y * targetW;
                        int dstRow = dstChBase + y * maxW;
                        chw.AsSpan(srcRow, targetW).CopyTo(batchInput.AsSpan(dstRow, targetW));
                        if (maxW > targetW)
                        {
                            batchInput.AsSpan(dstRow + targetW, maxW - targetW).Fill(padVal);
                        }
                    }
                }
            }

            var inputName = session.InputMetadata.Keys.First();
            var dims = new[] { batchSize, 3, RecH, maxW };
            var tensor = new DenseTensor<float>(batchInput.AsMemory(0, totalFloats), dims);
            var inputValues = NamedOnnxValue.CreateFromTensor(inputName, tensor);
            using var outputs = session.Run(new[] { inputValues });

            return CtcGreedyDecoder.DecodeBatch(outputs.First().AsTensor<float>(), dict);
        }
        finally
        {
            ArrayPool<float>.Shared.Return(batchInput);
        }
    }

    private static (string Text, float Confidence) RunRecognizer(InferenceSession session, (float[] Input, int Width) input, string[] dict)
    {
        return RunRecognizerBatch(session, new[] { input }, dict)[0];
    }

    // Preserve the existing internal entry point used by accuracy regression tests.
    internal static (string Text, float Confidence) CtcGreedyDecode(float[] probs, int T, int C, string[] dict)
        => CtcGreedyDecoder.Decode(probs, T, C, dict);

    // ==================== UTILS ====================

    /// <summary>
    /// rec/cls 输入增强：背景色距离灰度化。
    /// 旧实现按 BT.601 亮度做灰度：对"彩色文字/渐变底"（文字与背景亮度接近、
    /// 色度差异大）会把对比度抹到接近零，rec 只能输出乱码（日志实测：营销页彩色
    /// 标题整行乱认 GtHub/tols/omunty，且随截图亚像素相位随机波动——同一区域
    /// 多次按压时好时坏）。
    /// 新实现：以逐通道中位数估计背景色（背景像素在行裁剪中占绝对多数，中位数稳定），
    /// 每像素取与背景色的最大通道差 d = max(|r-br|,|g-bg|,|b-bb|)，按鲁棒峰值
    /// （d 的 98 分位）拉伸后反转输出——d 大（离背景远 = 文字）输出深色：
    ///   1) 同时保留亮度对比与色度对比，彩色文字不再被抹掉；
    ///   2) 天然保证"浅底深字"极性，暗色主题无需显式反色分支；
    ///   3) ClearType 彩边在色距下同样表现为"离背景远"，去彩边目标保持。
    /// inverted 仅作诊断语义保留：true = 源裁剪为深色背景（均值亮度 &lt; 127）。
    /// </summary>
    internal static Bitmap EnhanceForRec(Bitmap src, out bool inverted)
    {
        int w = src.Width, h = src.Height;
        var dst = new Bitmap(w, h, PixelFormat.Format32bppArgb);
        inverted = false;

        var srcData = src.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        var dstData = dst.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.WriteOnly, PixelFormat.Format32bppArgb);
        byte[]? srcBytes = null;
        byte[]? dstBytes = null;
        try
        {
            int srcLen = srcData.Stride * h;
            srcBytes = ArrayPool<byte>.Shared.Rent(srcLen);
            Marshal.Copy(srcData.Scan0, srcBytes, 0, srcLen);

            // 第一遍：RGB 逐通道直方图（背景色中位数）+ 亮度均值（inverted 诊断标志）
            int total = w * h;
            var histB = new int[256];
            var histG = new int[256];
            var histR = new int[256];
            long lumaSum = 0;
            for (int i = 0; i < total; i++)
            {
                int j = i * 4;
                byte b = srcBytes[j], g = srcBytes[j + 1], r = srcBytes[j + 2];
                histB[b]++;
                histG[g]++;
                histR[r]++;
                lumaSum += (77 * r + 150 * g + 29 * b) >> 8;
            }

            byte bgB = MedianOf(histB, total);
            byte bgG = MedianOf(histG, total);
            byte bgR = MedianOf(histR, total);
            inverted = (double)lumaSum / total < 127;

            // 第二遍：色距 d 直方图（无 dist[] 分配，直接计数，避免 205KB/帧分配）
            var histD = new int[256];
            for (int i = 0; i < total; i++)
            {
                int j = i * 4;
                int db = Math.Abs(srcBytes[j] - bgB);
                int dg = Math.Abs(srcBytes[j + 1] - bgG);
                int dr = Math.Abs(srcBytes[j + 2] - bgR);
                int d = Math.Max(db, Math.Max(dg, dr));
                histD[d]++;
            }

            // 鲁棒拉伸上限：d 的 98 分位（避免孤立噪点把上限撑爆导致文字变浅）；
            // 过小（<16）说明整幅近乎单色（无文字），直接输出纯浅底。
            long p98Target = (long)(total * 0.98);
            int p98 = 0;
            long acc = 0;
            for (int v = 0; v < 256; v++)
            {
                acc += histD[v];
                if (acc >= p98Target)
                {
                    p98 = v;
                    break;
                }
            }

            float scale = p98 >= 16 ? 255f / p98 : 0f;

            // 预烘焙 LUT255[256]：lut[d] = 255 - min(255, d*scale)，数学等价原 Pass3 公式
            // 原三遍（直方图/dist/写回）→ 融合为两遍（直方图+直方图D，LUT查表写回），省一次全像素遍历与 dist[] 分配
            var lut = new byte[256];
            for (int d = 0; d < 256; d++)
            {
                lut[d] = (byte)(255 - Math.Min(255, d * scale));
            }

            // 第二遍融合写回：直接查表，无需 dist[]
            int dstLen = dstData.Stride * h;
            dstBytes = ArrayPool<byte>.Shared.Rent(dstLen);
            for (int y = 0; y < h; y++)
            {
                int rowOff = y * dstData.Stride;
                int srcRowOff = y * srcData.Stride;
                for (int x = 0; x < w; x++)
                {
                    int srcOff = srcRowOff + x * 4;
                    int db = Math.Abs(srcBytes[srcOff] - bgB);
                    int dg = Math.Abs(srcBytes[srcOff + 1] - bgG);
                    int dr = Math.Abs(srcBytes[srcOff + 2] - bgR);
                    int d = Math.Max(db, Math.Max(dg, dr));
                    byte val = lut[d];
                    int dstOff = rowOff + x * 4;
                    dstBytes[dstOff] = val;
                    dstBytes[dstOff + 1] = val;
                    dstBytes[dstOff + 2] = val;
                    dstBytes[dstOff + 3] = 255;
                }
            }
            Marshal.Copy(dstBytes, 0, dstData.Scan0, dstLen);
        }
        finally
        {
            if (srcBytes != null) ArrayPool<byte>.Shared.Return(srcBytes);
            if (dstBytes != null) ArrayPool<byte>.Shared.Return(dstBytes);
            src.UnlockBits(srcData);
            dst.UnlockBits(dstData);
        }
        return dst;
    }

    /// <summary>直方图中位数（下中位）：累计计数首次达到总数一半时的桶值。</summary>
    private static byte MedianOf(int[] hist, int total)
    {
        long half = (long)(total + 1) / 2;
        long acc = 0;
        for (int v = 0; v < 256; v++)
        {
            acc += hist[v];
            if (acc >= half)
                return (byte)v;
        }
        return 255;
    }

    /// <summary>
    /// 统计浅底深字灰度图（EnhanceForRec 输出已保证极性）每行暗像素数，
    /// 供主墨水带选择（<see cref="InkBandSelector"/>）。阈值 128：
    /// 背景被归一化为浅色（≥128），文字为深色（&lt;128）。
    /// </summary>
    private static int[] ComputeRowInkOnLightBackground(Bitmap gray)
    {
        int w = gray.Width, h = gray.Height;
        var rowInk = new int[h];
        var data = gray.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        byte[]? rented = null;
        try
        {
            int len = data.Stride * h;
            rented = ArrayPool<byte>.Shared.Rent(len);
            Marshal.Copy(data.Scan0, rented, 0, len);
            for (int y = 0; y < h; y++)
            {
                int rowOff = y * data.Stride;
                int count = 0;
                for (int x = 0; x < w; x++)
                {
                    if (rented[rowOff + x * 4] < 128) count++;
                }
                rowInk[y] = count;
            }
        }
        finally
        {
            if (rented != null) ArrayPool<byte>.Shared.Return(rented, clearArray: false);
            gray.UnlockBits(data);
        }
        return rowInk;
    }

    private static Bitmap? CropBitmap(Bitmap src, PhysicalRect box)
    {
        if (box.IsEmpty || box.Right > src.Width || box.Bottom > src.Height)
        {
            int x = Math.Clamp(box.X, 0, src.Width - 1);
            int y = Math.Clamp(box.Y, 0, src.Height - 1);
            int w = Math.Clamp(box.Width, 1, src.Width - x);
            int h = Math.Clamp(box.Height, 1, src.Height - y);
            box = new PhysicalRect(x, y, w, h);
        }
        if (box.Width <= 0 || box.Height <= 0) return null;

        try
        {
            var rect = new Rectangle(box.X, box.Y, box.Width, box.Height);
            return src.Clone(rect, PixelFormat.Format32bppArgb);
        }
        catch
        {
            return null;
        }
    }

    private static Bitmap? Rotate180(Bitmap src)
    {
        try
        {
            var bmp = new Bitmap(src.Width, src.Height, PixelFormat.Format32bppArgb);
            using var g = Graphics.FromImage(bmp);
            g.TranslateTransform(src.Width / 2f, src.Height / 2f);
            g.RotateTransform(180f);
            g.TranslateTransform(-src.Width / 2f, -src.Height / 2f);
            g.DrawImage(src, new Rectangle(0, 0, src.Width, src.Height));
            return bmp;
        }
        catch
        {
            return null;
        }
    }

    private static IReadOnlyList<OcrWord> BuildWords(string text, PhysicalRect lineBox, int lineIdx)
    {
        var words = new List<OcrWord>();
        if (string.IsNullOrEmpty(text)) return words;

        bool IsCjk(char c) => c >= 0x4E00 && c <= 0x9FFF || c >= 0x3400 && c <= 0x4DBF ||
                              c >= 0x3040 && c <= 0x30FF || c >= 0xAC00 && c <= 0xD7AF;
        bool IsWide(char c) => IsCjk(c) || c >= 0xFF01 && c <= 0xFF60 || c >= 0xFFE0 && c <= 0xFFE6; // 全角标点

        // 计算比例字符宽度：CJK/全角占 2 份，其他（拉丁、数字、窄标点）占 1 份。
        // 这样"English中文123"不会被简单 1/N 平分导致每个字符宽度被拉大/压缩。
        int totalUnits = 0;
        foreach (char ch in text)
        {
            if (char.IsWhiteSpace(ch)) totalUnits += 1;
            else if (IsWide(ch)) totalUnits += 2;
            else totalUnits += 1;
        }
        if (totalUnits <= 0) totalUnits = text.Length;
        int unitW = Math.Max(1, lineBox.Width / totalUnits);
        // 剩余像素让后面的字符吃掉（避免因整除截断在末端留下空隙）
        int remainder = lineBox.Width - unitW * totalUnits;

        int cursorX = lineBox.X;
        int i = 0;
        while (i < text.Length)
        {
            char c = text[i];
            if (char.IsWhiteSpace(c))
            {
                int w = unitW;
                if (remainder > 0) { w++; remainder--; }
                cursorX += w;
                i++;
                continue;
            }

            if (IsCjk(c))
            {
                int w = unitW * 2;
                if (remainder > 0) { w++; remainder--; }
                int x1 = cursorX;
                int x2 = Math.Min(lineBox.Right, x1 + w);
                var wbox = new PhysicalRect(x1, lineBox.Y, Math.Max(1, x2 - x1), lineBox.Height);
                // 比例法框为估算值，置信度低于投影/受约束切分（0.9/0.8），
                // 让选择层的 ConfidenceFloor 可感知框的可信度。
                words.Add(new OcrWord(wbox, c.ToString(), 0.6f, lineIdx));
                cursorX = x2;
                i++;
            }
            else
            {
                // Group a run of non-space non-CJK, then split at script/punctuation
                // boundaries（如 "MinSegmentWidth;" → "MinSegmentWidth" + ";"），
                // 避免选取框覆盖到紧贴的标点。
                int start = i;
                while (i < text.Length && !char.IsWhiteSpace(text[i]) && !IsCjk(text[i]))
                {
                    i++;
                }
                string chunk = text.Substring(start, i - start);
                if (chunk.Length <= 0) continue;

                var runs = TextRunSplitter.Split(chunk);
                foreach (var run in runs)
                {
                    int wordUnits = 0;
                    for (int ci = run.Start; ci < run.Start + run.Length; ci++)
                        wordUnits += IsWide(chunk[ci]) ? 2 : 1;
                    wordUnits = Math.Max(1, wordUnits);

                    int wordW = unitW * wordUnits;
                    if (remainder > 0) { wordW += Math.Min(remainder, wordUnits); remainder -= Math.Min(remainder, wordUnits); }
                    int x1 = cursorX;
                    int x2 = Math.Min(lineBox.Right, x1 + wordW);
                    int wordBoxW = Math.Max(1, x2 - x1);
                    // 在框内再收缩 3% 左右的左右边距，避免贴到邻词/框边缘
                    int pad = (int)Math.Round(wordBoxW * 0.03);
                    int nx1 = x1 + pad;
                    int nx2 = x2 - pad;
                    if (nx2 - nx1 < 2) { nx1 = x1; nx2 = x2; }
                    var wbox = new PhysicalRect(nx1, lineBox.Y, Math.Max(1, nx2 - nx1), lineBox.Height);
                    words.Add(new OcrWord(wbox, run.Slice(chunk), 0.6f, lineIdx));
                    cursorX = x2;
                }
            }
        }
        return words;
    }

    public void Dispose()
    {
        // Stop rejects new/queued users immediately. Cleanup waits asynchronously
        // for the current inference/rebuild/warm-up lease, never disposing a live Run.
        _ = _operationGate.StopAsync(() =>
        {
            DisposeLazy(_cpuInitTask);
            DisposeLazy(_dmlInitTask);
        }).ContinueWith(t => _logger.LogWarning(t.Exception, "OCR session cleanup failed"),
            CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
    }

    private void DisposeLazy(Lazy<Task<InferenceSessionsHolder>>? lazy)
    {
        _ = OcrSessionLifetime.DisposeWhenReadyAsync(lazy, DisposeSessions).ContinueWith(
            t => _logger.LogWarning(t.Exception, "OCR retired session cleanup failed"),
            CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
    }

    private void PublishProvider(int generation, string provider, bool onlyWithoutDml = false)
    {
        lock (_sessionRebuildLock)
        {
            if (generation == _sessionGeneration && !_disposed && (!onlyWithoutDml || _dmlInitTask == null))
                _activeExecutionProvider = provider;
        }
    }

    private static void DisposeSessions(InferenceSessionsHolder holder)
    {
        try { holder.DetSession?.Dispose(); }
        finally
        {
            try { holder.ClsSession?.Dispose(); }
            finally { holder.RecSession?.Dispose(); }
        }
    }

    private class InferenceSessionsHolder
    {
        public InferenceSession? DetSession;
        public InferenceSession? ClsSession;
        public InferenceSession? RecSession;
        public string[] CharDictionary = Array.Empty<string>();
    }

    private static SessionOptions CreateDmlSessionOptions()
    {
        var so = new SessionOptions
        {
            GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL,
            ExecutionMode = ExecutionMode.ORT_SEQUENTIAL
        };
        so.EnableMemoryPattern = false;
        bool dmlAttached = false;
        Exception? attachEx = null;
        try
        {
            so.AppendExecutionProvider("DML", new Dictionary<string, string> { { "device_id", "0" } });
            dmlAttached = true;
        }
        catch (Exception ex)
        {
            attachEx = ex;
            try
            {
                var m = typeof(SessionOptions).GetMethod("AppendExecutionProvider_DML");
                if (m != null)
                {
                    var p = m.GetParameters();
                    if (p.Length == 1 && p[0].ParameterType == typeof(int))
                        m.Invoke(so, new object[] { 0 });
                    else if (p.Length == 1)
                        m.Invoke(so, new object[] { 0 });
                    else
                        throw;
                    dmlAttached = true;
                }
            }
            catch { }
            if (!dmlAttached) throw attachEx!;
        }
        return so;
    }
}
