using System.Buffers.Binary;
using System.Collections.Frozen;
using System.Globalization;
using System.Text;
using Microsoft.Extensions.Logging;
using QuickTranslate.Core.Abstractions;
using QuickTranslate.Core.Translation;
using QuickTranslate.Infrastructure.AppData;

namespace QuickTranslate.Infrastructure.Cache;

/// <summary>
/// ECDICT-lite 本地英汉词典实现。
/// 查找顺序（override chain）：
///   1. 用户自定义 overlay 词典（AppData 目录下 custom-dictionary.txt，优先级最高，缺词时用户自行追加）
///   2. 内置二进制 ecdict-lite.packed（当前随包资产为 50 万条）
/// 无任何内置兜底词表：packed 缺失时本地词典即为空，未命中词交给在线 Provider。
/// 仅当 targetLang 为中文（zh / zh-CN / zh-CN 变体）时才返回 true；反向 zh→en 不处理，走在线 Provider。
/// </summary>
public class EcdictLiteDictionary : ILocalDictionary
{
    private readonly IAppDataProvider _appData;
    private readonly ILogger<EcdictLiteDictionary> _logger;
    private readonly Lazy<DictionarySnapshot> _snapshot;
    private static readonly Encoding StrictUtf8 = new UTF8Encoding(false, true);
    private const int MaxWordBytes = 1024;
    private const int MaxPhoneticBytes = 256;
    private const int MaxTranslationBytes = 64 * 1024;
    private const long MaxPackedBytes = 128L * 1024 * 1024;

    public int Count => _snapshot.Value.TotalCount;

    public EcdictLiteDictionary(
        IAppDataProvider appData,
        ILogger<EcdictLiteDictionary> logger)
    {
        _appData = appData;
        _logger = logger;
        _snapshot = new Lazy<DictionarySnapshot>(LoadSnapshot, LazyThreadSafetyMode.ExecutionAndPublication);
    }

    public bool TryLookup(string word, string targetLang, out TranslationResult result)
    {
        result = default!;

        if (!IsChineseTarget(targetLang))
        {
            return false;
        }

        if (!TryFindEntry(word, out var key, out var offset))
        {
            return false;
        }

        var snapshot = _snapshot.Value;
        var entry = offset < 0 ? snapshot.Overlay[key] : snapshot.Main.Decode(offset);
        result = BuildResult(word, targetLang, key, entry);
        return true;
    }

    public bool ContainsWord(string word) => TryFindEntry(word, out _, out _);

    private bool TryFindEntry(string word, out string key, out int offset)
    {
        key = NormalizeKey(word);
        offset = -1;
        if (key.Length == 0) return false;

        var snapshot = _snapshot.Value;
        if (TryFindExact(snapshot, key, out offset)) return true;

        int start = 0;
        while (start < key.Length && IsLeadingWrapper(key[start])) start++;
        if (TryFindWithTrimmedEnding(snapshot, start, ref key, out offset)) return true;

        // A leading dash can introduce text or be part of a dictionary entry.
        // Try the wrapped entry with its dash before using it as a fallback separator.
        if (start == key.Length || !IsDash(key[start])) return false;
        do { start++; }
        while (start < key.Length && (IsLeadingWrapper(key[start]) || IsDash(key[start])));
        return TryFindWithTrimmedEnding(snapshot, start, ref key, out offset);
    }

    private static bool TryFindWithTrimmedEnding(DictionarySnapshot snapshot, int start, ref string key, out int offset)
    {
        offset = -1;
        int end = key.Length;
        if (start == 0)
        {
            if (!IsTrailingDecoration(key[^1])) return false;
            end--;
        }

        // Keep meaningful periods in abbreviations like “No.” when removing wrappers.
        for (; end > start; end--)
        {
            string candidate = key[start..end];
            if (TryFindExact(snapshot, candidate, out offset))
            {
                key = candidate;
                return true;
            }
            if (!IsTrailingDecoration(key[end - 1])) break;
        }
        return false;
    }

    private static bool TryFindExact(DictionarySnapshot snapshot, string key, out int offset)
    {
        offset = -1;
        return snapshot.Overlay.ContainsKey(key) || snapshot.Main.Offsets.TryGetValue(key, out offset);
    }

    private static string NormalizeKey(string? word)
    {
        if (string.IsNullOrWhiteSpace(word)) return "";
        var trimmed = word.Trim();
        return trimmed.ToLowerInvariant();
    }

    private static bool IsLeadingWrapper(char c) => c is '\'' or '"' || char.IsWhiteSpace(c) ||
        char.GetUnicodeCategory(c) is UnicodeCategory.OpenPunctuation or UnicodeCategory.ClosePunctuation or
            UnicodeCategory.InitialQuotePunctuation or UnicodeCategory.FinalQuotePunctuation;

    private static bool IsDash(char c) => c is '–' or '—';

