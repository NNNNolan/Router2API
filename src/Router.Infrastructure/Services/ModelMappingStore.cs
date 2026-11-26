using System.Text.Json;
using Router.Contracts.Host;
using Router.Infrastructure.Persistence;

namespace Router.Infrastructure.Services;

/// <summary>一个对外模型名及按调用优先级排列的插件目标。</summary>
public sealed record ModelMapping(string Id, string Name, bool Enabled, IReadOnlyList<ModelMappingTarget> Targets);

/// <summary>映射目标；RetryCount 沿用原字段名，表示包含首次请求的总尝试次数，空值继承插件策略。</summary>
/// <param name="PluginKey">目标插件。</param>
/// <param name="Platform">目标平台。</param>
/// <param name="Model">插件内模型。</param>
/// <param name="Enabled">是否启用目标。</param>
/// <param name="RetryCount">包含首次请求的总尝试次数；空值继承插件。</param>
/// <param name="FailureThreshold">连续失败多少轮后冷却；零表示不冷却。</param>
/// <param name="CooldownSeconds">冷却秒数；零表示不冷却。</param>
/// <param name="HideFromModelList">是否从公开模型列表隐藏此目标的原始模型；不影响调用或映射名。</param>
public sealed record ModelMappingTarget(string PluginKey, string Platform, string Model, bool Enabled = true,
    int? RetryCount = null, int FailureThreshold = 3, int CooldownSeconds = 300, bool HideFromModelList = false)
{
    public PlatformRegistration? ResolvePlatform(IPlatformRegistry platforms, out string? unavailableReason)
    {
        var registration = platforms.Get(Platform);
        unavailableReason = !Enabled ? "targetDisabled"
            : registration is null ? "platformMissing"
            : !registration.PluginKey.Equals(PluginKey, StringComparison.OrdinalIgnoreCase) ? "pluginMismatch"
            : !registration.Enabled ? "platformDisabled" : null;
        return unavailableReason is null ? registration : null;
    }
}

/// <summary>将整条映射原子保存为一行，数组顺序即调用顺序；每次请求读取独立快照。</summary>
public sealed class ModelMappingStore(SqlSugarDatabase database, ModelMappingHealth health)
{
    private readonly object _writeGate = new();

    /// <summary>读取所有映射，包括停用的映射。</summary>
    public IReadOnlyList<ModelMapping> List()
    {
        using var db = database.CreateClient();
        return db.Queryable<ModelMappingEntity>().OrderBy(row => row.Name).ToList().Select(Decode).ToArray();
    }

    /// <summary>按不区分大小写的对外模型名读取映射。</summary>
    public ModelMapping? Find(string name)
    {
        if (!IsValidName(name)) return null;
        var key = name.ToUpperInvariant();
        using var db = database.CreateClient();
        var row = db.Queryable<ModelMappingEntity>().First(row => row.NameKey == key);
        return row is null ? null : Decode(row);
    }

    /// <summary>创建或更新映射；更新必须指定已存在的 ID。</summary>
    /// <param name="mapping">完整映射；新建时 ID 留空。</param>
    /// <returns>包含稳定 ID 的持久化快照。</returns>
    public ModelMapping Save(ModelMapping mapping)
    {
        var draft = NormalizeDraft(mapping);
        var creating = string.IsNullOrEmpty(draft.Id);
        lock (_writeGate)
        {
            using var db = database.CreateClient();
            var key = draft.Name.ToUpperInvariant();
            if (db.Queryable<ModelMappingEntity>().Any(row => row.NameKey == key && row.Id != draft.Id))
                throw new InvalidOperationException("对外模型名已存在。");
            var saved = creating ? draft with { Id = Guid.NewGuid().ToString("N") } : draft;
            var row = new ModelMappingEntity
            {
                Id = saved.Id, Name = saved.Name, NameKey = key, Enabled = saved.Enabled,
                TargetsJson = JsonSerializer.Serialize(saved.Targets)
            };
            if (creating) db.Insertable(row).ExecuteCommand();
            else if (db.Updateable(row).ExecuteCommand() == 0) throw new KeyNotFoundException("映射不存在。");
            health.RetainTargets(saved);
            return saved;
        }
    }

    public static ModelMapping NormalizeDraft(ModelMapping mapping)
    {
        ArgumentNullException.ThrowIfNull(mapping);
        var name = mapping.Name?.Trim() ?? "";
        if (!IsValidName(name))
            throw new ArgumentException("对外模型名须为 1–128 个英文字母、数字或 . _ - :，不能包含 /。");
        if (mapping.Targets is null || mapping.Targets.Count is < 1 or > 32)
            throw new ArgumentException("每个映射须包含 1–32 个目标。");
        var targets = mapping.Targets.Select(target =>
        {
            if (target is null || !ValidIdentifier(target.PluginKey, 128) || !ValidIdentifier(target.Platform, 128)
                || !ValidIdentifier(target.Model, 256) || target.RetryCount is < 0 or > 35)
                throw new ArgumentException("目标须填写插件、平台和模型；尝试次数须为 1–35（包含首次请求）或留空继承。");
            if (target.FailureThreshold < 0 || target.CooldownSeconds < 0)
                throw new ArgumentException("连续失败轮数和冷却秒数须为非负整数，任一为 0 表示不冷却。");
            return NormalizeLegacyCount(target with { PluginKey = target.PluginKey.Trim(), Platform = target.Platform.Trim(), Model = target.Model.Trim() });
        }).ToArray();
        if (targets.Select(target => (target.PluginKey.ToUpperInvariant(), target.Platform.ToUpperInvariant(), target.Model.ToUpperInvariant())).Distinct().Count() != targets.Length)
            throw new ArgumentException("同一个插件、平台和模型不能重复添加。");
        if (mapping.Enabled && !targets.Any(target => target.Enabled))
            throw new ArgumentException("启用的映射至少需要一个启用的目标。");
        if (!string.IsNullOrEmpty(mapping.Id) && !Guid.TryParseExact(mapping.Id, "N", out _))
            throw new ArgumentException("映射 ID 无效。");
        return mapping with { Name = name, Targets = targets };
    }

    /// <summary>删除指定映射，返回是否存在该映射。</summary>
    public bool Delete(string id)
    {
        using var db = database.CreateClient();
        var deleted = db.Deleteable<ModelMappingEntity>().Where(row => row.Id == id).ExecuteCommand() > 0;
        if (deleted) health.Remove(id);
        return deleted;
    }

    private static bool ValidIdentifier(string? value, int limit)
        => !string.IsNullOrWhiteSpace(value) && value.Length <= limit && !value.Any(char.IsControl);

    private static bool IsValidName(string? name)
        => name is { Length: >= 1 and <= 128 }
            && name.All(character => char.IsAsciiLetterOrDigit(character) || character is '.' or '_' or '-' or ':');

    private static ModelMapping Decode(ModelMappingEntity row)
        => new(row.Id, row.Name, row.Enabled, (JsonSerializer.Deserialize<ModelMappingTarget[]>(row.TargetsJson)
            ?? throw new InvalidOperationException($"Model mapping '{row.Name}' has invalid targets."))
            .Select(NormalizeLegacyCount).ToArray());

    // 旧配置的零次额外重试仍表示一次调用；正数直接作为总尝试次数。
    private static ModelMappingTarget NormalizeLegacyCount(ModelMappingTarget target)
        => target.RetryCount == 0 ? target with { RetryCount = 1 } : target;
}
