namespace PvPArenas;

/// <summary>Numbers from config.json. Arenas, balance and players are stored in the database.</summary>
public sealed record Settings
{
    public int PortalSeconds { get; init; } = 5;
    public int CombatSeconds { get; init; } = 5;
    public int KillCreditSeconds { get; init; } = 10;
    public int FfaRespawnSeconds { get; init; } = 2;
    /// <summary>Health restored to the killer in a free arena.</summary>
    public int HealOnKill { get; init; } = 600;

    public int ChallengeSeconds { get; init; } = 10;
    public int CountdownSeconds { get; init; } = 5;
    public int RoundSeconds { get; init; } = 120;
    public int PauseSeconds { get; init; } = 3;
    public int QueueBestOf { get; init; } = 3;
    /// <summary>Names or ids of buffs given at the start of every round.</summary>
    public string[] DuelBuffs { get; init; } = [];
    /// <summary>Commands blocked during a fight, because they would move the player away.</summary>
    public string[] BlockedInFight { get; init; } = ["tp", "home", "spawn", "warp", "tpa", "tpaccept", "back", "kit", "gear", "server", "hub", "logout", "login"];

    public int KillXp { get; init; } = 20;
    public int DuelWinXp { get; init; } = 60;
    public int DuelLossXp { get; init; } = 20;
    public int TournamentPlaceXp { get; init; } = 300;

    public int TournamentRegistrationMinutes { get; init; } = 10;
    public int TournamentMinPlayers { get; init; } = 4;
    public int TournamentNoShowSeconds { get; init; } = 60;
    public string TimeZone { get; init; } = "Europe/Moscow";

    /// <summary>Titles by the minimal rating, in ascending order. The first one belongs to everybody.</summary>
    public RatingTitle[] RatingTitles { get; init; } =
        [new(0, "Рекрут"), new(900, "Боец"), new(1100, "Дуэлянт"), new(1300, "Гладиатор"), new(1500, "Мастер"), new(1700, "Чемпион"), new(2000, "Легенда")];
    /// <summary>Titles by the minimal tournament rating. Players below the first one have no title.</summary>
    public RatingTitle[] TournamentTitles { get; init; } =
        [new(50, "Претендент"), new(150, "Турнирный боец"), new(300, "Финалист"), new(600, "Гроза турниров"), new(1000, "Король турниров")];

    internal string RatingTitle(int rating) => RatingTitles.LastOrDefault(title => rating >= title.From)?.Name ?? "";
    internal string TournamentTitle(int rating) => TournamentTitles.LastOrDefault(title => rating >= title.From)?.Name ?? "";

    internal static string? Validate(Settings settings)
    {
        int[] positive = [settings.PortalSeconds, settings.CombatSeconds, settings.KillCreditSeconds, settings.FfaRespawnSeconds,
            settings.ChallengeSeconds, settings.CountdownSeconds, settings.RoundSeconds, settings.PauseSeconds,
            settings.TournamentRegistrationMinutes, settings.TournamentNoShowSeconds];
        if (positive.Any(value => value is < 1 or > 3600)) return "Times must be between 1 and 3600.";
        if (settings.HealOnKill < 0 || settings.KillXp < 0 || settings.DuelWinXp < 0 || settings.DuelLossXp < 0 || settings.TournamentPlaceXp < 0)
            return "Health and experience cannot be negative.";
        if (!Rules.IsBestOf(settings.QueueBestOf)) return "QueueBestOf must be 1, 3, 5 or 7.";
        if (settings.TournamentMinPlayers < 2) return "A tournament needs at least two players.";
        if (!TimeZoneInfo.TryFindSystemTimeZoneById(settings.TimeZone, out _)) return $"Unknown time zone: {settings.TimeZone}";
        return Ascending(settings.RatingTitles) && Ascending(settings.TournamentTitles) ? null : "Titles must be ordered by rating.";
    }

    private static bool Ascending(RatingTitle[] titles) => titles.Zip(titles.Skip(1)).All(pair => pair.First.From < pair.Second.From);
}

public sealed record RatingTitle(int From, string Name);