    private static bool IsTrailingDecoration(char c) => IsLeadingWrapper(c) || IsDash(c) ||
        c is '.' or ',' or ';' or ':' or '!' or '?' or '…' or '。' or '，' or '；' or '：' or '！' or '？';

    private static bool IsChineseTarget(string? lang)
    {
        if (string.IsNullOrWhiteSpace(lang)) return false;
        var l = lang.Trim().ToLowerInvariant();
        return l == "zh" || l.StartsWith("zh-", StringComparison.Ordinal) ||
               l.StartsWith("zh_", StringComparison.Ordinal) || l == "chinese" || l == "cn" || l == "zho";
    }

    private static TranslationResult BuildResult(string srcWord, string targetLang, string key, Entry entry)
    {
        // 统一格式：如果有音标则放在最前面，用 [音标] 包裹；之后是释义
        // （Popup 只显示 TargetText，不单独展示 Phonetic，避免改 UI；以后 UI 扩展可以把音标拆出来）
        var display = string.IsNullOrWhiteSpace(entry.Phonetic)
            ? entry.Translation
            : $"[{entry.Phonetic}]  {entry.Translation}";

        var normalizedKey = $"{key}||{(targetLang ?? string.Empty).Trim().ToLowerInvariant()}";

        return new TranslationResult(
            NormalizedKey: normalizedKey,
            SourceText: srcWord ?? string.Empty,
            TargetText: display,
            TargetLanguage: targetLang,
            FromCache: false,
            FromDictionary: true,
            NeedsOnline: false);
    }

    private DictionarySnapshot LoadSnapshot()
    {
        var main = new PackedIndex([], new Dictionary<string, int>(StringComparer.Ordinal));
        var overlay = new Dictionary<string, Entry>(StringComparer.Ordinal);

        // A corrupt override must not suppress a healthy deployed dictionary. Each
        // candidate is built privately and published only after complete validation.
        foreach (var packedPath in ResolvePackedPaths().Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (!File.Exists(packedPath)) continue;
            try
            {
                main = LoadPacked(packedPath);
                _logger.LogInformation("ECDICT-lite loaded: {Count} entries", main.Count);
                break;
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or DecoderFallbackException)
            {
                _logger.LogWarning("Dictionary candidate skipped [ErrorCode=DICTIONARY_PACKED_INVALID] [ExceptionType={ExceptionType}]", ex.GetType().Name);
            }
        }
        if (main.Count == 0)
        {
            _logger.LogInformation("ECDICT-lite packed 文件未找到，本地词典为空（仅剩用户 overlay）");
        }

        // --- 用户 overlay：AppData/custom-dictionary.txt  ---
        var overlayCount = LoadOverlay(overlay);
        if (overlayCount > 0)
        {
            _logger.LogInformation("Custom dictionary overlay loaded: {Count} entries", overlayCount);
        }

        return new DictionarySnapshot(
            main,
            overlay.ToFrozenDictionary(StringComparer.Ordinal));
    }

    private IEnumerable<string> ResolvePackedPaths()
    {
        const string Fn = "ecdict-lite.packed";
        // 1. AppData 目录（用户 / 测试放这里 → 优先级最高，可覆盖随包版）
        yield return Path.Combine(_appData.GetAppDataDirectory(), Fn);

        // 2. 随包部署（发布后 /assets/dictionaries 或 /dictionaries 子目录）
        var baseDir = AppContext.BaseDirectory;
        yield return Path.Combine(baseDir, "assets", "dictionaries", Fn);
        yield return Path.Combine(baseDir, "dictionaries", Fn);

        // 3. 仓库源代码树（开发阶段 fallback）
        var repoRoot = TryFindRepoRoot();
        if (repoRoot != null)
        {
            yield return Path.Combine(repoRoot, "assets", "dictionaries", Fn);
        }
    }

    private static string? TryFindRepoRoot()
    {
        var cur = AppContext.BaseDirectory;
        for (int i = 0; i < 8; i++)
        {
            if (cur == null) break;
            if (File.Exists(Path.Combine(cur, "QuickTranslate.sln"))) return cur;
            cur = Path.GetDirectoryName(cur);
        }
        return null;
    }

    // Retain a private immutable snapshot, so a replacement on disk cannot
    // invalidate offsets. Only actual translations decode phonetics and meanings.
    private sealed record PackedIndex(byte[] Bytes, Dictionary<string, int> Offsets)
    {
        public int Count => Offsets.Count;

        public Entry Decode(int offset)
        {
            var phonetic = StrictUtf8.GetString(ReadField(Bytes, ref offset, MaxPhoneticBytes, true));
            var translation = StrictUtf8.GetString(ReadField(Bytes, ref offset, MaxTranslationBytes, false));
            return new Entry(translation, string.IsNullOrWhiteSpace(phonetic) ? null : phonetic);
        }
    }

