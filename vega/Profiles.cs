using System.Collections.Concurrent;
using Vega.Contracts.Messaging;

namespace PvPArenas;

public sealed partial class ArenasPlugin
{
    private const int MaxTagLength = 64;
    private static readonly string[] RankColors = ["C87941", "C8D2DC", "FFD24A", "8FE3E8", "E0486A", "6FD15A", "7CF7FF"];

    internal static readonly Dictionary<string, string> TagNames = new(StringComparer.OrdinalIgnoreCase)
    {
        ["rank"] = "ранг", ["level"] = "уровень", ["rating"] = "рейтинговое звание",
        ["tournament"] = "турнирное звание", ["winner"] = "число выигранных турниров"
    };
    private static readonly string[] DefaultTags = ["rank", "level", "rating"];

    // Chat is formatted outside the game thread.
    private readonly ConcurrentDictionary<Guid, string> tags = new();

    private Profile? ProfileOf(Session session) => session.Account == 0 ? null : ProfileOf(session.Account);

    private Profile? ProfileOf(int account)
    {
        if (profiles[account.ToString()] is not { } profile) return null;
        var today = DateOnly.FromDateTime(LocalNow());
        return profile.Day == today ? profile : profile with { Day = today, Duels = [], Victims = [] };
    }

    private DateTime LocalNow() => TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, TimeZoneInfo.FindSystemTimeZoneById(Config.TimeZone));

    private static Dictionary<int, int> Count(Dictionary<int, int> counts, int account) =>
        new(counts) { [account] = counts.GetValueOrDefault(account) + 1 };

    private void Save(Session session, Profile profile)
    {
        int before = profiles[session.Account.ToString()]?.Level ?? profile.Level;
        profiles.Set(session.Account.ToString(), profile);
        UpdateTags(session, profile);
        if (profile.Level <= before) return;
        session.Player.SendMessage($"Новый уровень: {profile.Level}!", MessageSeverity.Success);
        if (Rules.RankOf(profile.Level) != Rules.RankOf(before)) Broadcast($"{session.Player.Name} получил ранг «{Rules.RankOf(profile.Level)}»!");
    }

    private void UpdateAccount(Session session)
    {
        var account = session.Player.Account;
        int id = account?.Id.Value ?? 0;
        if (id == session.Account && (id == 0 || tags.ContainsKey(session.Id))) return;
        session.Account = id;
        if (account is null) { tags.TryRemove(session.Id, out _); return; }
        var profile = ProfileOf(id) ?? new Profile { Name = account.Name };
        Save(session, profile with { Name = account.Name });
    }

    private void UpdateTags(Session session, Profile profile) =>
        tags[session.Id] = FormatTags((profile.Tags ?? DefaultTags).Select(tag => Tag(tag, profile)));

    private (string Text, string Color) Tag(string name, Profile profile)
    {
        int level = profile.Level;
        string rankColor = RankColors[Math.Min(level / 50, RankColors.Length - 1)];
        return name switch
        {
            "rank" => (Rules.RankOf(level), rankColor),
            "level" => (level.ToString(), rankColor),
            "rating" => (Config.RatingTitle(profile.Rating), "FFB347"),
            "tournament" => (Config.TournamentTitle(profile.TournamentRating), "B98CFF"),
            "winner" when profile.TournamentWins > 0 => ($"{profile.TournamentWins}x winner", "FF5C8A"),
            _ => ("", "")
        };
    }

    /// <summary>Vega limits a prefix to 64 characters, so colors are dropped before any of the chosen tags.</summary>
    internal static string FormatTags(IEnumerable<(string Text, string Color)> tags)
    {
        var shown = tags.Where(tag => tag.Text.Length > 0).ToList();
        for (int colored = shown.Count; colored >= 0; colored--)
        {
            string text = string.Concat(shown.Select((tag, i) => i < colored ? $"[c/{tag.Color}:{tag.Text}] " : $"({tag.Text}) "));
            if (text.Length <= MaxTagLength) return text;
        }
        return FormatTags(shown.Take(shown.Count - 1));
    }

    private ChatPresentationDecision PresentChat(ChatPresentationContext chat)
    {
        if (chat.Sender.SessionId is not { } id || !tags.TryGetValue(id.Value, out string? own) || own.Length == 0) return default;
        // Keep the group prefix, for example of an administrator, whenever both fit.
        string prefix = chat.Presentation.Prefix + own;
        return new(30, Prefix: prefix.Length <= MaxTagLength ? prefix : own);
    }

    private string Describe(Profile profile) =>
        $"{profile.Name}: уровень {profile.Level} ({Rules.RankOf(profile.Level)}), опыт {profile.Xp}, до следующего {Rules.XpFor(profile.Level + 1) - profile.Xp}\n" +
        $"Рейтинг {profile.Rating} ({Config.RatingTitle(profile.Rating)}), лучший {profile.BestRating}, дуэли {profile.Wins}:{profile.Losses}, арена {profile.Kills}:{profile.Deaths}\n" +
        $"Турнирный рейтинг {profile.TournamentRating}{(Config.TournamentTitle(profile.TournamentRating) is { Length: > 0 } title ? $" ({title})" : "")}, выиграно турниров {profile.TournamentWins}";

    private IEnumerable<(string Name, long Value)> Top(string kind) => profiles.All.Select(item => item.Value).Select(profile => (profile.Name, Value: kind switch
    {
        "rating" => profile.RatedGames > 0 ? profile.Rating : 0,
        "level" => profile.Level,
        "tournament" => profile.TournamentRating,
        "kills" => profile.Kills,
        _ => (long)profile.Wins
    })).Where(item => item.Value > 0).OrderByDescending(item => item.Value).ThenBy(item => item.Name);

    /// <summary>Saves the final tables, halves the distance to 1000 and clears tournament points. Levels stay.</summary>
    private int StartSeason()
    {
        var state = State;
        string[] Best(string kind) => [.. Top(kind).Take(10).Select(item => $"{item.Name}: {item.Value}")];
        seasons.Set(state.Season.ToString("D4"), new(state.Season, state.SeasonStarted, DateTime.UtcNow, Best("rating"), Best("tournament")));
        foreach (var (key, profile) in profiles.All)
        {
            int rating = Rules.SeasonReset(profile.Rating);
            profiles.Set(key, profile with { Rating = rating, BestRating = rating, RatedGames = 0, TournamentRating = 0 });
        }
        worldState.Set("state", state with { Season = state.Season + 1, SeasonStarted = DateTime.UtcNow });
        foreach (var session in sessions.Values) if (ProfileOf(session) is { } profile) UpdateTags(session, profile);
        return state.Season + 1;
    }
}
