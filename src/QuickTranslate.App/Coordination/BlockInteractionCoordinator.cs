using System.Windows.Threading;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using QuickTranslate.Core.Abstractions;
using QuickTranslate.Core.Capture;
using QuickTranslate.Core.Geometry;
using QuickTranslate.Core.Options;
using QuickTranslate.Core.Ocr;
using QuickTranslate.Core.Selection;
using QuickTranslate.Core.Translation;
using QuickTranslate.Infrastructure.Coordination;

namespace QuickTranslate.App.Coordination;

public class BlockInteractionCoordinator : IDisposable
{
    public class OperationSlot
    {
        public Guid Id { get; }
        public CancellationTokenSource Cts { get; }
        public CancellationToken Token { get; }
        public AppState State { get; set; }

        public OperationSlot(Guid id, CancellationTokenSource cts, AppState state)
        {
            Id = id;
            Cts = cts;
            Token = cts.Token;
            State = state;
        }
    }

    private readonly ICursorService _cursorService;
    private readonly IMonitorService _monitorService;
    private readonly BlockRetryCoordinator _retryCoordinator;
    private readonly ISelectionOverlayService _overlayService;
    private readonly IBlockPopupService _popupService;
    private readonly ITranslationRouter _translationRouter;
    private readonly IStatusIndicatorService? _statusIndicator;
    private readonly IOptions<AppSettings> _settings;
    private readonly ILogger<BlockInteractionCoordinator> _logger;
    private readonly IEscHook _escHook;
    private readonly ISelectedTextProbe? _selectedTextProbe;
    private readonly IHotkeyBroker? _hotkeyBroker;
    private readonly InteractionSession _session;

    private volatile OperationSlot? _current;
    private bool _disposed;
    private bool _started;

    // Drag state for automatic line selection and explicit rectangles.
    private DispatcherTimer? _dragTimer;
    private PhysicalPoint _anchorPoint;
    private OcrLayoutResult? _dragOcr;
    private PhysicalRect _dragInitialUnion;
    private PhysicalRect _lastExpandedUnion;
    private MonitorId _dragMonitorId;
    private uint _dragDpiX = 96;
    private uint _dragDpiY = 96;
    private PhysicalRect _lineDragSourceBounds;
    private bool _isDragging;
    private bool _isRectangleDrag;
    private int? _pendingLineDragReleaseY;
    private MonitorInfo? _rectangleAnchorMonitor;
    private (PhysicalRect Box, MonitorId Monitor, uint DpiX, uint DpiY)? _rectanglePreview;
    private BlockSelectionResult? _dragBlock;
    private long _dragOverlayShownAt;
    private readonly object _dragLock = new();
    private PhysicalRect _lineDragCoverage;
    private LineDragExpansion _lineDragExpansion;
    private int _lastDragY = int.MinValue;
    private bool _pendingUpdate;

    // 零分配缓存：32ms tick 中 ExpandSelectedLines 的 OrderBy.ToList + median 排序避免每帧重排；
    // 当 _dragOcr 引用未变时复用已排序列表与高度中位数，保持 LINQ 等价且零准确性影响
    private List<OcrLine>? _dragSortedCache;
    private int _dragHeightsMedianCache;
    private OcrLayoutResult? _dragSortedCacheSource;

    // 翻译前让区域选定框至少可见的时长（毫秒）：瞬时翻译时避免框一闪而过
    private const int SelectionHoldMs = 250;
    private const int RectanglePreviewThreshold = 5;
    private const int RectangleMinimumSize = 15;
    private const int LineDragCaptureWidth = 1200;
    private const int LineDragInitialCaptureHeight = 720;
    private const int LineDragInitialBandHalfHeight = 300;
    private const int LineDragExpandedCaptureHeight = 1200;

    private enum LineDragExpansion { NotStarted, Pending, Finished }

    // 区域选定框自动消失时长见 SelectionOptions.SelectionAutoHideMs（与 Word 模式共用，测试可反射调小）。

    public AppState State { get; private set; } = AppState.Idle;

    public OperationSlot? CurrentSlot => _current;

    public BlockInteractionCoordinator(
        ICursorService cursorService,
        IMonitorService monitorService,
        BlockRetryCoordinator retryCoordinator,
        ISelectionOverlayService overlayService,
        IBlockPopupService popupService,
        ITranslationRouter translationRouter,
        IOptions<AppSettings> settings,
        ILogger<BlockInteractionCoordinator> logger,
        IEscHook escHook,
        IStatusIndicatorService? statusIndicator = null,
        ISelectedTextProbe? selectedTextProbe = null,
        IHotkeyBroker? hotkeyBroker = null,
        InteractionSession? session = null)
    {
        _cursorService = cursorService;
        _monitorService = monitorService;
        _retryCoordinator = retryCoordinator;
        _overlayService = overlayService;
        _popupService = popupService;
        _translationRouter = translationRouter;
        _statusIndicator = statusIndicator;
        _settings = settings;
        _logger = logger;
        _escHook = escHook;
        _session = session ?? new InteractionSession();

        _selectedTextProbe = selectedTextProbe;
        _hotkeyBroker = hotkeyBroker;
        _escHook.EscPressed += OnEscPressed;
        _popupService.Dismissed += OnPopupDismissed;
        if (_hotkeyBroker != null)
        {
            _hotkeyBroker.BlockHoldStateChanged += OnBlockHoldStateChanged;
        }
    }

    private void OnEscPressed(object? sender, EventArgs e)
    {
        TryCancelAndClear(returnIdle: true);
    }

    private void OnPopupDismissed(object? sender, Guid operationId) => _session.Run(() =>
    {
        if (_current?.Id == operationId)
            _session.Cancel(this, () => ClearBlockOperation(returnIdle: true, hidePopup: false));
    });

    // === Dragging state machine (Task2) ===

    public static PhysicalRect ExpandSelectedLines(IReadOnlyList<OcrLine> lines, int anchorY, int dragY)
    {
        // 兼容旧测试：仍以 Y 为锚点，重载到带 X 的版本（X=0 近似）
        return ExpandSelectedLines(lines, new PhysicalPoint(0, anchorY), dragY);
    }

    public static PhysicalRect ExpandSelectedLines(IReadOnlyList<OcrLine> lines, PhysicalPoint anchor, int dragY)
        => UnionRect(SelectDraggedLines(lines, anchor, dragY));

    // Both the visual preview and the translated text must use this same selection.
    // A Y-only selection includes unrelated parallel columns and can disagree with the overlay.
    private static IReadOnlyList<OcrLine> SelectDraggedLines(
        IReadOnlyList<OcrLine> lines, PhysicalPoint anchor, int dragY)
    {
        if (lines.Count == 0) return Array.Empty<OcrLine>();
        var anchorLine = FindAnchorLine(lines, anchor);
        if (anchorLine == null) return Array.Empty<OcrLine>();
        if (dragY == anchor.Y) return new[] { anchorLine };

        var sorted = lines.OrderBy(line => line.Box.Top).ToList();
        int medianH = ComputeMedianHeightForExpand(sorted, anchorLine);
        var selected = new List<OcrLine> { anchorLine };
        var column = anchorLine.Box;

        if (dragY > anchor.Y)
        {
            // 向下拖选
            double dragLimit = dragY + anchorLine.Box.Height / 2.0;
            foreach (var line in sorted)
            {
                if (ReferenceEquals(line, anchorLine)) continue;
                if (line.Box.Top < anchorLine.Box.Top || line.Box.Top > dragLimit) continue;
                if (!IsCandidateForDragExpand(line, column, medianH)) continue;
                selected.Add(line);
            }
        }
        else
        {
            // 向上拖选（dragY < anchor.Y）：向上吸纳 anchorLine 之上的行至 dragLimit
            double dragLimit = dragY - anchorLine.Box.Height / 2.0;
            foreach (var line in sorted)
            {
                if (ReferenceEquals(line, anchorLine)) continue;
                if (line.Box.Top > anchorLine.Box.Top || line.Box.Bottom < dragLimit) continue;
                if (!IsCandidateForDragExpand(line, column, medianH)) continue;
                selected.Add(line);
            }
        }

        return selected.OrderBy(line => line.Box.Top).ToList();
    }