    private static PackedIndex LoadPacked(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
            bufferSize: 64 * 1024, FileOptions.SequentialScan);
        long length = stream.Length;
        if (length > MaxPackedBytes) throw new InvalidDataException("Packed file exceeds size limit");
        var bytes = GC.AllocateUninitializedArray<byte>((int)length);
        stream.ReadExactly(bytes);
        int pos = 0;
        var magic = ReadInt(bytes, ref pos);
        if (magic != 0x45434431 && (magic != 0x49444345 || ReadInt(bytes, ref pos) != 0x00005443))
            throw new InvalidDataException("Bad packed magic");
        if (ReadInt(bytes, ref pos) != 1) throw new InvalidDataException("Unsupported packed version");
        var count = ReadInt(bytes, ref pos);
        if (count <= 0 || count > 5_000_000 || (long)count * 14 > length - pos)
            throw new InvalidDataException("Invalid packed entry count");

        var offsets = new Dictionary<string, int>(count, StringComparer.Ordinal);
        for (int i = 0; i < count; i++)
        {
            var key = NormalizeKey(StrictUtf8.GetString(ReadField(bytes, ref pos, MaxWordBytes, false)));
            int offset = pos;
            var phonetic = ReadField(bytes, ref pos, MaxPhoneticBytes, true);
            var translation = ReadField(bytes, ref pos, MaxTranslationBytes, false);
            // Validate the entire candidate before publication, including ignored duplicates.
            _ = StrictUtf8.GetCharCount(phonetic);
            _ = StrictUtf8.GetCharCount(translation);
            if (key.Length != 0 && !IsBlank(translation)) offsets.TryAdd(key, offset);
        }
        if (pos != length) throw new InvalidDataException("Trailing packed data");
        return new PackedIndex(bytes, offsets);
    }

    private static bool IsBlank(ReadOnlySpan<byte> value)
    {
        while (!value.IsEmpty)
        {
            // StrictUtf8 already validated the buffer.
            Rune.DecodeFromUtf8(value, out var rune, out int consumed);
            if (!Rune.IsWhiteSpace(rune)) return false;
            value = value[consumed..];
        }
        return true;
    }

    private static int ReadInt(byte[] bytes, ref int pos)
    {
        if (bytes.Length - pos < sizeof(int)) throw new InvalidDataException("Truncated packed data");
        int value = BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(pos));
        pos += sizeof(int);
        return value;
    }

    private static ReadOnlySpan<byte> ReadField(byte[] bytes, ref int pos, int maximumBytes, bool allowEmpty)
    {
        int length = ReadInt(bytes, ref pos);
        if (length < (allowEmpty ? 0 : 1) || length > maximumBytes || length > bytes.Length - pos)
            throw new InvalidDataException("Invalid packed field length");
        var field = bytes.AsSpan(pos, length);
        pos += length;
        return field;
    }

    private int LoadOverlay(Dictionary<string, Entry> dest)
    {
        var path = Path.Combine(_appData.GetAppDataDirectory(), "custom-dictionary.txt");
        if (!File.Exists(path)) return 0;

        int added = 0;
        try
        {
            // 简单格式，每行：word\tphonetic(可空)\ttranslation
            // 或者 ：word,translation （两种都支持）
            using var reader = new StreamReader(path, Encoding.UTF8);
            string? line;
            while ((line = reader.ReadLine()) != null)
            {
                if (string.IsNullOrWhiteSpace(line) || line.StartsWith('#')) continue;

                string word, phonetic, translation;
                if (line.Contains('\t', StringComparison.Ordinal))
                {
                    var parts = line.Split('\t', 3, StringSplitOptions.None);
                    word = parts[0].Trim();
                    phonetic = parts.Length > 1 ? parts[1].Trim() : "";
                    translation = parts.Length > 2 ? parts[2].Trim() : "";
                }
                else if (line.Contains(',', StringComparison.Ordinal))
                {
                    var idx = line.IndexOf(',', StringComparison.Ordinal);
                    word = line.Substring(0, idx).Trim();
                    phonetic = "";
                    translation = line.Substring(idx + 1).Trim();
                }
                else
                {
                    continue;
                }

                if (string.IsNullOrWhiteSpace(word) || string.IsNullOrWhiteSpace(translation)) continue;
                var key = NormalizeKey(word);
                dest[key] = new Entry(translation, string.IsNullOrWhiteSpace(phonetic) ? null : phonetic);
                added++;
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "读取 custom-dictionary.txt 失败，已忽略：{Path}", path);
        }

        return added;
    }

    // ============================================================
    // 内部嵌套类型
    // ============================================================

    private readonly record struct Entry(string Translation, string? Phonetic);

    private sealed class DictionarySnapshot
    {
        public PackedIndex Main { get; }
        public FrozenDictionary<string, Entry> Overlay { get; }
        public int TotalCount => Main.Count + Overlay.Count;

        public DictionarySnapshot(
            PackedIndex main,
            FrozenDictionary<string, Entry> overlay)
        {
            Main = main;
            Overlay = overlay;
        }
    }
}
