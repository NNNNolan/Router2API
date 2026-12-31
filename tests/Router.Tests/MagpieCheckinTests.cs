using System.Text.Json.Nodes;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Router.Host.Plugins.Magpie;

namespace Router.Tests;

[TestClass]
public sealed class MagpieCheckinTests
{
    private static readonly DateTimeOffset Noon = new(2026, 12, 30, 4, 0, 0, TimeSpan.Zero); // 北京 12:00

    [TestMethod]
    public void SettingsFollowMagpiePluginCheckinPrecedenceAndLegacySwitches()
    {
        var settings = JsonNode.Parse("""
            {
              "workbuddyCheckin": true,
              "traeCheckin": true,
              "minimaxCheckin": true,
              "qoderCheckin": true,
              "pluginCheckins": { "workbuddy": false }
            }
            """)!.AsObject();

        MagpieCheckinStore.IsEnabled(settings, "workbuddy").Should().BeFalse("pluginCheckins 优先于旧开关");
        MagpieCheckinStore.IsEnabled(settings, "workbuddy-ai").Should().BeFalse();
        MagpieCheckinStore.IsEnabled(settings, "trae-cn").Should().BeTrue();
        MagpieCheckinStore.IsEnabled(settings, "minimax-code").Should().BeTrue();
        MagpieCheckinStore.IsEnabled(settings, "minimax-code-global").Should().BeTrue();
        MagpieCheckinStore.IsEnabled(settings, "qoder").Should().BeTrue();
        MagpieCheckinStore.IsEnabled(settings, "qoder-cn").Should().BeTrue();

        settings.Remove("pluginCheckins");
        MagpieCheckinStore.IsEnabled(settings, "workbuddy").Should().BeTrue();
    }

    [TestMethod]
    public void IsDueMirrorsMagpieSettlementRetryAndRecheckRules()
    {
        var today = MagpieCheckinStore.BeijingDate(Noon);
        JsonObject Record(DateTimeOffset at, string outcome = "claimed", string until = "",
            string claimed = "", bool offline = false, int tries = 0)
            => MagpieCheckinStore.Record(today, at, outcome, 100, 1, "", until, claimed: claimed,
                offline: offline, tries: tries);

        MagpieCheckinStore.IsDue(null, Noon, "workbuddy").Should().BeTrue();
        var yesterday = Record(Noon.AddMinutes(-1), "claimed");
        yesterday["day"] = "2026-12-29";
        MagpieCheckinStore.IsDue(yesterday, Noon, "workbuddy").Should().BeTrue();

        MagpieCheckinStore.IsDue(Record(Noon.AddMinutes(-31)), Noon, "workbuddy").Should().BeFalse();
        MagpieCheckinStore.IsDue(Record(Noon.AddMinutes(-10), "done"), Noon, "workbuddy").Should().BeFalse();
        MagpieCheckinStore.IsDue(Record(Noon.AddMinutes(-31), "done"), Noon, "workbuddy").Should().BeTrue(
            "北京时间中午前未记录 claimed 的 done 是暂定结果，需要 30 分钟后复查");
        MagpieCheckinStore.IsDue(Record(Noon.AddMinutes(-31), "done",
            claimed: Noon.AddMinutes(-30).ToString("O")), Noon, "workbuddy").Should().BeFalse();
        MagpieCheckinStore.IsDue(Record(Noon.AddMinutes(10), "done"), Noon.AddMinutes(41), "workbuddy")
            .Should().BeFalse();
        MagpieCheckinStore.IsDue(Record(Noon.AddMinutes(-31), "inactive"), Noon, "workbuddy").Should().BeTrue();
        MagpieCheckinStore.IsDue(Record(Noon.AddMinutes(-10), "done", Noon.AddMinutes(5).ToString("O")),
            Noon, "workbuddy").Should().BeFalse();
        MagpieCheckinStore.IsDue(Record(Noon.AddMinutes(-10), "done", Noon.AddMinutes(-1).ToString("O")),
            Noon, "workbuddy").Should().BeTrue();

        MagpieCheckinStore.IsDue(Record(Noon.AddMinutes(-29), "failed"), Noon, "workbuddy").Should().BeFalse();
        MagpieCheckinStore.IsDue(Record(Noon.AddMinutes(-30), "failed"), Noon, "workbuddy").Should().BeTrue();
        MagpieCheckinStore.IsDue(Record(Noon.AddSeconds(-59), "failed", offline: true), Noon, "workbuddy").Should().BeFalse();
        MagpieCheckinStore.IsDue(Record(Noon.AddSeconds(-61), "failed", offline: true), Noon, "workbuddy").Should().BeTrue();
        MagpieCheckinStore.IsDue(Record(Noon.AddSeconds(-119), "failed", offline: true, tries: 1),
            Noon, "workbuddy").Should().BeFalse();
        MagpieCheckinStore.IsDue(Record(Noon.AddSeconds(-121), "failed", offline: true, tries: 1),
            Noon, "workbuddy").Should().BeTrue();
        MagpieCheckinStore.IsDue(Record(Noon.AddMinutes(-10), "failed", Noon.AddMinutes(30).ToString("O")),
            Noon.AddMinutes(25), "workbuddy").Should().BeFalse();
        MagpieCheckinStore.IsDue(Record(Noon.AddMinutes(-10), "failed", Noon.AddMinutes(30).ToString("O")),
            Noon.AddMinutes(31), "workbuddy").Should().BeTrue();

        MagpieCheckinStore.IsDue(Record(Noon.AddMinutes(-31)), Noon, "qoder").Should().BeTrue();
        MagpieCheckinStore.IsDue(Record(Noon.AddMinutes(-10)), Noon, "qoder").Should().BeFalse();
        MagpieCheckinStore.IsDue(Record(Noon.AddMinutes(-31), "captcha"), Noon, "qoder").Should().BeFalse();
        MagpieCheckinStore.IsDue(Record(Noon.AddMinutes(-31), "ineligible"), Noon, "qoder").Should().BeTrue();
        MagpieCheckinStore.IsDue(Record(Noon.AddMinutes(10), "ineligible"), Noon.AddMinutes(41), "qoder")
            .Should().BeFalse();
    }