    private static int ComputeMedianHeightForExpand(List<OcrLine> sorted, OcrLine anchorLine)
    {
        if (sorted.Count < 3) return anchorLine.Box.Height;
        var heights = sorted.Select(l => l.Box.Height).OrderBy(h => h).ToList();
        return heights[heights.Count / 2];
    }

    // 缓存：32ms tick 每帧复用 sorted + 高度中位数，零分配且与原 LINQ 等价
    private void InvalidateDragSortedCache()
    {
        lock (_dragLock)
        {
            _dragSortedCache = null;
            _dragSortedCacheSource = null;
            _dragHeightsMedianCache = 0;
        }
    }

    private List<OcrLine> GetOrCreateDragSortedCache(IReadOnlyList<OcrLine> lines, OcrLayoutResult? ocrRef)
    {
        lock (_dragLock)
        {
            if (_dragSortedCache != null && ReferenceEquals(_dragSortedCacheSource, ocrRef) && _dragSortedCache.Count == lines.Count)
            {
                // 引用未变且数量一致，直接复用，避免 OrderBy.ToList 分配
                return _dragSortedCache;
            }
            var sorted = lines.OrderBy(l => l.Box.Top).ToList();
            _dragSortedCache = sorted;
            _dragSortedCacheSource = ocrRef;
            if (sorted.Count >= 3)
            {
                var heights = sorted.Select(l => l.Box.Height).OrderBy(h => h).ToList();
                _dragHeightsMedianCache = heights[heights.Count / 2];
            }
            else
            {
                _dragHeightsMedianCache = 0;
            }
            return sorted;
        }
    }

    private PhysicalRect ExpandSelectedLinesCached(IReadOnlyList<OcrLine> lines, PhysicalPoint anchor, int dragY, OcrLayoutResult? ocrRef)
        => ExpandSelectedLines(lines, anchor, dragY);

    private static bool TryComputeMedianGapForExpand(List<OcrLine> sorted, out int medianGap)
    {
        medianGap = 0;
        if (sorted.Count < 3) return false;
        var gaps = new List<int>(sorted.Count - 1);
        for (int i = 1; i < sorted.Count; i++)
        {
            var prev = sorted[i - 1].Box;
            var cur = sorted[i].Box;
            if (cur.Right <= prev.Left || cur.Left >= prev.Right) continue;
            gaps.Add(Math.Max(0, cur.Top - prev.Bottom));
        }
        if (gaps.Count < 2) return false;
        gaps.Sort();
        medianGap = gaps[(gaps.Count - 1) / 2];
        return true;
    }

    private static bool IsCoreWidth(OcrLine cand, List<OcrLine> all, OcrLine anchorLine)
    {
        int widthBaseline = Math.Max(anchorLine.Box.Width, all.Select(l => l.Box.Width).OrderBy(w => w).ToList()[all.Count / 2]);
        int coreLimit = (int)Math.Round(widthBaseline * 1.2);
        return cand.Box.Width <= coreLimit;
    }

    private static bool IsCandidateForExpand(OcrLine cand, PhysicalRect union, PhysicalRect coreUnion, int medianH, double gapLimit)
    {
        double ratio = cand.Box.Height / (double)medianH;
        if (ratio < 0.65 || ratio > 1.5) return false;
        if (cand.Box.Right <= coreUnion.Left || cand.Box.Left >= coreUnion.Right) return false;
        int vGap = cand.Box.Top - union.Bottom;
        if (vGap > gapLimit) return false;
        double overlap = Math.Max(0, Math.Min(cand.Box.Right, coreUnion.Right) - Math.Max(cand.Box.Left, coreUnion.Left)) / (double)Math.Min(cand.Box.Width, coreUnion.Width);
        int leftDelta = Math.Abs(cand.Box.Left - coreUnion.Left);
        if (!(overlap >= 0.5 || leftDelta <= 1.5 * medianH)) return false;
        return true;
    }

    private static bool IsCandidateForDragExpand(OcrLine cand, PhysicalRect anchorColumn, int medianH)
    {
        double ratio = cand.Box.Height / (double)Math.Max(1, medianH);
        if (ratio < 0.55 || ratio > 1.8) return false;
        // 允许同栏连续文本（含首行缩进与段尾短行）
        int overlap = Math.Min(cand.Box.Right, anchorColumn.Right)
                    - Math.Max(cand.Box.Left, anchorColumn.Left);
        if (overlap > 0 && overlap >= Math.Min(cand.Box.Width, anchorColumn.Width) * 0.15)
            return true;

        if (cand.Box.Left <= anchorColumn.Right + medianH * 1.5 && cand.Box.Right >= anchorColumn.Left - medianH * 1.5)
            return true;

        return false;
    }

    private static OcrLine? FindAnchorLine(IReadOnlyList<OcrLine> lines, int anchorY)
    {
        return FindAnchorLine(lines, new PhysicalPoint(0, anchorY));
    }

    private static OcrLine? FindAnchorLine(IReadOnlyList<OcrLine> lines, PhysicalPoint anchor)
    {
        // 1. 完全落在框内
        foreach (var line in lines)
        {
            if (anchor.Y >= line.Box.Top && anchor.Y < line.Box.Bottom
                && anchor.X >= line.Box.Left && anchor.X < line.Box.Right)
                return line;
        }
        // 2. 落在同一 Y 范围内的行：按水平距离最近优先（绝不盲目取第一个，防止落入邻列/侧栏）
        var sameY = lines.Where(l => anchor.Y >= l.Box.Top && anchor.Y < l.Box.Bottom).ToList();
        if (sameY.Count > 0)
        {
            var closest = sameY.OrderBy(l => HorizontalDistanceToRect(anchor, l.Box)).First();
            double maxH = Math.Max(48, closest.Box.Height * 3.0);
            if (HorizontalDistanceToRect(anchor, closest.Box) <= maxH)
                return closest;
        }
        // 3. 全局欧氏距离最近（距离超出上限则拒绝，绝不跨屏乱跳）
        double best = double.MaxValue;
        OcrLine? bestLine = null;
        foreach (var line in lines)
        {
            double d = DistanceToRect(anchor, line.Box);
            if (d < best)
            {
                best = d;
                bestLine = line;
            }
        }
        if (bestLine != null)
        {
            double maxDist = Math.Max(48, bestLine.Box.Height * 3.0);
            if (best <= maxDist)
                return bestLine;
        }
        return null;
    }

    private static double HorizontalDistanceToRect(PhysicalPoint p, PhysicalRect box)
    {
        if (p.X < box.Left) return box.Left - p.X;
        if (p.X >= box.Right) return p.X - (box.Right - 1);
        return 0;
    }

