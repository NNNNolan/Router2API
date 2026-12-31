using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Configuration;

namespace Router.Host.Plugins.Magpie;

/// <summary>保持与 Magpie 插件签到相同的 settings.json / plugin-checkin.json 文件约定。</summary>
internal sealed class MagpieCheckinStore
{
    internal static readonly TimeSpan Retry = TimeSpan.FromMinutes(30);
    internal static readonly TimeSpan OfflineRetry = TimeSpan.FromMinutes(1);
    internal static readonly TimeSpan Recheck = TimeSpan.FromMinutes(30);

    private const int MaxFileBytes = 1024 * 1024;
    private const int MaxMessageLength = 500;
    private static readonly TimeSpan RetryHoldMax = TimeSpan.FromHours(24);
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> Gates =
        new(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
    private static readonly HashSet<string> Outcomes =
        ["claimed", "done", "ineligible", "inactive", "captcha", "failed"];
    private static readonly HashSet<string> RecheckProviders =
        new(StringComparer.OrdinalIgnoreCase) { "qoder", "qoder-cn", "zcode" };
    private static readonly Dictionary<string, string> LegacySwitches = new(StringComparer.Ordinal)
    {
        ["workbuddy"] = "workbuddyCheckin",
        ["trae-cn"] = "traeCheckin",
        ["minimax-code"] = "minimaxCheckin",
        ["minimax-code-global"] = "minimaxCheckin",
        ["qoder"] = "qoderCheckin",
        ["qoder-cn"] = "qoderCheckin"
    };

    private readonly string _directory;
    private readonly ILogger _logger;
    private readonly SemaphoreSlim _gate;

    internal MagpieCheckinStore(string directory, ILogger logger)
    {
        _directory = directory;
        _logger = logger;
        _gate = Gates.GetOrAdd(Path.GetFullPath(directory), _ => new SemaphoreSlim(1, 1));
    }

    private string SettingsPath => Path.Combine(_directory, "settings.json");
    private string LedgerPath => Path.Combine(_directory, "plugin-checkin.json");

    internal static string BeijingDate(DateTimeOffset now)
        => now.ToOffset(MagpieCheckinSchedule.BeijingOffset).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    internal static bool IsAutoCheckinTime(DateTimeOffset now, TimeSpan? start = null)
        => now.ToOffset(MagpieCheckinSchedule.BeijingOffset).TimeOfDay
           >= (start ?? MagpieCheckinSchedule.DefaultStart);

    internal static bool IsKnownOutcome(string? outcome) => outcome is not null && Outcomes.Contains(outcome);

    internal static bool IsEnabled(JsonObject settings, string provider)
    {
        if (settings["pluginCheckins"] is JsonObject map && TryBool(map[provider], out var enabled)) return enabled;
        return LegacySwitches.TryGetValue(provider, out var legacy) &&
               TryBool(settings[legacy], out var fallback) && fallback;
    }

    internal static bool IsAccountOff(JsonObject settings, string provider, string accountId)
    {
        if (settings["checkinOff"] is not JsonArray off) return false;
        var key = provider + "|" + MagpieAccounts.Key(provider, accountId);
        return off.Any(item => string.Equals(item?.ToString(), key, StringComparison.Ordinal));
    }

    // 与 Magpie checkiner 的 settled(day, now, soon=false) 保持一致。
    internal static bool IsDue(JsonObject? record, DateTimeOffset now, string provider)
    {
        if (record is null) return true;
        var outcome = record["outcome"]?.ToString() ?? "";
        var at = ParseTime(record["at"]);
        var until = ParseTime(record["until"]);
        if (outcome == "failed" && until is { } held && at is { } started)
        {
            var retry = RetryAfter(record);
            if (held > started + retry)
            {
                var hold = held - started > RetryHoldMax ? started + RetryHoldMax : held;
                if (now < hold) return false;
            }
        }
        var today = BeijingDate(now);
        if (!string.Equals(record["day"]?.ToString(), today, StringComparison.Ordinal)) return true;
        if (until is { } expiry && now >= expiry) return true;
        if (outcome == "failed") return at is null || now - at.Value >= RetryAfter(record);
        if (until is null && outcome is "done" or "inactive" or "ineligible" &&
            !ClaimedOn(record, today) &&
            (at is null || at.Value.ToOffset(MagpieCheckinSchedule.BeijingOffset).Hour < 12 && now - at.Value >= Recheck))
            return true;
        if (RecheckProviders.Contains(provider) && outcome is not ("captcha" or "ineligible"))
            return at is null || now - at.Value >= Recheck;
        return false;
    }

    private static bool ClaimedOn(JsonObject record, string day)
    {
        if (record["outcome"]?.ToString() == "claimed" &&
            string.Equals(record["day"]?.ToString(), day, StringComparison.Ordinal)) return true;
        return ParseTime(record["claimed"]) is { } claimed && BeijingDate(claimed) == day;
    }

    internal static JsonObject Record(string day, DateTimeOffset? at, string outcome,
        double credit, int streak, string message, string until, string claimed = "",
        bool offline = false, int tries = 0)
    {
        var record = new JsonObject
        {
            ["day"] = day,
            ["at"] = at is { } time ? time.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture) : "",
            ["outcome"] = outcome,
            ["credit"] = finiteNonNegative(credit),
            ["streak"] = Math.Max(0, streak),
            ["msg"] = Truncate(message, MaxMessageLength),
            ["until"] = NormalizeTime(until)
        };
        var claimedAt = NormalizeTime(claimed);
        if (claimedAt.Length > 0) record["claimed"] = claimedAt;
        if (offline) record["offline"] = true;
        if (tries > 0) record["tries"] = tries;
        return record;
    }