    [TestMethod]
    public void AutoCheckinStartsAtTenBeijingTime()
    {
        MagpieCheckinStore.IsAutoCheckinTime(new DateTimeOffset(2026, 12, 30, 1, 59, 59, TimeSpan.Zero))
            .Should().BeFalse("北京时间 09:59:59 尚未到 10:00");
        MagpieCheckinStore.IsAutoCheckinTime(new DateTimeOffset(2026, 12, 30, 2, 0, 0, TimeSpan.Zero))
            .Should().BeTrue("北京时间 10:00 开始自动签到");
        MagpieCheckinStore.IsAutoCheckinTime(new DateTimeOffset(2026, 12, 30, 15, 59, 59, TimeSpan.Zero))
            .Should().BeTrue("北京时间 23:59:59 仍可执行");
        MagpieCheckinStore.IsAutoCheckinTime(new DateTimeOffset(2026, 12, 30, 16, 0, 0, TimeSpan.Zero))
            .Should().BeFalse("北京时间次日 00:00 需等当天 10:00");
        MagpieCheckinStore.IsAutoCheckinTime(new DateTimeOffset(2026, 12, 30, 10, 0, 0, TimeSpan.FromHours(8)))
            .Should().BeTrue();
    }

    [TestMethod]
    public void AutoCheckinStartTimeReadsConfigurationAndRejectsInvalidValues()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            [MagpieCheckinSchedule.ConfigKey] = "08:30"
        }).Build();

        MagpieCheckinSchedule.ConfiguredValue(configuration).Should().Be("08:30");
        var start = MagpieCheckinSchedule.ConfiguredStart(configuration);
        start.Should().Be(new TimeSpan(8, 30, 0));
        MagpieCheckinStore.IsAutoCheckinTime(new DateTimeOffset(2026, 12, 30, 0, 29, 59, TimeSpan.Zero), start)
            .Should().BeFalse("北京时间 08:29:59 尚未到 08:30");
        MagpieCheckinStore.IsAutoCheckinTime(new DateTimeOffset(2026, 12, 30, 0, 30, 0, TimeSpan.Zero), start)
            .Should().BeTrue("北京时间 08:30 开始自动签到");

        MagpieCheckinSchedule.Normalize("8:30").Should().Be("08:30");
        MagpieCheckinSchedule.Normalize(" ").Should().Be("10:00");
        Action invalid = () => MagpieCheckinSchedule.Normalize("24:00");
        invalid.Should().Throw<ArgumentException>();
        MagpieCheckinSchedule.ConfiguredValue(null).Should().Be("10:00");
    }

    [TestMethod]
    public async Task SettingsAndLedgerUseMagpieFileCompatibility()
    {
        var directory = Path.Combine(Path.GetTempPath(), "router-magpie-checkin-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var store = new MagpieCheckinStore(directory, NullLogger.Instance);
            File.WriteAllText(Path.Combine(directory, "settings.json"), """{"theme":"dark","checkinOff":["workbuddy|workbuddy#off"]}""");

            await store.SetEnabledAsync("workbuddy", true, CancellationToken.None);
            var settings = JsonNode.Parse(File.ReadAllText(Path.Combine(directory, "settings.json")))!.AsObject();
            settings["theme"]!.GetValue<string>().Should().Be("dark");
            settings["pluginCheckins"]!["workbuddy"]!.GetValue<bool>().Should().BeTrue();
            settings["workbuddyCheckin"]!.GetValue<bool>().Should().BeTrue();
            MagpieCheckinStore.IsAccountOff(settings, "workbuddy", "off").Should().BeTrue();
            MagpieCheckinStore.IsAccountOff(settings, "workbuddy", "on").Should().BeFalse();

            var claimed = MagpieCheckinStore.Record(MagpieCheckinStore.BeijingDate(Noon), Noon, "claimed",
                100, 2, "ok", "2026-12-30T16:00:00Z");
            await store.WriteRecordAsync("workbuddy", "workbuddy#acct", claimed, CancellationToken.None);
            var ledger = JsonNode.Parse(File.ReadAllText(Path.Combine(directory, "plugin-checkin.json")))!.AsObject();
            var entry = ledger["workbuddy|workbuddy#acct"]!.AsObject();
            entry["day"]!.GetValue<string>().Should().Be("2026-12-30");
            entry["outcome"]!.GetValue<string>().Should().Be("claimed");
            entry["credit"]!.GetValue<double>().Should().Be(100);
            entry["until"]!.GetValue<string>().Should().Be(MagpieCheckinStore.NormalizeTime("2026-12-30T16:00:00Z"));

            var emptyUntil = MagpieCheckinStore.Record("2026-12-30", Noon, "done", 0, 0, "", "");
            await store.WriteRecordAsync("workbuddy", "workbuddy#empty", emptyUntil, CancellationToken.None);
            var ledgerEmpty = JsonNode.Parse(File.ReadAllText(Path.Combine(directory, "plugin-checkin.json")))!.AsObject();
            var empty = ledgerEmpty["workbuddy|workbuddy#empty"]!.AsObject();
            empty.ContainsKey("until").Should().BeFalse("Magpie 用 time.Time 解析 until，空字符串会破坏整份账本");
            empty.ContainsKey("credit").Should().BeFalse();
            empty.ContainsKey("msg").Should().BeFalse();
            var undated = MagpieCheckinStore.Record("", null, "failed", 0, 0, "", "");
            await store.WriteRecordAsync("workbuddy", "workbuddy#undated", undated, CancellationToken.None);
            var ledgerUndated = JsonNode.Parse(File.ReadAllText(Path.Combine(directory, "plugin-checkin.json")))!.AsObject();
            ledgerUndated["workbuddy|workbuddy#undated"]!.AsObject().ContainsKey("at").Should().BeFalse();
            var sanitized = MagpieCheckinStore.SanitizeRecord(empty);
            sanitized["credit"]!.GetValue<double>().Should().Be(0);
            sanitized["until"]!.GetValue<string>().Should().BeEmpty();

            var invalidPath = Path.Combine(directory, "plugin-checkin.json");
            await File.WriteAllTextAsync(invalidPath, "{", CancellationToken.None);
            await FluentActions.Awaiting(() => store.ReadLedgerAsync(CancellationToken.None))
                .Should().ThrowAsync<InvalidDataException>();
            await FluentActions.Awaiting(() => store.WriteRecordAsync("workbuddy", "workbuddy#x", claimed,
                    CancellationToken.None))
                .Should().ThrowAsync<InvalidDataException>();
            (await File.ReadAllTextAsync(invalidPath, CancellationToken.None)).Should().Be("{");

            MagpieCheckinStore.BeijingDate(new DateTimeOffset(2026, 12, 30, 16, 30, 0, TimeSpan.Zero))
                .Should().Be("2026-12-31");
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }
}