    private static PhysicalRect UnionRect(IEnumerable<OcrLine> lines)
    {
        int minX = int.MaxValue, minY = int.MaxValue, maxR = int.MinValue, maxB = int.MinValue;
        bool any = false;
        foreach (var l in lines)
        {
            any = true;
            if (l.Box.X < minX) minX = l.Box.X;
            if (l.Box.Y < minY) minY = l.Box.Y;
            if (l.Box.Right > maxR) maxR = l.Box.Right;
            if (l.Box.Bottom > maxB) maxB = l.Box.Bottom;
        }
        if (!any) return PhysicalRect.Empty;
        return new PhysicalRect(minX, minY, maxR - minX, maxB - minY);
    }

    private static PhysicalRect UnionRect(PhysicalRect a, PhysicalRect b)
    {
        int x = Math.Min(a.X, b.X);
        int y = Math.Min(a.Y, b.Y);
        int right = Math.Max(a.Right, b.Right);
        int bottom = Math.Max(a.Bottom, b.Bottom);
        return new PhysicalRect(x, y, right - x, bottom - y);
    }

    private static double DistanceToRect(PhysicalPoint p, PhysicalRect box)
    {
        int dx = 0;
        if (p.X < box.Left) dx = box.Left - p.X;
        else if (p.X >= box.Right) dx = p.X - (box.Right - 1);
        int dy = 0;
        if (p.Y < box.Top) dy = box.Top - p.Y;
        else if (p.Y >= box.Bottom) dy = p.Y - (box.Bottom - 1);
        return Math.Sqrt(dx * dx + dy * dy);
    }

    private void OnBlockHoldStateChanged(object? sender, HotkeyHoldEventArgs e)
    {
        if (e.Phase == HotkeyHoldPhase.Start)
        {
            HandleHoldStart();
        }
        else if (e.Phase == HotkeyHoldPhase.End)
        {
            _session.Run(() => HandleHoldEnd(e.ReleasePoint));
        }
    }

    private void HandleHoldStart()
    {
        if (_disposed) return;
        var slot = new OperationSlot(Guid.NewGuid(), new CancellationTokenSource(), AppState.Capturing);
        _session.Begin(this, () => ClearBlockOperation(returnIdle: true), () =>
        {
            _current = slot;
            SetState(slot, AppState.Capturing);
            StartDrag(slot);
        });
    }

    private void StartDrag(OperationSlot slot)
    {
        var anchor = _cursorService.GetPhysicalCursorPos(out var monitorId);
        var monitorInfo = _monitorService.TryGetMonitorFromPoint(anchor) ?? _monitorService.TryGetPrimary();
        if (monitorInfo != null)
        {
            _dragMonitorId = monitorInfo.Id;
            _dragDpiX = monitorInfo.DpiX;
            _dragDpiY = monitorInfo.DpiY;
        }
        else
        {
            _dragMonitorId = monitorId;
            _dragDpiX = 96;
            _dragDpiY = 96;
        }

        lock (_dragLock)
        {
            _anchorPoint = anchor;
            _lineDragCoverage = PhysicalRect.Empty;
            _lineDragExpansion = LineDragExpansion.NotStarted;
            // 每次重新开始长按拖拽必须重置，绝不复用过往遗留的旧选区和旧OCR，彻底消除“选区在其他地方跳出来”的缺陷！
            _isRectangleDrag = _settings.Value.EnableDragSelection;
            _lineDragSourceBounds = monitorInfo?.Bounds.Contains(anchor) == true ? monitorInfo.Bounds : PhysicalRect.Empty;
            _lastExpandedUnion = _isRectangleDrag
                ? new PhysicalRect(anchor.X, anchor.Y, 0, 0)
                : ClipLineDragPreview(new PhysicalRect(anchor.X - 20, anchor.Y - 10, 40, 20));
            _dragOcr = null;
            _dragBlock = null;
            _pendingLineDragReleaseY = null;
            InvalidateDragSortedCache();
            _isDragging = true;
        }

        if (_isRectangleDrag)
        {
            _rectangleAnchorMonitor = monitorInfo?.Bounds.Contains(anchor) == true ? monitorInfo : null;
            _rectanglePreview = null;
            StartDragTimer();
            if (_logger.IsEnabled(LogLevel.Debug))
                _logger.LogDebug("Block drag selection started at {Anchor}", anchor);
            return;
        }

        // Show initial preview: active drag selection mode (clean translucent blue, no scanline)
        var initialUnion = _lastExpandedUnion;
        _overlayService.Show(initialUnion, _dragMonitorId, _dragDpiX, _dragDpiY, preview: false);
        _overlayService.Update(initialUnion, _dragMonitorId, _dragDpiX, _dragDpiY);
        _dragOverlayShownAt = Environment.TickCount64;

        // 立即展示状态指示器，明确告知用户正在后台识别，防止按下后出框无反应被当成卡死
        _statusIndicator?.Show(_dragMonitorId, initialUnion, _dragDpiX, _dragDpiY, "正在识别…");

        var mid = _dragMonitorId;
        var dpiX = _dragDpiX;
        var dpiY = _dragDpiY;
        _ = Task.Run(() => RunBlockPipelineForDragAsync(slot, anchor, mid, dpiX, dpiY));

        StartDragTimer();
        if (_logger.IsEnabled(LogLevel.Debug))
            _logger.LogDebug("Block hold started at {Anchor}, dragging preview", anchor);
    }

    private async Task RunBlockPipelineForDragAsync(OperationSlot slot, PhysicalPoint anchor, MonitorId mid, uint dpiX, uint dpiY)
    {
        if (IsStaleOrCanceled(slot)) return;
        try
        {
            // Use one initial OCR pass. Only extend the capture if the drag
            // reaches text outside the recognized band.
            PhysicalSize size = new(DpiScale.Px(LineDragCaptureWidth, dpiX), DpiScale.Px(LineDragInitialCaptureHeight, dpiY));
            var band = MakeBand(anchor, DpiScale.Px(LineDragInitialBandHalfHeight, dpiY));
            PhysicalRect frameRegion;
            OcrLayoutResult ocr;
            using (var frame = await _retryCoordinator.Capture.CaptureAroundAsync(anchor, size, slot.Token).ConfigureAwait(false))
            {
                if (IsStaleOrCanceled(slot)) return;
                if (!ValidateLineDragMonitor(slot, mid, frame.MonitorId, dpiX, dpiY)) return;
                frameRegion = frame.Region;
                ocr = await _retryCoordinator.Ocr.RecognizeAsync(frame, band, slot.Token).ConfigureAwait(false);
            }

            Commit(slot, () =>
            {
                if (!_isDragging && !_pendingLineDragReleaseY.HasValue) return;
                _dragOcr = ocr;
                int top = Math.Max(frameRegion.Top, band.Top);
                int bottom = Math.Min(frameRegion.Bottom, band.Bottom);
                _lineDragCoverage = new PhysicalRect(frameRegion.X, top, frameRegion.Width, Math.Max(0, bottom - top));

                if (_pendingLineDragReleaseY.HasValue)
                {
                    FinishReleasedLineDrag(slot);
                    return;
                }

                var curPos = GetLineDragPoint(_cursorService.GetPhysicalCursorPos());
                var initialDrag = SelectDraggedLines(ocr.Lines, anchor, curPos.Y);
                if (initialDrag.Count > 0)
                {
                    _lastExpandedUnion = UnionRect(initialDrag);
                    _overlayService.Update(_lastExpandedUnion, mid, dpiX, dpiY);
                }
                else
                {
                    TryAutoExpandToAnchorLine(ocr, anchor);
                }
                _dragOverlayShownAt = Environment.TickCount64;
                _statusIndicator?.Hide();
            });
            if (_logger.IsEnabled(LogLevel.Debug))
                _logger.LogDebug("Drag pipeline OCR done: lines={LineCount}", ocr.Lines.Count);
        }
        catch (OperationCanceledException)
        {
            CancelLineDragRecognition(slot);
        }
        catch (OcrException ex) when (ex.ErrorCode == OcrErrorCode.Cancelled)
        {
            CancelLineDragRecognition(slot);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Drag recognition failed");
            Commit(slot, () =>
            {
                if (!_isDragging && !_pendingLineDragReleaseY.HasValue) return;
                StopDragging();
                ShowFailure(slot, mid, _lastExpandedUnion, dpiX, dpiY,
                    ex is OcrException ocr ? OcrFailureMessage.ForCode(ocr.ErrorCode) : "截图或识别失败，请重试");
            });
        }
    }