    // Magpie 的 Go 结构用 time.Time 解析 until/claimed；空字符串会让整份账本解析失败。
    internal static JsonObject LedgerRecord(JsonObject record)
    {
        var ledger = record.DeepClone().AsObject();
        if (ledger["credit"] is JsonValue credit && Amount(credit) == 0) ledger.Remove("credit");
        if (ledger["streak"] is JsonValue streak && Amount(streak) == 0) ledger.Remove("streak");
        if (string.IsNullOrEmpty(ledger["msg"]?.ToString())) ledger.Remove("msg");
        if (string.IsNullOrEmpty(ledger["at"]?.ToString())) ledger.Remove("at");
        if (string.IsNullOrEmpty(ledger["until"]?.ToString())) ledger.Remove("until");
        if (string.IsNullOrEmpty(ledger["claimed"]?.ToString())) ledger.Remove("claimed");
        if (ledger["offline"] is JsonValue offline && offline.TryGetValue<bool>(out var flag) && !flag) ledger.Remove("offline");
        if (ledger["tries"] is JsonValue tries && Amount(tries) == 0) ledger.Remove("tries");
        return ledger;
    }

    internal static JsonObject SanitizeRecord(JsonObject? record)
    {
        if (record is null)
            return Record("", null, "", 0, 0, "", "");
        var offline = record["offline"] is JsonValue flag && flag.TryGetValue<bool>(out var value) && value;
        var tries = (int)Math.Min(int.MaxValue, Math.Round(Amount(record["tries"])));
        return Record(
            record["day"]?.ToString() ?? "",
            ParseTime(record["at"]),
            record["outcome"]?.ToString() ?? "",
            Amount(record["credit"]),
            (int)Math.Min(int.MaxValue, Math.Round(Amount(record["streak"]))),
            record["msg"]?.ToString() ?? record["message"]?.ToString() ?? "",
            NormalizeTime(record["until"]),
            NormalizeTime(record["claimed"]),
            offline,
            Math.Max(0, tries));
    }

    internal static double Amount(JsonNode? node)
    {
        if (node is not JsonValue value) return 0;
        if (value.TryGetValue<double>(out var number) && double.IsFinite(number)) return Math.Max(0, number);
        if (value.TryGetValue<int>(out var integer32)) return Math.Max(0, integer32);
        if (value.TryGetValue<long>(out var integer)) return Math.Max(0, integer);
        if (value.TryGetValue<decimal>(out var decimalNumber))
            return decimalNumber >= 0 ? (double)decimalNumber : 0;
        return 0;
    }

    internal static string NormalizeTime(JsonNode? node) => NormalizeTime(node?.ToString());

