using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Router.Contracts.Domain;
using Router.Contracts.Host;
using Router.Host.Plugins.Magpie;

namespace Router.Host.Plugins;

internal sealed record MagpieCheckinSetting(string Provider, bool Enabled);

internal sealed record MagpieCheckinRun(string Provider, string? AccountId = null);

public sealed partial class PluginCatalog
{
    private const string MagpieCheckinTaskName = "magpie-checkin";
    private static readonly TimeSpan MagpieCheckinTimeout = TimeSpan.FromMinutes(2);
    private static readonly Regex MagpieCheckinUnanswered = new(
        @"\b(ECONNRESET|EPROTO|ECONNREFUSED|ETIMEDOUT|ENOTFOUND|EAI_AGAIN|EHOSTUNREACH|ENETUNREACH|ConnectionRefused|ConnectionClosed|FailedToOpenSocket|UND_ERR_CONNECT_TIMEOUT)\b|Unable to connect|socket connection was closed unexpectedly|The operation timed out|The operation was aborted due to timeout",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private readonly SemaphoreSlim _magpieCheckinRun = new(1, 1);
    private MagpieCheckinStore? _magpieCheckinStore;

    private MagpieCheckinStore CheckinFiles => _magpieCheckinStore ??= new MagpieCheckinStore(MagpieDataRoot, logger);

    internal async Task<JsonObject> MagpieCheckinProvidersAsync(CancellationToken token)
    {
        var settings = await CheckinFiles.ReadSettingsAsync(token);
        var rows = new JsonArray();
        var entries = new List<(string Provider, string AccountId)>();
        await EnterCatalogAsync(token);
        try
        {
            if (_magpie is not null)
            {
                foreach (var plugin in _plugins.Values.Where(item =>
                    item.Descriptor.State == "Active" && item.Descriptor.Runtime == "magpie" && item.Package is not null))
                {
                    var id = plugin.Descriptor.PluginKey;
                    if (!_magpie.Platforms.TryGetValue(id, out var names)) continue;
                    foreach (var name in names)
                    {
                        var platform = plugin.Package!.Platforms.SingleOrDefault(item => item.Name == name);
                        if (platform is null) continue;
                        var provider = await _magpie.ProviderAsync(name, false, token);
                        if (!IsJsonTrue(provider["checkin"])) continue;
                        var accounts = await platform.Host.Services.Accounts.ListAsync(name, token);
                        var accountRows = new JsonArray();
                        foreach (var account in accounts.Where(CheckinAccountUsable))
                        {
                            accountRows.Add(new JsonObject
                            {
                                ["accountId"] = account.Id,
                                ["label"] = AccountLabel(account),
                                ["enabled"] = !MagpieCheckinStore.IsAccountOff(settings, name, account.Id)
                            });
                            entries.Add((name, account.Id));
                        }
                        if (accountRows.Count == 0) continue;
                        rows.Add(new JsonObject
                        {
                            ["pluginKey"] = id,
                            ["provider"] = name,
                            ["name"] = provider["name"]?.ToString() is { Length: > 0 } display ? display : platform.DisplayName,
                            ["enabled"] = MagpieCheckinStore.IsEnabled(settings, name),
                            ["accounts"] = accountRows
                        });
                    }
                }
            }
        }
        finally { _reloadLock.Release(); }

        var ledger = await CheckinFiles.ReadLedgerAsync(token);
        var records = new Dictionary<(string Provider, string AccountId), JsonObject>();
        foreach (var (provider, accountId) in entries)
        {
            var key = provider + "|" + MagpieAccounts.Key(provider, accountId);
            if (ledger[key] is JsonObject record)
                records[(provider, accountId)] = MagpieCheckinStore.SanitizeRecord(record);
        }
        foreach (var row in rows.OfType<JsonObject>())
        {
            var provider = row["provider"]!.GetValue<string>();
            foreach (var account in row["accounts"]!.AsArray().OfType<JsonObject>())
            {
                var accountId = account["accountId"]!.GetValue<string>();
                account["record"] = records.TryGetValue((provider, accountId), out var record)
                    ? record.DeepClone()
                    : null;
            }
        }
        return new JsonObject
        {
            ["today"] = MagpieCheckinStore.BeijingDate(DateTimeOffset.UtcNow),
            ["providers"] = rows
        };
    }

    internal async Task<bool> SetMagpieCheckinAsync(string id, string provider, bool enabled, CancellationToken token)
    {
        ValidateCheckinTarget(id, provider, null);
        await EnterCatalogAsync(token);
        try
        {
            if (_magpie is null || !_magpie.Platforms.TryGetValue(id, out var names) || !names.Contains(provider) ||
                !_plugins.TryGetValue(id, out var active) || active.Descriptor.State != "Active")
                throw new InvalidOperationException("请先启用该 Magpie 插件。");
            var row = await _magpie.ProviderAsync(provider, false, token);
            if (!IsJsonTrue(row["checkin"])) throw new ArgumentException("该平台未声明签到能力。");
        }
        finally { _reloadLock.Release(); }
        return await CheckinFiles.SetEnabledAsync(provider, enabled, token);
    }

    internal async Task<JsonObject> RunMagpieCheckinAsync(string id, string provider, string? accountId, CancellationToken token)
    {
        ValidateCheckinTarget(id, provider, accountId);
        var targets = await MagpieCheckinAccountsAsync(id, provider, accountId, token);
        var results = new JsonArray();
        foreach (var account in targets)
        {
            var record = await RunMagpieCheckinAccountAsync(id, provider, account.Id, force: true, token);
            if (record is null) continue;
            results.Add(new JsonObject
            {
                ["accountId"] = account.Id,
                ["label"] = AccountLabel(account),
                ["record"] = record.DeepClone()
            });
        }
        return new JsonObject
        {
            ["today"] = MagpieCheckinStore.BeijingDate(DateTimeOffset.UtcNow),
            ["provider"] = provider,
            ["results"] = results
        };
    }

    internal async Task RunDueMagpieCheckinsAsync(CancellationToken token, DateTimeOffset? at = null)
    {
        var now = at ?? DateTimeOffset.UtcNow;
        var start = MagpieCheckinSchedule.ConfiguredStart(configuration);
        if (!MagpieCheckinStore.IsAutoCheckinTime(now, start)) return;
        var settings = await CheckinFiles.ReadSettingsAsync(token);
        var ledger = await CheckinFiles.ReadLedgerAsync(token);
        var work = new List<(string PluginKey, string Provider, string AccountId)>();
        await EnterCatalogAsync(token);
        try
        {
            if (_magpie is not null)
            {
                foreach (var plugin in _plugins.Values.Where(item =>
                    item.Descriptor.State == "Active" && item.Descriptor.Runtime == "magpie" && item.Package is not null))
                {
                    var id = plugin.Descriptor.PluginKey;
                    if (!_magpie.Platforms.TryGetValue(id, out var names)) continue;
                    foreach (var name in names)
                    {
                        if (!MagpieCheckinStore.IsEnabled(settings, name)) continue;
                        var provider = await _magpie.ProviderAsync(name, false, token);
                        if (!IsJsonTrue(provider["checkin"])) continue;
                        var platform = plugin.Package!.Platforms.SingleOrDefault(item => item.Name == name);
                        if (platform is null) continue;
                        var accounts = await platform.Host.Services.Accounts.ListAsync(name, token);
                        foreach (var account in accounts)
                        {
                            if (!CheckinAccountUsable(account) || MagpieCheckinStore.IsAccountOff(settings, name, account.Id))
                                continue;
                            var key = name + "|" + MagpieAccounts.Key(name, account.Id);
                            if (MagpieCheckinStore.IsDue(ledger[key] as JsonObject, now, name))
                                work.Add((id, name, account.Id));
                        }
                    }
                }
            }
        }
        finally { _reloadLock.Release(); }

        foreach (var item in work)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                var record = await RunMagpieCheckinAccountAsync(item.PluginKey, item.Provider, item.AccountId, false, token);
                if (record is null) continue;
                logger.LogInformation("Magpie check-in provider={Provider} account={AccountId} outcome={Outcome} credit={Credit}",
                    item.Provider, item.AccountId, record["outcome"]?.ToString(), record["credit"]?.ToString());
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                throw;
            }
            catch (InvalidOperationException exception)
            {
                logger.LogDebug("Magpie check-in skipped provider={Provider} account={AccountId} reason={Reason}",
                    item.Provider, item.AccountId, exception.Message);
            }
            catch (Exception exception)
            {
                logger.LogWarning(exception, "Magpie check-in failed provider={Provider} account={AccountId}",
                    item.Provider, item.AccountId);
            }
        }
    }

    private async Task<IReadOnlyList<Account>> MagpieCheckinAccountsAsync(string id, string provider,
        string? accountId, CancellationToken token)
    {
        await EnterCatalogAsync(token);
        try
        {
            var accounts = (await ActiveCheckinAccountsAsync(id, provider, token))
                .Where(CheckinAccountUsable).ToArray();
            if (accountId is not null)
            {
                var one = accounts.SingleOrDefault(account => account.Id == accountId);
                if (one is null) throw new InvalidOperationException("账号不存在或不属于该 Magpie 平台。");
                return [one];
            }
            var settings = await CheckinFiles.ReadSettingsAsync(token);
            return accounts.Where(account => !MagpieCheckinStore.IsAccountOff(settings, provider, account.Id)).ToArray();
        }
        finally { _reloadLock.Release(); }
    }

    private async Task<Account[]> ActiveCheckinAccountsAsync(string id, string provider, CancellationToken token)
    {
        if (_magpie is null || !_magpie.Platforms.TryGetValue(id, out var names) || !names.Contains(provider) ||
            !_plugins.TryGetValue(id, out var active) || active.Descriptor.State != "Active" || active.Package is null)
            throw new InvalidOperationException("请先启用该 Magpie 插件。");
        var row = await _magpie.ProviderAsync(provider, false, token);
        if (!IsJsonTrue(row["checkin"])) throw new ArgumentException("该平台未声明签到能力。");
        var platform = active.Package.Platforms.SingleOrDefault(item => item.Name == provider)
            ?? throw new InvalidOperationException("Magpie 未找到指定平台。");
        return (await platform.Host.Services.Accounts.ListAsync(provider, token)).ToArray();
    }

    private async Task<JsonObject?> RunMagpieCheckinAccountAsync(string id, string provider, string accountId,
        bool force, CancellationToken token)
    {
        await _magpieCheckinRun.WaitAsync(token);
        try
        {
            var accountKey = MagpieAccounts.Key(provider, accountId);
            var ledger = await CheckinFiles.ReadLedgerAsync(token);
            var previous = ledger[provider + "|" + accountKey] as JsonObject;
            var now = DateTimeOffset.UtcNow;
            if (!force)
            {
                if (!MagpieCheckinStore.IsDue(previous, now, provider)) return null;
            }
            else if (!NeedsManualCheckin(previous, now))
            {
                var skipped = MagpieCheckinStore.SanitizeRecord(previous);
                await WriteMagpieCheckinTaskAsync(id, provider, accountId, skipped,
                    "manual", now, now, statusOverride: "Skipped",
                    messageOverride: skipped["outcome"]?.ToString() == "captcha"
                        ? "今日等待验证码，未重复请求" : "今日已签到，未重复请求");
                return skipped;
            }

            MagpieHost host;
            RuntimePlugin plugin;
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(MagpieCheckinTimeout);
            await EnterCatalogAsync(token);
            try
            {
                if (_magpie is null || !_magpie.Platforms.TryGetValue(id, out var names) || !names.Contains(provider) ||
                    !_plugins.TryGetValue(id, out var active) || active.Descriptor.State != "Active" || active.Package is null)
                    throw new InvalidOperationException("请先启用该 Magpie 插件。");
                var providerRow = await _magpie.ProviderAsync(provider, false, token);
                if (!IsJsonTrue(providerRow["checkin"])) throw new ArgumentException("该平台未声明签到能力。");
                var platform = active.Package.Platforms.SingleOrDefault(item => item.Name == provider)
                    ?? throw new InvalidOperationException("Magpie 未找到指定平台。");
                var account = await platform.Host.Services.Accounts.GetAsync(accountId, token);
                if (account is null || account.Platform != provider || !CheckinAccountUsable(account))
                    throw new InvalidOperationException("账号未启用、已退出登录或不属于该 Magpie 平台。");
                host = _magpie;
                plugin = active;
                if (!plugin.TryEnterEndpoint()) throw new InvalidOperationException("插件正在重载，请稍后重试。");
            }
            finally { _reloadLock.Release(); }

            try
            {
                JsonObject record;
                var started = DateTimeOffset.UtcNow;
                try
                {
                    var result = await host.CheckinAsync(provider, accountId, timeout.Token) as JsonObject;
                    record = BuildCheckinRecord(result, started, previous);
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception exception) when (exception is PluginHostException or OperationCanceledException or JsonException)
                {
                    var message = exception is OperationCanceledException
                        ? "签到操作超时" : SafeMessage(exception);
                    var offline = exception is PluginHostException && MagpieCheckinUnanswered.IsMatch(message);
                    var tries = offline && IsSameDayOfflineFailure(previous, started)
                        ? (int)Math.Min(30, Math.Round(MagpieCheckinStore.Amount(previous!["tries"])) + 1)
                        : 0;
                    record = MagpieCheckinStore.Record(MagpieCheckinStore.BeijingDate(started), started,
                        "failed", 0, 0, message, "", offline: offline, tries: tries);
                }
                var trigger = force ? "manual" : "automatic";
                try
                {
                    await CheckinFiles.WriteRecordAsync(provider, accountKey, record, CancellationToken.None);
                }
                catch (Exception exception)
                {
                    await WriteMagpieCheckinTaskAsync(id, provider, accountId, record, trigger, started,
                        DateTimeOffset.UtcNow, statusOverride: "Failed",
                        messageOverride: "签到结果已返回，但账本写入失败：" + SafeMessage(exception));
                    throw;
                }
                await WriteMagpieCheckinTaskAsync(id, provider, accountId, record, trigger, started,
                    DateTimeOffset.UtcNow);
                return record;
            }
            finally { plugin.ExitEndpoint(); }
        }
        finally { _magpieCheckinRun.Release(); }
    }

    private async Task WriteMagpieCheckinTaskAsync(
        string pluginKey,
        string provider,
        string accountId,
        JsonObject record,
        string trigger,
        DateTimeOffset started,
        DateTimeOffset finished,
        string? statusOverride = null,
        string? messageOverride = null)
    {
        if (_taskLogs is null) return;
        var outcome = record["outcome"]?.ToString() ?? "";
        var credit = MagpieCheckinStore.Amount(record["credit"]);
        var streak = (int)Math.Min(int.MaxValue, Math.Round(MagpieCheckinStore.Amount(record["streak"])));
        var detail = record["msg"]?.ToString() ?? "";
        var status = statusOverride ?? outcome switch
        {
            "claimed" or "done" => "Success",
            "failed" => "Failed",
            _ => "Skipped"
        };
        var message = messageOverride ?? MagpieCheckinTaskMessage(outcome, credit, streak, detail);
        var error = status == "Failed" ? (detail.Length > 0 ? detail : message) : null;
        var details = new JsonObject
        {
            ["trigger"] = trigger,
            ["outcome"] = outcome,
            ["day"] = record["day"]?.ToString() ?? "",
            ["credit"] = credit,
            ["streak"] = streak,
            ["until"] = record["until"]?.ToString() ?? "",
            ["message"] = detail
        };
        var duration = (int)Math.Min(int.MaxValue,
            Math.Max(0, Math.Round((finished - started).TotalMilliseconds)));
        try
        {
            await _taskLogs.WriteAsync(new TaskLog
            {
                PluginKey = pluginKey,
                Platform = provider,
                TaskName = MagpieCheckinTaskName,
                AccountId = accountId,
                Status = status,
                Message = MagpieCheckinStore.Truncate(message, 500),
                Error = error is null ? null : MagpieCheckinStore.Truncate(error, 500),
                DetailsJson = details.ToJsonString(),
                DurationMs = duration,
                StartedAt = started,
                FinishedAt = finished
            }, CancellationToken.None);
        }
        catch (Exception exception)
        {
            logger.LogWarning(exception,
                "failed to write Magpie check-in task log plugin={PluginKey} provider={Provider} account={AccountId}",
                pluginKey, provider, accountId);
        }
    }

    private static string MagpieCheckinTaskMessage(string outcome, double credit, int streak, string detail)
    {
        var summary = outcome switch
        {
            "claimed" => credit > 0 ? $"签到成功 +{FormatCredit(credit)} 积分" : "签到成功",
            "done" => credit > 0 ? $"今日已签到 +{FormatCredit(credit)} 积分" : "今日已签到",
            "captcha" => "需要验证码，未签到",
            "ineligible" => "账号不符合签到条件",
            "inactive" => "当前无可用签到活动",
            "failed" => "签到失败",
            _ => outcome.Length > 0 ? $"签到结果：{outcome}" : "签到无结果"
        };
        if (streak > 0 && outcome is "claimed" or "done") summary += $"（连续 {streak} 天）";
        if (!string.IsNullOrWhiteSpace(detail)) summary += "：" + detail;
        return summary;
    }

    private static string FormatCredit(double value)
        => value == Math.Floor(value)
            ? value.ToString("0", CultureInfo.InvariantCulture)
            : value.ToString("0.##", CultureInfo.InvariantCulture);

    private static bool NeedsManualCheckin(JsonObject? previous, DateTimeOffset now)
    {
        if (previous is null) return true;
        var today = MagpieCheckinStore.BeijingDate(now);
        if (!string.Equals(previous["day"]?.ToString(), today, StringComparison.Ordinal)) return true;
        if (TryParseTime(previous["until"]?.ToString(), out var until) && now >= until) return true;
        var outcome = previous["outcome"]?.ToString() ?? "";
        if (outcome is "claimed" or "captcha") return false;
        return outcome != "done" ||
               !TryParseTime(previous["claimed"]?.ToString(), out var claimed) ||
               !string.Equals(MagpieCheckinStore.BeijingDate(claimed), today, StringComparison.Ordinal);
    }

    private static JsonObject BuildCheckinRecord(JsonObject? raw, DateTimeOffset now, JsonObject? previous)
    {
        var today = MagpieCheckinStore.BeijingDate(now);
        var outcome = raw?["outcome"]?.ToString() ?? "";
        var message = MagpieCheckinStore.Truncate(raw?["msg"]?.ToString() ?? raw?["message"]?.ToString(), 500);
        if (!MagpieCheckinStore.IsKnownOutcome(outcome))
        {
            var said = string.IsNullOrEmpty(outcome) ? "无结果" : outcome;
            message = message.Length > 0 ? $"插件返回未知签到结果 {said}：{message}" : $"插件返回未知签到结果 {said}";
            outcome = "failed";
        }
        var credit = MagpieCheckinStore.Amount(raw?["credit"]);
        var streak = (int)Math.Min(int.MaxValue, Math.Round(MagpieCheckinStore.Amount(raw?["streak"])));
        var claimed = "";
        if (outcome == "claimed")
        {
            claimed = MagpieCheckinStore.NormalizeTime(now.ToString("O", CultureInfo.InvariantCulture));
        }
        else if (previous is not null && string.Equals(previous["day"]?.ToString(), today, StringComparison.Ordinal))
        {
            // 保留当天已领取标记：之后的 done 是同一份收益，不能再按“未领取”重复询问。
            var prevClaimed = MagpieCheckinStore.NormalizeTime(previous["claimed"]);
            if (prevClaimed.Length == 0 && previous["outcome"]?.ToString() == "claimed")
                prevClaimed = MagpieCheckinStore.NormalizeTime(previous["at"]);
            if (prevClaimed.Length > 0 && TryParseTime(prevClaimed, out var claimedAt) &&
                string.Equals(MagpieCheckinStore.BeijingDate(claimedAt), today, StringComparison.Ordinal))
            {
                claimed = prevClaimed;
                if (outcome == "done")
                {
                    if (credit <= 0) credit = MagpieCheckinStore.Amount(previous["credit"]);
                    if (streak <= 0)
                        streak = (int)Math.Min(int.MaxValue, Math.Round(MagpieCheckinStore.Amount(previous["streak"])));
                }
            }
        }
        return MagpieCheckinStore.Record(today, now, outcome, credit, streak, message,
            MagpieCheckinStore.NormalizeTime(raw?["until"]), claimed);
    }

    private static bool IsSameDayOfflineFailure(JsonObject? previous, DateTimeOffset now) =>
        previous is not null &&
        string.Equals(previous["day"]?.ToString(), MagpieCheckinStore.BeijingDate(now), StringComparison.Ordinal) &&
        previous["outcome"]?.ToString() == "failed" &&
        previous["offline"] is JsonValue flag && flag.TryGetValue<bool>(out var offline) && offline;

    private static bool TryParseTime(string? text, out DateTimeOffset value)
    {
        if (!string.IsNullOrWhiteSpace(text) &&
            DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsed))
        {
            value = parsed.ToUniversalTime();
            return true;
        }
        value = default;
        return false;
    }

    private static string SafeMessage(Exception exception)
        => MagpieCheckinStore.Truncate(exception.Message, 500);

    private static bool CheckinAccountUsable(Account account) =>
        account.Credential is MagpieCredential credential &&
        account.Status.State is not (ResourceState.Disabled or ResourceState.Invalid or ResourceState.Removed) &&
        credential.Auth.ValueKind == JsonValueKind.Object &&
        credential.Auth.TryGetProperty("type", out var type) &&
        type.ValueKind == JsonValueKind.String &&
        type.GetString() is "oauth" or "api";

    private static bool IsJsonTrue(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue<bool>(out var enabled) && enabled;

    private static string AccountLabel(Account account)
    {
        if (!string.IsNullOrWhiteSpace(account.Label))
            return MagpieCheckinStore.Truncate(account.Label, 128);
        if (account.Credential is MagpieCredential credential)
        {
            var summary = MagpieAccounts.Summary(credential);
            if (summary.GetValueOrDefault("accountId") is string name && name.Length > 0)
                return MagpieCheckinStore.Truncate(name, 128);
            if (summary.GetValueOrDefault("uid") is string uid && uid.Length > 0)
                return MagpieCheckinStore.Truncate(uid, 128);
        }
        return account.Id;
    }

    private static void ValidateCheckinTarget(string id, string provider, string? accountId)
    {
        if (!SafePluginKey(id) || string.IsNullOrWhiteSpace(provider) || provider.Length > 100 ||
            accountId is { Length: > 256 } || accountId is "")
            throw new ArgumentException("无效的 Magpie 签到参数。");
    }
}