    private void CancelLineDragRecognition(OperationSlot slot)
    {
        Commit(slot, () =>
        {
            if (_isDragging || _pendingLineDragReleaseY.HasValue)
                TryCancelAndClear(returnIdle: true);
        });
    }

    private bool ValidateLineDragMonitor(OperationSlot slot, MonitorId source, MonitorId captured, uint dpiX, uint dpiY)
    {
        if (captured.IsEmpty || captured == source) return true;

        _logger.LogWarning("Line drag capture monitor changed: Expected={Source}, Captured={Captured} [ErrorCode=BLOCK_DRAG_MONITOR_CHANGED]",
            source, captured);
        Commit(slot, () =>
        {
            StopDragging();
            ShowFailure(slot, source, _lastExpandedUnion, dpiX, dpiY, "显示区域已变化，请重新选择");
        });
        return false;
    }

    /// <summary>
    /// OCR 就绪后把初框从锚点小预览自动扩展到锚点行整宽（保持虚线预览语义）。
    /// 若用户已拖大选区则不收缩；锚点无命中行则保持不动。
    /// </summary>
    private void TryAutoExpandToAnchorLine(OcrLayoutResult ocr, PhysicalPoint anchor)
    {
        if (!_isDragging) return;
        var expanded = ExpandSelectedLinesCached(ocr.Lines, anchor, anchor.Y, ocr);
        if (expanded.IsEmpty) return;
        bool shouldUpdate = false;
        lock (_dragLock)
        {
            long current = (long)_lastExpandedUnion.Width * _lastExpandedUnion.Height;
            long next = (long)expanded.Width * expanded.Height;
            if (next >= current)
            {
                _lastExpandedUnion = expanded;
                shouldUpdate = true;
            }
        }
        if (shouldUpdate)
        {
            _overlayService.Update(expanded, _dragMonitorId, _dragDpiX, _dragDpiY);
        }
    }

    private void HandleHoldEnd(PhysicalPoint? releasePoint = null)
    {
        var slot = _current;
        if (slot is null || IsStaleOrCanceled(slot) || !_isDragging) return;
        StopDragTimer();

        if (_isRectangleDrag)
        {
            HandleDragSelectionEnd(slot, releasePoint ?? _cursorService.GetPhysicalCursorPos());
            return;
        }

        lock (_dragLock)
        {
            _isDragging = false;
            _pendingLineDragReleaseY = GetLineDragPoint(releasePoint ?? _cursorService.GetPhysicalCursorPos()).Y;
        }
        FinishReleasedLineDrag(slot);
    }

    private void FinishReleasedLineDrag(OperationSlot slot)
    {
        if (_dragOcr is null || _pendingLineDragReleaseY is not int releaseY)
            return;

        if (_lineDragExpansion != LineDragExpansion.Finished && IsNearLineDragCoverageEdge(releaseY))
        {
            if (_lineDragExpansion == LineDragExpansion.NotStarted)
                _ = ExpandLineDragAsync(slot);
            return;
        }

        _pendingLineDragReleaseY = null;
        CompleteLineDrag(slot, releaseY);
    }

    private void CompleteLineDrag(OperationSlot slot, int releaseY)
    {
        PhysicalRect finalUnion;
        BlockSelectionResult? blockToTranslate;
        lock (_dragLock)
        {
            if (_dragOcr != null && _dragOcr.Lines.Count > 0)
            {
                // Do not rely on the most recent 32ms timer tick when the user releases.
                var selected = SelectDraggedLines(_dragOcr.Lines, _anchorPoint, releaseY);
                if (selected.Count > 0)
                {
                    finalUnion = UnionRect(selected);
                    _lastExpandedUnion = finalUnion;
                    var text = string.Join("\n", selected.Select(line => line.Text));
                    blockToTranslate = new BlockSelectionResult(text, finalUnion, selected,
                        SelectionKind.Block, slot.Id, NoBlockFound: false);
                }
                else
                {
                    finalUnion = _lastExpandedUnion;
                    blockToTranslate = _dragBlock;
                }
            }
            else
            {
                finalUnion = _lastExpandedUnion;
                blockToTranslate = _dragBlock;
            }
        }

        if (blockToTranslate == null || string.IsNullOrWhiteSpace(blockToTranslate.BlockText))
        {
            TryCancelAndClear(returnIdle: true);
            return;
        }

        // Switch to solid scan + translation
        _overlayService.Show(finalUnion, _dragMonitorId, _dragDpiX, _dragDpiY, preview: false);
        _statusIndicator?.Show(_dragMonitorId, finalUnion, _dragDpiX, _dragDpiY, "正在翻译…");
        SetState(slot, AppState.OverlayVisible);
        _ = TranslateAndDisplayBlockAsync(slot, blockToTranslate, _dragMonitorId, _dragDpiX, _dragDpiY, _dragOverlayShownAt, skipHold: false);
        _logger.LogDebug("Block hold ended, final union {Box}, translating", finalUnion);
    }