    internal static string NormalizeTime(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return "";
        return DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsed)
            ? parsed.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture)
            : "";
    }

    internal static string Truncate(string? text, int maxLength)
    {
        if (string.IsNullOrEmpty(text)) return "";
        var chars = text.Where(character => !char.IsControl(character) || character is '\n' or '\t').ToArray();
        var cleaned = new string(chars).Trim();
        return cleaned.Length <= maxLength ? cleaned : cleaned[..maxLength];
    }

    internal async Task<JsonObject> ReadSettingsAsync(CancellationToken token)
    {
        await _gate.WaitAsync(token);
        try { return await ReadAsync(SettingsPath, token); }
        finally { _gate.Release(); }
    }

    internal async Task<JsonObject> ReadLedgerAsync(CancellationToken token)
    {
        await _gate.WaitAsync(token);
        try { return await ReadAsync(LedgerPath, token); }
        finally { _gate.Release(); }
    }

    internal async Task<bool> SetEnabledAsync(string provider, bool enabled, CancellationToken token)
    {
        await _gate.WaitAsync(token);
        try
        {
            var settings = await ReadAsync(SettingsPath, token);
            if (settings["pluginCheckins"] is not JsonObject map)
            {
                map = new JsonObject();
                settings["pluginCheckins"] = map;
            }
            map[provider] = enabled;
            if (LegacySwitches.TryGetValue(provider, out var legacy)) settings[legacy] = enabled;
            await WriteAsync(SettingsPath, settings, token);
            return enabled;
        }
        finally { _gate.Release(); }
    }

    internal async Task WriteRecordAsync(string provider, string accountKey, JsonObject record, CancellationToken token)
    {
        await _gate.WaitAsync(token);
        try
        {
            var ledger = await ReadAsync(LedgerPath, token);
            ledger[provider + "|" + accountKey] = LedgerRecord(record);
            await WriteAsync(LedgerPath, ledger, token);
        }
        finally { _gate.Release(); }
    }

    private static TimeSpan RetryAfter(JsonObject record)
    {
        var offline = record["offline"] is JsonValue flag && flag.TryGetValue<bool>(out var value) && value;
        if (!offline) return Retry;
        var tries = (int)Math.Min(5, Math.Max(0, Math.Round(Amount(record["tries"]))));
        return TimeSpan.FromTicks(Math.Min(Retry.Ticks, OfflineRetry.Ticks << tries));
    }

    private async Task<JsonObject> ReadAsync(string path, CancellationToken token)
    {
        if (!File.Exists(path)) return new JsonObject();
        try
        {
            if (new FileInfo(path).Length > MaxFileBytes) throw new InvalidDataException();
            var text = await File.ReadAllTextAsync(path, token);
            if (string.IsNullOrWhiteSpace(text)) return new JsonObject();
            return JsonNode.Parse(text) as JsonObject
                ?? throw new InvalidDataException($"Magpie 签到文件不是 JSON 对象：{path}");
        }
        catch (JsonException exception)
        {
            _logger.LogWarning(exception, "invalid Magpie check-in file path={Path}", path);
            throw new InvalidDataException($"Magpie 签到文件 JSON 无效：{path}", exception);
        }
    }

    private async Task WriteAsync(string path, JsonObject value, CancellationToken token)
    {
        Directory.CreateDirectory(_directory);
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            var text = value.ToJsonString(new JsonSerializerOptions { WriteIndented = true }) + "\n";
            await File.WriteAllTextAsync(temporary, text, new UTF8Encoding(false), token);
            if (!OperatingSystem.IsWindows())
                File.SetUnixFileMode(temporary, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            File.Move(temporary, path, overwrite: true);
        }
        finally
        {
            try { if (File.Exists(temporary)) File.Delete(temporary); }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
        }
    }

    private static bool TryBool(JsonNode? node, out bool value)
    {
        if (node is JsonValue json && json.TryGetValue<bool>(out var parsed))
        {
            value = parsed;
            return true;
        }
        value = false;
        return false;
    }

    private static DateTimeOffset? ParseTime(JsonNode? node)
    {
        var text = node?.ToString();
        if (string.IsNullOrWhiteSpace(text)) return null;
        return DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsed)
            ? parsed.ToUniversalTime()
            : null;
    }

    private static double finiteNonNegative(double value) => double.IsFinite(value) ? Math.Max(0, value) : 0;
}

internal static class MagpieCheckinSchedule
{
    internal const string ConfigKey = "Plugins:Magpie:CheckinStartTime";
    internal const string DefaultValue = "10:00";
    internal static readonly TimeSpan BeijingOffset = TimeSpan.FromHours(8);
    internal static readonly TimeSpan DefaultStart = new(10, 0, 0);
    private static readonly string[] Formats = ["HH:mm", "H:mm"];

    internal static string Normalize(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return DefaultValue;
        if (!TryParse(value, out var start))
            throw new ArgumentException("Magpie 签到开始时间必须使用 HH:mm 格式的 24 小时制时间，例如 10:00。", nameof(value));
        return start.ToString(@"hh\:mm", CultureInfo.InvariantCulture);
    }

    internal static string ConfiguredValue(IConfiguration? configuration)
    {
        var value = configuration?[ConfigKey];
        return TryParse(value, out var start)
            ? start.ToString(@"hh\:mm", CultureInfo.InvariantCulture)
            : DefaultValue;
    }

    internal static TimeSpan ConfiguredStart(IConfiguration? configuration)
        => TryParse(configuration?[ConfigKey], out var start) ? start : DefaultStart;

    internal static bool TryParse(string? value, out TimeSpan start)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            start = DefaultStart;
            return true;
        }
        if (TimeOnly.TryParseExact(value.Trim(), Formats, CultureInfo.InvariantCulture, DateTimeStyles.None, out var time))
        {
            start = time.ToTimeSpan();
            return true;
        }
        start = default;
        return false;
    }
}
