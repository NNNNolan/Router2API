using System.Buffers.Text;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Router.Infrastructure.Services.Privacy;

/// <summary>每次请求的独立检测器。白名单跳过 block 规则，其余规则与失败边界保持不变。</summary>
public sealed class PrivacyInspection(PrivacyPolicy policy, ReadOnlySpan<byte> placeholderKey, bool skipBlock = false) : IDisposable
{
    private const int MatchLimit = 1024;
    private const int TextLimit = 16 * 1024 * 1024;
    private const string Prefix = "[R2A_";
    private const int DigestChars = 22;
    private static readonly byte[] PrefixUtf8 = Encoding.UTF8.GetBytes(Prefix);
    private static readonly Regex Base64Images = new(
        """data:image(?:/|\\/|\\u002f)(?:[a-z0-9.+-]|\\u002b)+(?:;[a-z0-9.+-]+=[^;,\s"'<>]+)*;base64,"""
        + @"(?:[a-z0-9+/]|\\/|\\u002[bf])+(?:=|\\u003d){0,2}",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking, TimeSpan.FromMilliseconds(500));
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private readonly Dictionary<string, string> _originals = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _placeholders = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<(string Category, string Action, string Sample)>> _hits = new(StringComparer.Ordinal);
    private byte[] _key = placeholderKey.Length == 32 ? placeholderKey.ToArray()
        : throw new ArgumentException("脱敏密钥必须为 32 字节。", nameof(placeholderKey));
    private readonly Dictionary<string, List<(int Start, int End)>> _pending = new(StringComparer.Ordinal);
    private readonly HashSet<string> _literals = new(StringComparer.Ordinal);
    private int _matches;
    private int _characters;
    private bool _blocked;
    private string? _error;

    /// <summary>还原映射只属于此请求，禁止序列化或放进日志。</summary>
    public IReadOnlyDictionary<string, string> RestoreMap => _originals;
    public bool DryRun => policy.Options.DryRun;
    public bool CanRedact { get; } = policy.Rules.Any(rule => rule.Action == "redact");
    public bool HasPendingRedactions => _pending.Count != 0;
    public bool SkipBlock { get; } = skipBlock;
    public bool Failed => _error is not null;
    public bool Blocked => !SkipBlock && _blocked && !DryRun && !Failed;

    /// <summary>单段文本的完整检测和改写。</summary>
    public string Inspect(string text)
    {
        Scan(text);
        return FinishScan().GetValueOrDefault(text, text);
    }

    /// <summary>保留输入中已有的字面标记，防止原文回填覆盖用户引用的标记。</summary>
    private void ReserveLiterals(string text)
    {
        if (DryRun || !CanRedact) return;
        var tokenLength = Prefix.Length + DigestChars + 1;
        var rest = text.AsSpan();
        int index;
        while ((index = rest.IndexOf(Prefix, StringComparison.Ordinal)) >= 0)
        {
            rest = rest[index..];
            if (rest.Length >= tokenLength && rest[tokenLength - 1] == ']'
                && Base64Url.IsValid(rest.Slice(Prefix.Length, DigestChars)))
                _literals.Add(rest[..tokenLength].ToString());
            rest = rest[Prefix.Length..];
        }
    }

    /// <summary>双层 JSON 工具参数里的字面标记可能使用内层 Unicode 转义，外层正文只能看见转义文本。</summary>
    public void ReserveArgumentLiterals(JsonElement arguments)
    {
        if (DryRun || !CanRedact || JsonMarshal.GetRawUtf8Value(arguments).IndexOf("\\u00"u8) < 0) return;
        ReserveJsonLiterals(arguments);
    }