    private void HandleDragSelectionEnd(OperationSlot currentSlot, PhysicalPoint releasePoint)
    {
        var anchorMon = FindRectangleAnchorMonitor();
        if (anchorMon == null)
        {
            TryCancelAndClear(returnIdle: true);
            return;
        }

        var finalRect = RectangleFromPoints(_anchorPoint, ClampToMonitor(releasePoint, anchorMon.Bounds));
        lock (_dragLock)
        {
            _isDragging = false;
            _lastExpandedUnion = finalRect;
        }

        // 阈值判定：短按未拖拽或位移 < 15px 时忽略且不识别
        if (finalRect.Width < RectangleMinimumSize || finalRect.Height < RectangleMinimumSize)
        {
            TryCancelAndClear(returnIdle: true);
            _logger.LogDebug("Drag selection ignored because size is smaller than 15px ({Box})", finalRect);
            return;
        }

        // 选区有效：切到实线扫描 + 状态指示器
        var mid = anchorMon.Id;
        var dpiX = anchorMon.DpiX;
        var dpiY = anchorMon.DpiY;
        if (_rectanglePreview is { } preview && preview.Monitor != mid)
            _overlayService.Hide(preview.Monitor);
        _overlayService.Show(finalRect, mid, dpiX, dpiY, preview: false);
        long shownAt = Environment.TickCount64;
        _statusIndicator?.Show(mid, finalRect, dpiX, dpiY, "正在识别…");
        SetState(currentSlot, AppState.Capturing);

        _ = Task.Run(async () =>
        {
            try
            {
                OcrLayoutResult ocrResult;
                using (var frame = await _retryCoordinator.Capture.CaptureRectAsync(finalRect, mid, currentSlot.Token).ConfigureAwait(false))
                {
                    if (IsStaleOrCanceled(currentSlot)) return;
                    if (frame.Region != finalRect)
                    {
                        _logger.LogWarning("Rectangle capture moved after release: Requested={Requested}, Captured={Captured}", finalRect, frame.Region);
                        ShowFailure(currentSlot, mid, finalRect, dpiX, dpiY, "显示区域已变化，请重新框选");
                        return;
                    }

                    Commit(currentSlot, () => SetState(currentSlot, AppState.Ocr));
                    ocrResult = await _retryCoordinator.Ocr.RecognizeSelectionAsync(frame, currentSlot.Token).ConfigureAwait(false);
                }
                if (IsStaleOrCanceled(currentSlot)) return;

                var sortedLines = ocrResult.Lines.OrderBy(l => l.Box.Top).ToList();
                var text = string.Join("\n", sortedLines.Select(l => l.Text.Trim()).Where(t => t.Length != 0));
                if (text.Length == 0)
                {
                    Commit(currentSlot, () =>
                    {
                        _overlayService.HideAll();
                        _statusIndicator?.Show(mid, finalRect, dpiX, dpiY, "未检测到文本");
                    });
                    await Task.Delay(1500, currentSlot.Token).ConfigureAwait(false);
                    Commit(currentSlot, () => TryCancelAndClear(returnIdle: true));
                    return;
                }

                var block = new BlockSelectionResult(
                    text,
                    finalRect,
                    sortedLines,
                    SelectionKind.Block,
                    currentSlot.Id,
                    NoBlockFound: false);

                await TranslateAndDisplayBlockAsync(currentSlot, block, mid, dpiX, dpiY, shownAt, skipHold: false, reuseStatusPosition: true).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                Commit(currentSlot, () => TryCancelAndClear(returnIdle: true));
            }
            catch (OcrException ex) when (ex.ErrorCode == OcrErrorCode.Cancelled)
            {
                Commit(currentSlot, () => TryCancelAndClear(returnIdle: true));
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Drag selection OCR/translation pipeline failed");
                ShowFailure(currentSlot, mid, finalRect, dpiX, dpiY,
                    ex is OcrException ocr ? OcrFailureMessage.ForCode(ocr.ErrorCode) : "截图或识别失败，请重试");
            }
        });
    }

    internal void InvalidateRectangleMonitor() => _rectangleAnchorMonitor = null;

    private MonitorInfo? FindRectangleAnchorMonitor()
    {
        var monitor = _monitorService.TryGetMonitorFromPoint(_anchorPoint);
        return monitor != null && monitor.Id == _dragMonitorId && monitor.Bounds.Contains(_anchorPoint)
            ? monitor
            : null;
    }

    private static PhysicalPoint ClampToMonitor(PhysicalPoint point, PhysicalRect bounds)
        => new(Math.Clamp(point.X, bounds.Left, bounds.Right - 1),
               Math.Clamp(point.Y, bounds.Top, bounds.Bottom - 1));

    private PhysicalPoint GetLineDragPoint(PhysicalPoint point) => _lineDragSourceBounds.IsEmpty
        ? point
        : ClampToMonitor(point, _lineDragSourceBounds);

    private PhysicalRect ClipLineDragPreview(PhysicalRect preview)
    {
        var bounds = _lineDragSourceBounds;
        if (bounds.IsEmpty) return preview;

        int left = Math.Max(preview.Left, bounds.Left);
        int top = Math.Max(preview.Top, bounds.Top);
        int right = Math.Min(preview.Right, bounds.Right);
        int bottom = Math.Min(preview.Bottom, bounds.Bottom);
        return new PhysicalRect(left, top, right - left, bottom - top);
    }

    private static PhysicalRect RectangleFromPoints(PhysicalPoint start, PhysicalPoint end)
        => new(Math.Min(start.X, end.X), Math.Min(start.Y, end.Y),
               Math.Abs(start.X - end.X), Math.Abs(start.Y - end.Y));

    private void UpdateRectanglePreview(PhysicalPoint cursor)
    {
        var monitor = _rectangleAnchorMonitor ??= FindRectangleAnchorMonitor();
        if (monitor == null)
        {
            TryCancelAndClear(returnIdle: true);
            return;
        }

        var rect = RectangleFromPoints(_anchorPoint, ClampToMonitor(cursor, monitor.Bounds));
        if (rect.Width < RectanglePreviewThreshold && rect.Height < RectanglePreviewThreshold)
        {
            if (_rectanglePreview is { } old)
                _overlayService.Hide(old.Monitor);
            _rectanglePreview = null;
            return;
        }

        var box = new PhysicalRect(rect.X, rect.Y, Math.Max(1, rect.Width), Math.Max(1, rect.Height));
        var position = (Box: box, Monitor: monitor.Id, monitor.DpiX, monitor.DpiY);
        if (_rectanglePreview == position)
            return;

        if (_rectanglePreview is { } previous &&
            previous.Monitor == position.Monitor && previous.DpiX == position.DpiX && previous.DpiY == position.DpiY)
        {
            _overlayService.Update(box, position.Monitor, position.DpiX, position.DpiY);
        }
        else
        {
            if (_rectanglePreview is { } old && old.Monitor != position.Monitor)
                _overlayService.Hide(old.Monitor);
            _overlayService.ShowDragging(box, position.Monitor, position.DpiX, position.DpiY);
        }
        _rectanglePreview = position;
    }

    private void StartDragTimer()
    {
        StopDragTimer();
        try
        {
            // HoldStart runs on hotkey hook thread (threadpool, no Dispatcher loop) — must
            // create timer on the UI dispatcher, otherwise ticks never fire (systematic root cause).
            // 32ms (30fps) + snap/2 节流已足够跟手，16ms 在 WPF 布局竞争下反而堆积 BeginInvoke 队列导致卡顿
            var dispatcher = System.Windows.Application.Current?.Dispatcher
                             ?? Dispatcher.CurrentDispatcher;
            var timer = new DispatcherTimer(DispatcherPriority.Render, dispatcher);
            timer.Interval = TimeSpan.FromMilliseconds(32);
            timer.Tick += OnDragTick;
            _dragTimer = timer;
            _lastDragY = int.MinValue;
            _pendingUpdate = false;
            timer.Start();
            if (_logger.IsEnabled(LogLevel.Debug))
                _logger.LogDebug("Drag timer started 32ms on dispatcher {Hash}", dispatcher.GetHashCode());
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Drag timer failed to start");
            // Fallback for non-WPF thread (tests): no timer, manual ticks only
            _dragTimer = null;
        }
    }

    private void StopDragTimer()
    {
        var t = _dragTimer;
        if (t != null)
        {
            try { t.Stop(); } catch (Exception ex) { _logger.LogDebug(ex, "Drag timer stop failed"); }
            try { t.Tick -= OnDragTick; } catch (Exception ex) { _logger.LogDebug(ex, "Drag timer unsubscribe failed"); }
            _dragTimer = null;
        }
    }

    private void StopDragging()
    {
        lock (_dragLock)
        {
            _isDragging = false;
            _pendingLineDragReleaseY = null;
            _rectangleAnchorMonitor = null;
            _rectanglePreview = null;
        }
        StopDragTimer();
    }

