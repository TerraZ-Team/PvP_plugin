namespace PvPArenas;

/// <summary>Permanent changes of one item or projectile. Null means the ordinary value.</summary>
public sealed record BalanceRule
{
    /// <summary>Percent of this weapon's or projectile's damage.</summary>
    public int? Damage { get; init; }
    /// <summary>Percent chance to deal double damage. Terraria itself adds no damage for critical hits on players.</summary>
    public int? Crit { get; init; }
    /// <summary>Percent of all damage dealt while this item is equipped.</summary>
    public int? Dealt { get; init; }
    /// <summary>Percent of all damage taken while this item is equipped.</summary>
    public int? Taken { get; init; }
    public int? Knockback { get; init; }
    public int? UseTime { get; init; }
    public int? ShootSpeed { get; init; }
    /// <summary>Size in percent.</summary>
    public int? Scale { get; init; }
    public bool Banned { get; init; }

    public bool HasItemStats => Knockback is not null || UseTime is not null || ShootSpeed is not null || Scale is not null;

    internal static readonly Dictionary<string, (string Title, int Min, int Max, Func<BalanceRule, int?> Get, Func<BalanceRule, int?, BalanceRule> Set)> Fields =
        new(StringComparer.OrdinalIgnoreCase)
        {
            ["damage"] = ("урон, %", 0, 1000, rule => rule.Damage, (rule, value) => rule with { Damage = value }),
            ["crit"] = ("шанс крита, %", 0, 100, rule => rule.Crit, (rule, value) => rule with { Crit = value }),
            ["dealt"] = ("наносимый урон в экипировке, %", 0, 1000, rule => rule.Dealt, (rule, value) => rule with { Dealt = value }),
            ["taken"] = ("получаемый урон в экипировке, %", 0, 1000, rule => rule.Taken, (rule, value) => rule with { Taken = value }),
            ["knockback"] = ("отбрасывание", 0, 100, rule => rule.Knockback, (rule, value) => rule with { Knockback = value }),
            ["usetime"] = ("время использования, кадры", 1, 3600, rule => rule.UseTime, (rule, value) => rule with { UseTime = value }),
            ["shootspeed"] = ("скорость снаряда", 0, 100, rule => rule.ShootSpeed, (rule, value) => rule with { ShootSpeed = value }),
            ["scale"] = ("размер, %", 25, 400, rule => rule.Scale, (rule, value) => rule with { Scale = value }),
            ["ban"] = ("запрет, 0 или 1", 0, 1, rule => rule.Banned ? 1 : null, (rule, value) => rule with { Banned = value == 1 })
        };

    internal string Describe() => string.Join(", ", Fields.Values.Where(field => field.Get(this) is not null)
        .Select(field => $"{field.Title}: {field.Get(this)}"));
}

internal static class BalanceMath
{
    public static string ItemKey(int id) => "item:" + id;
    public static string ProjectileKey(int id) => "projectile:" + id;

    /// <summary>Final damage and critical flag of a hit, or the key of the banned item or projectile that blocks it.</summary>
    /// <param name="roll">Random number from 0 to 1 for the critical hit.</param>
    public static (int Damage, bool Critical, string? Banned) Apply(int damage, bool critical, int item, int projectile,
        IReadOnlyList<int> attackerGear, IReadOnlyList<int> victimGear, Func<string, BalanceRule?> find, double roll)
    {
        string? banned = null;
        BalanceRule? Rule(string key)
        {
            var rule = find(key);
            if (rule is { Banned: true }) banned ??= key;
            return rule;
        }
        var weapon = item > 0 ? Rule(ItemKey(item)) : null;
        var shot = projectile > 0 ? Rule(ProjectileKey(projectile)) : null;
        double factor = Share(weapon?.Damage) * Share(shot?.Damage);
        foreach (int worn in attackerGear) factor *= Share(Rule(ItemKey(worn))?.Dealt);
        foreach (int worn in victimGear) factor *= Share(find(ItemKey(worn))?.Taken);
        if ((shot?.Crit ?? weapon?.Crit) is { } chance)
        {
            critical = roll * 100 < chance;
            if (critical) factor *= 2;
        }
        return ((int)Math.Clamp(Math.Round(damage * factor), 0, short.MaxValue), critical, banned);
    }

    private static double Share(int? percent) => (percent ?? 100) / 100d;
}
