namespace PvPArenas;

/// <summary>Rating, experience and matchmaking formulas. No game state.</summary>
internal static class Rules
{
    public const int StartRating = 1000, NewcomerGames = 10, MaxRatedGap = 400;
    private const int K = 32;

    public static readonly string[] Ranks = ["Медь", "Серебро", "Золото", "Платина", "Адамантит", "Хлорофит", "Люминит"];

    public static bool IsBestOf(int value) => value is 1 or 3 or 5 or 7;

    /// <summary>Points gained by the winner and lost by the loser.</summary>
    /// <param name="playedToday">Rated duels already played by this pair today.</param>
    public static (int Gain, int Loss) RatingChange(int winner, int loser, int bestOf, int playedToday, bool winnerIsNew, bool loserIsNew)
    {
        double repeat = playedToday switch { 0 => 1, 1 => 0.5, 2 => 0.25, _ => 0 };
        if (repeat == 0) return (0, 0);
        double expected = 1 / (1 + Math.Pow(10, (loser - winner) / 400d));
        double format = bestOf switch { 1 => 0.75, 5 => 1.25, 7 => 1.5, _ => 1 };
        double points = Math.Clamp(Math.Round(K * (1 - expected)), 1, K - 1) * format * repeat;
        int change = Math.Max(1, (int)Math.Round(points, MidpointRounding.AwayFromZero));
        return (winnerIsNew ? change * 2 : change, Math.Min(loser, loserIsNew ? change * 2 : change));
    }

    /// <summary>Experience for a win over somebody already beaten this many times today.</summary>
    public static int Diminish(int xp, int alreadyToday) =>
        (int)Math.Ceiling(xp * (alreadyToday switch { 0 => 1, 1 => 0.75, 2 => 0.5, 3 => 0.25, _ => 0.1 }));

    /// <summary>Total experience required to reach a level. Each next level costs 10 more than the previous one.</summary>
    public static long XpFor(int level) => 100L * level + 5L * level * (level - 1);

    public static int LevelOf(long xp)
    {
        int level = (int)((Math.Sqrt(9025 + 20d * Math.Max(0, xp)) - 95) / 10);
        while (XpFor(level + 1) <= xp) level++;
        while (level > 0 && XpFor(level) > xp) level--;
        return level;
    }

    public static string RankOf(int level) => Ranks[Math.Min(level / 50, Ranks.Length - 1)];

    public static int SeasonReset(int rating) => StartRating + (rating - StartRating) / 2;

    /// <summary>The queue accepts opponents within 100 points and widens by 50 every 10 seconds.</summary>
    public static int SearchRange(TimeSpan waited) => (int)Math.Min(MaxRatedGap, 100 + 50 * Math.Floor(waited.TotalSeconds / 10));

    /// <summary>Closest pair whose gap both players already accept.</summary>
    public static (int First, int Second)? FindPair(IReadOnlyList<(int Rating, TimeSpan Waited)> queue)
    {
        (int, int)? best = null;
        int bestGap = int.MaxValue;
        for (int i = 0; i < queue.Count; i++)
            for (int j = i + 1; j < queue.Count; j++)
            {
                int gap = Math.Abs(queue[i].Rating - queue[j].Rating);
                if (gap >= bestGap || gap > Math.Min(SearchRange(queue[i].Waited), SearchRange(queue[j].Waited))) continue;
                (best, bestGap) = ((i, j), gap);
            }
        return best;
    }

    /// <summary>Tournament points depend on the place, the number of players and their average rating.</summary>
    public static int TournamentPoints(int place, int players, double averageRating)
    {
        int points = place switch { 1 => 100, 2 => 60, <= 4 => 35, <= 8 => 20, <= 16 => 10, _ => 5 };
        double size = Math.Clamp(Math.Log2(Math.Max(2, players)) / 3, 0.5, 2);
        return Math.Max(1, (int)Math.Round(points * size * Math.Clamp(averageRating / StartRating, 0.5, 2)));
    }
}