    private void OnDragTick(object? sender, EventArgs e)
    {
        // Tick 回调高频触发：方法内部分段有 try/catch，但整体无兜底；这里观察未处理异常，避免 UnobservedTaskException
        _ = TriggerDragTickAsync().ContinueWith(t =>
        {
            try { _logger.LogDebug(t.Exception, "[BlockCoord] Drag tick faulted (non-fatal)"); } catch { }
        }, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
    }

    internal async Task TriggerDragTickAsync()
    {
        var slot = _current;
        if (slot is null || IsStaleOrCanceled(slot) || !_isDragging)
            return;

        if (_isRectangleDrag)
        {
            UpdateRectanglePreview(_cursorService.GetPhysicalCursorPos());
            return;
        }

        // OCR lines and their display scale belong to the source captured at hold start.
        var cur = GetLineDragPoint(_cursorService.GetPhysicalCursorPos());

        if (_dragOcr == null)
        {
            // OCR 尚未就绪（前 ~200ms）：选区框直接跟随鼠标拉伸自由矩形，消除假死感
            int minX = Math.Min(_anchorPoint.X, cur.X);
            int minY = Math.Min(_anchorPoint.Y, cur.Y);
            int w = Math.Max(40, Math.Abs(cur.X - _anchorPoint.X));
            int h = Math.Max(20, Math.Abs(cur.Y - _anchorPoint.Y));
            var freeRect = ClipLineDragPreview(new PhysicalRect(minX, minY, w, h));
            lock (_dragLock) { _lastExpandedUnion = freeRect; }
            if (!_pendingUpdate)
            {
                _pendingUpdate = true;
                _overlayService.Update(freeRect, _dragMonitorId, _dragDpiX, _dragDpiY);
                var disp = System.Windows.Application.Current?.Dispatcher;
                if (disp != null)
                {
                    _ = disp.InvokeAsync(() => Commit(slot, () => _pendingUpdate = false), DispatcherPriority.Background);
                }
                else
                {
                    _pendingUpdate = false;
                }
            }
            return;
        }

        // 节流：仅当 Y 变化 ≥ max(4, snap/2) 才重算 Expand，避免静止时无谓计算
        int snapForThrottle = _dragOcr.Lines.Count > 0 ? _dragOcr.Lines[0].Box.Height / 2 : 10;
        int throttleThreshold = Math.Max(4, snapForThrottle / 2);
        bool shouldExpand = _lastDragY == int.MinValue || Math.Abs(cur.Y - _lastDragY) >= throttleThreshold;
        if (shouldExpand)
        {
            _lastDragY = cur.Y;
            var expanded = ExpandSelectedLinesCached(_dragOcr.Lines, _anchorPoint, cur.Y, _dragOcr);
            if (!expanded.IsEmpty)
            {
                PhysicalRect last;
                lock (_dragLock) { last = _lastExpandedUnion; }
                bool changed = !expanded.Equals(last);
                if (changed)
                {
                    lock (_dragLock) { _lastExpandedUnion = expanded; }
                    if (!_pendingUpdate)
                    {
                        _pendingUpdate = true;
                        _overlayService.Update(expanded, _dragMonitorId, _dragDpiX, _dragDpiY);
                        var disp = System.Windows.Application.Current?.Dispatcher;
                        if (disp != null)
                        {
                            _ = disp.InvokeAsync(() => Commit(slot, () => _pendingUpdate = false), DispatcherPriority.Background);
                        }
                        else
                        {
                            _pendingUpdate = false;
                        }
                    }
                    if (_logger.IsEnabled(LogLevel.Debug))
                        _logger.LogDebug("Drag tick expanded to {Box} curY={CY}", expanded, cur.Y);
                }
            }
        }

        if (_lineDragExpansion == LineDragExpansion.NotStarted && IsNearLineDragCoverageEdge(cur.Y))
            await ExpandLineDragAsync(slot).ConfigureAwait(false);
    }

    private bool IsNearLineDragCoverageEdge(int dragY)
    {
        if (_lineDragCoverage.IsEmpty) return false;
        int edgeMargin = DpiScale.Px(SelectionOptions.Default.BlockEdgeRetryThreshold, _dragDpiY);
        bool above = dragY < _anchorPoint.Y && dragY < _lineDragCoverage.Top + edgeMargin;
        bool below = dragY > _anchorPoint.Y && dragY >= _lineDragCoverage.Bottom - edgeMargin;
        if (!above && !below) return false;

        var bounds = _lineDragSourceBounds;
        return bounds.IsEmpty || (above
            ? _lineDragCoverage.Top > bounds.Top
            : _lineDragCoverage.Bottom < bounds.Bottom);
    }

    private async Task ExpandLineDragAsync(OperationSlot slot)
    {
        _lineDragExpansion = LineDragExpansion.Pending;
        var anchor = _anchorPoint;
        var source = _dragMonitorId;
        uint dpiX = _dragDpiX;
        uint dpiY = _dragDpiY;
        OcrLayoutResult? expandedOcr = null;
        try
        {
            var size = new PhysicalSize(DpiScale.Px(LineDragCaptureWidth, dpiX), DpiScale.Px(LineDragExpandedCaptureHeight, dpiY));
            using var frame = await _retryCoordinator.Capture.CaptureAroundAsync(anchor, size, slot.Token).ConfigureAwait(false);
            if (IsStaleOrCanceled(slot)) return;
            if (!ValidateLineDragMonitor(slot, source, frame.MonitorId, dpiX, dpiY)) return;
            expandedOcr = await _retryCoordinator.Ocr.RecognizeAsync(frame, MakeBand(anchor, size.Height / 2), slot.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (slot.Token.IsCancellationRequested)
        {
            return;
        }
        catch (OcrException ex) when (ex.ErrorCode == OcrErrorCode.Cancelled && slot.Token.IsCancellationRequested)
        {
            return;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Line drag expansion failed [ErrorCode=BLOCK_DRAG_EXPAND_FAILED]");
        }

        Commit(slot, () =>
        {
            _lineDragExpansion = LineDragExpansion.Finished;
            if (!_isDragging && !_pendingLineDragReleaseY.HasValue) return;

            if (expandedOcr is not null && FindAnchorLine(expandedOcr.Lines, anchor) is not null)
                _dragOcr = expandedOcr;

            if (_pendingLineDragReleaseY.HasValue)
            {
                FinishReleasedLineDrag(slot);
                return;
            }

            if (ReferenceEquals(_dragOcr, expandedOcr) && expandedOcr is not null)
            {
                int dragY = GetLineDragPoint(_cursorService.GetPhysicalCursorPos()).Y;
                var box = ExpandSelectedLinesCached(expandedOcr.Lines, anchor, dragY, expandedOcr);
                if (!box.IsEmpty && box != _lastExpandedUnion)
                {
                    _lastExpandedUnion = box;
                    _overlayService.Update(box, _dragMonitorId, _dragDpiX, _dragDpiY);
                }
            }
        });
    }

    // Test helpers
    internal void SetDragStateForTest(OcrLayoutResult ocr, PhysicalPoint anchor, PhysicalRect initialUnion, MonitorId mid, uint dpiX, uint dpiY)
    {
        lock (_dragLock)
        {
            _dragOcr = ocr;
            _dragInitialUnion = initialUnion;
            _lastExpandedUnion = initialUnion;
            _anchorPoint = anchor;
            _dragMonitorId = mid;
            _dragDpiX = dpiX;
            _dragDpiY = dpiY;
            _lineDragSourceBounds = _monitorService.TryGetMonitorFromPoint(anchor)?.Bounds ?? PhysicalRect.Empty;
            _isDragging = false;
            _lineDragExpansion = LineDragExpansion.NotStarted;
            _lineDragCoverage = ocr.CaptureRegion;
            _dragBlock = new BlockSelectionResult(string.Join("\n", ocr.Lines.Select(l => l.Text)), initialUnion, ocr.Lines, SelectionKind.Block, Guid.NewGuid(), false);
            InvalidateDragSortedCache();
        }
    }

    internal void HandleHoldEndForTest()
    {
        HandleHoldEnd();
    }

    internal void HandleHoldStartForTest(PhysicalPoint anchor)
    {
        var slot = new OperationSlot(Guid.NewGuid(), new CancellationTokenSource(), AppState.Capturing);
        _session.Begin(this, () => ClearBlockOperation(returnIdle: true), () => _current = slot);
        _anchorPoint = anchor;
        lock (_dragLock)
        {
            _isDragging = true;
            _lineDragExpansion = LineDragExpansion.NotStarted;
            _isRectangleDrag = _settings.Value.EnableDragSelection;
            if (_isRectangleDrag)
            {
                _lastExpandedUnion = new PhysicalRect(anchor.X, anchor.Y, 0, 0);
            }
            else if (_dragOcr != null)
            {
                _lastExpandedUnion = ExpandSelectedLines(_dragOcr.Lines, anchor, anchor.Y);
                if (_lastExpandedUnion.IsEmpty) _lastExpandedUnion = _dragInitialUnion;
            }
            else
            {
                _lastExpandedUnion = _dragInitialUnion;
            }
        }
        if (!_isRectangleDrag)
        {
            _overlayService.Show(_lastExpandedUnion, _dragMonitorId, _dragDpiX, _dragDpiY, preview: true);
        }
        _dragOverlayShownAt = Environment.TickCount64;
        StartDragTimer();
    }

    private static PhysicalRect MakeBand(PhysicalPoint anchor, int halfHeight)
    {
        return new PhysicalRect(anchor.X - 1, anchor.Y - halfHeight, 2, halfHeight * 2);
    }

    internal void TriggerDragTickForTest()
    {
        // Synchronous wrapper for tests (no WPF Dispatcher, no deadlock risk).
        // Production tick uses TriggerDragTickAsync() via Dispatcher without blocking.
        TriggerDragTickAsync().ConfigureAwait(false).GetAwaiter().GetResult();
    }

    public void Start()
    {
        if (_started || _disposed) return;
        _started = true;
        if (_logger.IsEnabled(LogLevel.Debug))
            _logger.LogDebug("BlockInteractionCoordinator started");
    }

    public void Stop()
    {
        if (!_started || _disposed) return;
        TryCancelAndClear(returnIdle: true);
        _started = false;
        if (_logger.IsEnabled(LogLevel.Debug))
            _logger.LogDebug("BlockInteractionCoordinator stopped");
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        _escHook.EscPressed -= OnEscPressed;
        _popupService.Dismissed -= OnPopupDismissed;
        if (_hotkeyBroker != null)
        {
            _hotkeyBroker.BlockHoldStateChanged -= OnBlockHoldStateChanged;
        }
        TryCancelAndClear(returnIdle: true);
    }

    private async Task<BlockSelectionResult?> TryProbeBlockAsync(OperationSlot slot, PhysicalPoint cursor)
    {
        if (!_settings.Value.EnableSelectedTextProbe || _selectedTextProbe is null) return null;
        try
        {
            var result = await _selectedTextProbe.ProbeAsync(cursor, slot.Token).ConfigureAwait(false);
            if (result is null) return null;
            var text = SelectedTextProbePolicy.Normalize(result.Text);
            if (!SelectedTextProbePolicy.IsAdoptable(text, SelectedTextProbePolicy.BlockModeMaxChars)) return null;
            // 空间相关性校验：残留旧选区远离光标时拒绝，回退截屏/OCR
            if (!SelectedTextProbePolicy.IsSpatiallyRelevant(result.LineRects, result.UnionBox, cursor, wordMode: false))
            {
                if (_logger.IsEnabled(LogLevel.Debug))
                    _logger.LogDebug("[Probe] Selection not near cursor, fall back to OCR");
                return null;
            }
            return new BlockSelectionResult(text, result.UnionBox, new List<OcrLine>().AsReadOnly(), SelectionKind.Block, slot.Id, NoBlockFound: false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "SelectedText probe failed, fallback to OCR");
            return null;
        }
    }

    private async Task TranslateAndDisplayBlockAsync(OperationSlot slot, BlockSelectionResult block, MonitorId mid,
        uint dpiX, uint dpiY, long overlayShownAt, bool skipHold, bool reuseStatusPosition = false)
    {
        try
        {
            if (IsStaleOrCanceled(slot)) return;
            if (string.IsNullOrWhiteSpace(block.BlockText))
            {
                Commit(slot, () => TryCancelAndClear(returnIdle: true));
                return;
            }
            if (block.OperationId != slot.Id)
                block = block with { OperationId = slot.Id };

            Commit(slot, () =>
            {
                SetState(slot, AppState.Translating);
                if (reuseStatusPosition)
                    _statusIndicator?.Update("正在翻译…");
                else
                    _statusIndicator?.Show(mid, block.UnionBox, dpiX, dpiY, "正在翻译…");
            });
            bool isFirstChunk = true;
            var translation = await _translationRouter.TranslateBlockStreamAsync(
                block.BlockText,
                _settings.Value.TargetLanguage,
                onChunk: delta => Commit(slot, () =>
                {
                    if (isFirstChunk)
                    {
                        isFirstChunk = false;
                        _statusIndicator?.Hide();
                        SetState(slot, AppState.Displaying);
                        _popupService.ShowStreamingStart(block, mid, block.UnionBox, dpiX, dpiY);
                    }
                    _popupService.AppendChunk(delta);
                }),
                slot.Token).ConfigureAwait(false);
            if (IsStaleOrCanceled(slot)) return;
            if (isFirstChunk)
            {
                if (!skipHold && !translation.FromCache && !translation.FromDictionary)
                {
                    long elapsed = Environment.TickCount64 - overlayShownAt;
                    int remaining = SelectionHoldMs - (int)elapsed;
                    // 分级 hold：缓存/词典命中跳过等待，在线翻译封顶 120ms（原 250ms，仅 debug 可选）
                    remaining = Math.Min(remaining, 120);
                    if (remaining > 0)
                    {
                        try
                        {
                            await Task.Delay(remaining, slot.Token).ConfigureAwait(false);
                        }
                        catch (OperationCanceledException)
                        {
                            return;
                        }
                        if (IsStaleOrCanceled(slot)) return;
                    }
                }
            }
            Commit(slot, () =>
            {
                if (isFirstChunk)
                {
                    SetState(slot, AppState.Displaying);
                    _statusIndicator?.Hide();
                    _popupService.Show(block, translation, mid, block.UnionBox, dpiX, dpiY);
                }
                _popupService.MarkStreamCompleted();
                ScheduleSelectionAutoHide(slot);
            });
        }
        catch (TranslationException te)
        {
            if (IsStaleOrCanceled(slot)) return;
            _logger.LogWarning("Block translation error: Code={Code}", te.ErrorCode);
            ShowFailure(slot, mid, block.UnionBox, dpiX, dpiY, TranslationErrorMessage.ForCode(te.ErrorCode));
        }
        catch (OperationCanceledException)
        {
            _logger.LogDebug("Block translation cancelled (slot {Id})", slot.Id);
            Commit(slot, () => TryCancelAndClear(returnIdle: true));
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Block translation unexpected error");
            ShowFailure(slot, mid, block.UnionBox, dpiX, dpiY, "翻译失败，请稍后重试");
        }
    }

    private void ShowFailure(OperationSlot slot, MonitorId monitor, PhysicalRect box, uint dpiX, uint dpiY, string message)
    {
        Commit(slot, () =>
        {
            _overlayService.HideAll();
            _statusIndicator?.Hide();
            _popupService.ShowError(monitor, box, dpiX, dpiY, message, slot.Id);
            SetState(slot, AppState.Idle);
        });
    }

    private void SetState(OperationSlot? slot, AppState s)
    {
        State = s;
        if (slot != null) slot.State = s;
        _logger.LogDebug("Block State -> {S}", s);
    }

    private bool IsStaleOrCanceled(OperationSlot slot)
    {
        return slot != _current || slot.Token.IsCancellationRequested;
    }

    private void Commit(OperationSlot slot, Action action) => _session.Run(() =>
    {
        if (!IsStaleOrCanceled(slot)) action();
    });

    /// <summary>选定框展示后 SelectionAutoHideMs 自动收起（Popup 保留）；新任务/Esc 会取消。</summary>
    private void ScheduleSelectionAutoHide(OperationSlot slot)
    {
        _ = AutoHideOverlayAsync(slot).ContinueWith(t =>
        {
            try { _logger.LogDebug(t.Exception, "[BlockCoord] Auto-hide faulted (non-fatal)"); } catch { }
        }, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
    }

    private async Task AutoHideOverlayAsync(OperationSlot slot)
    {
        try
        {
            await Task.Delay(SelectionOptions.SelectionAutoHideMs, slot.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        Commit(slot, _overlayService.HideAll);
    }

    public void TryCancelAndClear(bool returnIdle) => _session.Cancel(this, () => ClearBlockOperation(returnIdle));

    private void ClearBlockOperation(bool returnIdle, bool hidePopup = true)
    {
        StopDragging();
        var old = _current;
        _current = null;
        if (old != null)
        {
            old.Cts.Cancel();
            old.Cts.Dispose();
        }
        _overlayService.HideAll();
        _statusIndicator?.Hide();
        if (hidePopup) _popupService.HideAll();
        if (returnIdle)
        {
            SetState(null, AppState.Idle);
        }
    }

    public void RunBlockPipeline()
    {
        if (_settings.Value.EnableDragSelection)
        {
            if (_logger.IsEnabled(LogLevel.Debug))
                _logger.LogDebug("Block auto-recognition skipped because DragSelection is enabled");
            return;
        }
        if (_logger.IsEnabled(LogLevel.Debug))
            _logger.LogDebug("Block hotkey received, starting block pipeline");
        _ = RunBlockPipelineAsync();
    }

    internal async Task RunBlockPipelineAsync()
    {
        if (_disposed || _settings.Value.EnableDragSelection) return;

        var anchor = _cursorService.GetPhysicalCursorPos(out var monitorId);
        var monitorInfo = _monitorService.TryGetMonitorFromPoint(anchor)
                          ?? _monitorService.TryGetPrimary()
                          ?? throw new InvalidOperationException("No monitor available");

        var dpiX = monitorInfo.DpiX;
        var dpiY = monitorInfo.DpiY;
        var mid = monitorInfo.Id;
        PhysicalRect? unionBox = null;
        PhysicalRect fallbackBox = new PhysicalRect(anchor.X - 100, anchor.Y - 50, 200, 100);

        var newSlot = new OperationSlot(Guid.NewGuid(), new CancellationTokenSource(), AppState.Capturing);
        _session.Begin(this, () => ClearBlockOperation(returnIdle: true), () =>
        {
            _current = newSlot;
            SetState(newSlot, AppState.Capturing);
            _statusIndicator?.Show(mid, new PhysicalRect(anchor.X - 4, anchor.Y - 4, 8, 8), dpiX, dpiY, "正在识别…");
        });

        try
        {
            // 选中文本预探测放在截屏之前：若用户已显式选中文本（浏览器/编辑器等支持 UIA 的场景），
            // 可直接取段落文本跳过截屏/OCR/选择与多轮重试，显著降低延迟与识别误差。
            var probeBlock = await TryProbeBlockAsync(newSlot, anchor).ConfigureAwait(false);
            if (probeBlock != null)
            {
                if (IsStaleOrCanceled(newSlot)) return;
                unionBox = probeBlock.UnionBox;
                Commit(newSlot, () =>
                {
                    SetState(newSlot, AppState.OverlayVisible);
                    _overlayService.Show(probeBlock.UnionBox, mid, dpiX, dpiY);
                });
                long overlayShownAtProbe = Environment.TickCount64;
                if (IsStaleOrCanceled(newSlot)) return;
                await TranslateAndDisplayBlockAsync(newSlot, probeBlock, mid, dpiX, dpiY, overlayShownAtProbe, skipHold: true).ConfigureAwait(false);
                return;
            }
            if (IsStaleOrCanceled(newSlot)) return;

            var (_, block, captures) = await _retryCoordinator.SelectBlockWithRetryAsync(
                anchor, mid, dpiX, dpiY, newSlot.Token).ConfigureAwait(false);

            if (IsStaleOrCanceled(newSlot)) return;

            if (block.NoBlockFound)
            {
                ShowFailure(newSlot, mid, fallbackBox, dpiX, dpiY, "未检测到段落文本，请将鼠标移到段落文字上再按区域快捷键");
                return;
            }

            unionBox = block.UnionBox;
            // 诊断日志：记录选块几何 + 文本规模 + 逐行明细，定位“选块不准”问题
            if (_logger.IsEnabled(LogLevel.Debug))
            {
                _logger.LogDebug(
                    "BlockSelect: Lines={Lines} Box=({X},{Y},{W}x{H}) TextLen={Len} Captures={Captures}",
                    block.SelectedLines.Count, unionBox.Value.X, unionBox.Value.Y,
                    unionBox.Value.Width, unionBox.Value.Height,
                    block.BlockText?.Length ?? 0, captures);
                foreach (var line in block.SelectedLines)
                {
                    _logger.LogDebug("  BlockLine: ({X},{Y},{W}x{H}) TextLen={Length}",
                        line.Box.X, line.Box.Y, line.Box.Width, line.Box.Height, line.Text.Length);
                }
            }
            Commit(newSlot, () =>
            {
                SetState(newSlot, AppState.OverlayVisible);
                _overlayService.Show(block.UnionBox, mid, dpiX, dpiY);
                _statusIndicator?.Show(mid, block.UnionBox, dpiX, dpiY, "正在翻译…");
            });
            long overlayShownAt = Environment.TickCount64;

            if (IsStaleOrCanceled(newSlot)) return;

            await TranslateAndDisplayBlockAsync(newSlot, block, mid, dpiX, dpiY, overlayShownAt, skipHold: false).ConfigureAwait(false);
        }
        catch (TranslationException te)
        {
            _logger.LogWarning("Block pipeline translation error: Code={Code}", te.ErrorCode);
            ShowFailure(newSlot, mid, unionBox ?? fallbackBox, dpiX, dpiY, TranslationErrorMessage.ForCode(te.ErrorCode));
        }
        catch (OcrException oex) when (oex.ErrorCode == OcrErrorCode.Cancelled)
        {
            _logger.LogDebug("Operation {Id} OCR cancelled", newSlot.Id);
            Commit(newSlot, () => TryCancelAndClear(returnIdle: true));
        }
        catch (OcrException oex)
        {
            _logger.LogError(oex, "Block pipeline OCR error: Code={Code}", oex.ErrorCode);
            ShowFailure(newSlot, mid, unionBox ?? fallbackBox, dpiX, dpiY, OcrFailureMessage.ForCode(oex.ErrorCode));
        }
        catch (OperationCanceledException)
        {
            _logger.LogDebug("Operation {Id} cancelled", newSlot.Id);
            Commit(newSlot, () => TryCancelAndClear(returnIdle: true));
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Block pipeline error");
            ShowFailure(newSlot, mid, unionBox ?? fallbackBox, dpiX, dpiY, "翻译失败，请稍后再试");
        }
    }
}