    // 未参与规则检测的字段和属性名也可能被模型引用。使用已有文档，只解码可能含标记的字符串。
    private void ReserveJsonLiterals(JsonElement body)
    {
        if (!MayContainLiteral(JsonMarshal.GetRawUtf8Value(body))) return;
        Visit(body);

        void Visit(JsonElement element)
        {
            switch (element.ValueKind)
            {
                case JsonValueKind.Object:
                    foreach (var property in element.EnumerateObject())
                    {
                        if (MayContainLiteral(JsonMarshal.GetRawUtf8PropertyName(property))) ReserveLiterals(property.Name);
                        Visit(property.Value);
                    }
                    break;
                case JsonValueKind.Array:
                    foreach (var item in element.EnumerateArray()) Visit(item);
                    break;
                case JsonValueKind.String when MayContainLiteral(JsonMarshal.GetRawUtf8Value(element)):
                    ReserveLiterals(element.GetString()!);
                    break;
            }
        }

        // 首字符 '[' 为普通字符时下个字符是 R 或转义符，否则 '[' 自身必须以 \u005b 表示。
        static bool MayContainLiteral(ReadOnlySpan<byte> value) => value.IndexOf(PrefixUtf8) >= 0
            || (value.IndexOf("\\u00"u8) >= 0 && (value.IndexOf("[R"u8) >= 0 || value.IndexOf("[\\"u8) >= 0
                || value.IndexOf("\\u005b"u8) >= 0 || value.IndexOf("\\u005B"u8) >= 0));
    }

    /// <summary>收集规则命中和区间。整个请求扫描完毕后才为各区间分配占位符。</summary>
    public void Scan(string text)
    {
        ObjectDisposedException.ThrowIf(_key.Length == 0, this);
        _characters += text.Length;
        if (_characters > TextLimit || _clock.Elapsed > TimeSpan.FromSeconds(5))
            throw Fail("隐私检测超过请求预算。");
        ReserveLiterals(text);
        var matches = new List<(int Start, int Length)>();
        try
        {
            var textRanges = TextRanges(text);
            foreach (var rule in policy.Rules)
            {
                if (SkipBlock && rule.Action == "block") continue;
                foreach (var (start, length) in textRanges)
                {
                    for (var match = rule.Regex.Match(text, start, length); match.Success; match = match.NextMatch())
                    {
                        if (match.Length == 0) throw Fail("隐私规则匹配了空字符串。");
                        if (rule.Category == "credit_card" && !IsCard(match.Value)) continue;
                        if (++_matches > MatchLimit || _clock.Elapsed > TimeSpan.FromSeconds(5))
                            throw Fail("隐私检测超过请求预算。");
                        _blocked |= rule.Action == "block";
                        if (!_hits.TryGetValue(rule.Id, out var hits)) _hits[rule.Id] = hits = [];
                        // 不保留任何原始字符；样本只描述长度，调试日志也不会成为敏感数据的第二份副本。
                        hits.Add((rule.Category, rule.Action, $"••••（{match.Length} 字符）"));
                        if (rule.Action == "redact")
                            matches.Add((match.Index, match.Length));
                    }
                }
            }
        }
        catch (RegexMatchTimeoutException) { throw Fail("隐私规则执行超时。"); }
        if (DryRun || matches.Count == 0 || _pending.ContainsKey(text)) return;
        // 重叠脱敏区间取并集；告警、阻断的检查仍基于同一份未修改文本。
        var ranges = new List<(int Start, int End)>();
        foreach (var match in matches.OrderBy(match => match.Start).ThenByDescending(match => match.Length))
        {
            if (ranges.Count == 0 || match.Start >= ranges[^1].End)
                ranges.Add((match.Start, match.Start + match.Length));
            else
                ranges[^1] = (ranges[^1].Start, Math.Max(ranges[^1].End, match.Start + match.Length));
        }
        _pending.Add(text, ranges);
    }

    /// <summary>按最终合并的原文区间生成替换；完成后无需在响应生命周期内保存整段请求正文。</summary>
    public IReadOnlyDictionary<string, string> FinishScan(JsonElement? body = null)
    {
        try
        {
            if (_pending.Count == 0) return ReadOnlyDictionary<string, string>.Empty;
            if (body is { } raw) ReserveJsonLiterals(raw);
            var replacements = new Dictionary<string, string>(_pending.Count, StringComparer.Ordinal);
            foreach (var (text, ranges) in _pending) replacements.Add(text, Rewrite(text, ranges));
            return replacements;
        }
        finally { _pending.Clear(); _literals.Clear(); }
    }

    private string Rewrite(string text, List<(int Start, int End)> ranges)
    {
        var result = new StringBuilder();
        var offset = 0;
        foreach (var range in ranges)
        {
            result.Append(text, offset, range.Start - offset);
            var original = text[range.Start..range.End];
            if (!_placeholders.TryGetValue(original, out var placeholder))
            {
                placeholder = Mint(original);
                _placeholders.Add(original, placeholder);
                _originals.Add(placeholder, original);
            }
            result.Append(placeholder);
            offset = range.End;
        }
        return result.Append(text, offset, text.Length - offset).ToString();
    }

    private string Mint(string original)
    {
        var bytes = Encoding.UTF8.GetBytes(original);
        Span<byte> digest = stackalloc byte[HMACSHA256.HashSizeInBytes];
        try { HMACSHA256.HashData(_key, bytes, digest); }
        finally { CryptographicOperations.ZeroMemory(bytes); }
        Span<byte> retryInput = stackalloc byte[1 + HMACSHA256.HashSizeInBytes];
        retryInput[0] = 0xff; // 非 UTF-8 起始字节，将备用候选与任何原文的 HMAC 输入分隔。
        while (true)
        {
            var token = Prefix + Base64Url.EncodeToString(digest[..16]) + "]";
            if (!_literals.Contains(token) && !_originals.ContainsKey(token)) return token;
            if (_clock.Elapsed > TimeSpan.FromSeconds(5)) throw Fail("隐私检测超过请求预算。");
            digest.CopyTo(retryInput[1..]);
            HMACSHA256.HashData(_key, retryInput, digest);
        }
    }

    /// <summary>持久化结果只含聚合和掩码；不会暴露还原映射。</summary>
    public PrivacyReport Report() => new(DryRun, Blocked, Failed || DryRun || Blocked ? 0 : _originals.Count,
        _hits.Select(pair => new PrivacyHit(pair.Key, pair.Value[0].Category, pair.Value[0].Action, pair.Value.Count,
            pair.Value.Select(hit => hit.Sample).Distinct(StringComparer.Ordinal).Take(3).ToArray())).ToArray(), _error);

    private PrivacyInspectionException Fail(string message)
    {
        _error = message;
        return new PrivacyInspectionException(message);
    }

    private static List<(int Start, int Length)> TextRanges(string text)
    {
        // 图片编码不参与文本规则；保留原始偏移，避免脱敏正文时改坏图片或漏掉前后文本。
        var ranges = new List<(int Start, int Length)>();
        var start = 0;
        foreach (Match image in Base64Images.Matches(text))
        {
            if (image.Index > start) ranges.Add((start, image.Index - start));
            start = image.Index + image.Length;
        }
        if (start < text.Length) ranges.Add((start, text.Length - start));
        return ranges;
    }

    private static bool IsCard(string text)
    {
        var digits = text.Where(char.IsAsciiDigit).Select(character => character - '0').ToArray();
        if (digits.Length is < 13 or > 19 || digits.All(digit => digit == digits[0])) return false;
        // 13 位短卡号仅接受 Visa / Maestro 的常见前缀；Luhn 本身不能区分卡号与毫秒时间戳。
        var prefix = digits[0] * 10 + digits[1];
        if (digits.Length == 13 && prefix is not (>= 40 and <= 49 or 50 or >= 56 and <= 69)) return false;
        var sum = 0;
        for (var index = digits.Length - 1; index >= 0; index--)
        {
            var digit = digits[index];
            if ((digits.Length - 1 - index) % 2 == 1) { digit *= 2; if (digit > 9) digit -= 9; }
            sum += digit;
        }
        return sum % 10 == 0;
    }

    /// <summary>在成功、失败和取消的共同释放点丢弃原文引用。</summary>
    public void Dispose()
    {
        _originals.Clear();
        _placeholders.Clear();
        _pending.Clear();
        _literals.Clear();
        CryptographicOperations.ZeroMemory(_key);
        _key = [];
    }
}

/// <summary>只使用固定描述的护栏失败，不能包含待检测文本或正则匹配原文。</summary>
public sealed class PrivacyInspectionException(string message) : Exception(message);
