using PvPArenas;

void Check(bool ok, string what) { if (!ok) throw new Exception("FAILED: " + what); }
void Equal<T>(T actual, T expected, string what) => Check(EqualityComparer<T>.Default.Equals(actual, expected), $"{what}: {actual}, expected {expected}");

// The table agreed with the owner: gap, favourite wins, underdog wins.
foreach (var (gap, favourite, underdog) in new[] { (0, 16, 16), (50, 14, 18), (100, 12, 20), (200, 8, 24), (300, 5, 27), (400, 3, 29), (500, 2, 30), (800, 1, 31) })
{
    Equal(Rules.RatingChange(1500 + gap, 1500, 3, 0, false, false), (favourite, favourite), $"favourite +{gap}");
    Equal(Rules.RatingChange(1500, 1500 + gap, 3, 0, false, false), (underdog, underdog), $"underdog -{gap}");
}
Equal(Rules.RatingChange(1000, 1000, 1, 0, false, false), (12, 12), "bo1");
Equal(Rules.RatingChange(1000, 1000, 5, 0, false, false), (20, 20), "bo5");
Equal(Rules.RatingChange(1000, 1000, 7, 0, false, false), (24, 24), "bo7");
Equal(Rules.RatingChange(1000, 1000, 3, 0, true, false), (32, 16), "new winner");
Equal(Rules.RatingChange(1000, 1000, 3, 0, false, true), (16, 32), "new loser");
Equal(Rules.RatingChange(1000, 1000, 3, 1, false, false).Gain, 8, "second duel today");
Equal(Rules.RatingChange(1000, 1000, 3, 2, false, false).Gain, 4, "third duel today");
Equal(Rules.RatingChange(1000, 1000, 3, 3, false, false), (0, 0), "fourth duel today");
Equal(Rules.RatingChange(5, 5, 3, 0, false, false).Loss, 5, "rating never becomes negative");

// Levels.
Equal(Rules.LevelOf(0), 0, "start level");
for (int level = 1; level <= 400; level++)
{
    Equal(Rules.LevelOf(Rules.XpFor(level)), level, "level border");
    Equal(Rules.LevelOf(Rules.XpFor(level) - 1), level - 1, "just below the border");
}
Equal(Rules.XpFor(2) - Rules.XpFor(1), 110L, "second level cost");
Equal((Rules.RankOf(49), Rules.RankOf(50), Rules.RankOf(199), Rules.RankOf(9999)), ("Медь", "Серебро", "Платина", "Люминит"), "ranks");

// Queue.
TimeSpan Seconds(int value) => TimeSpan.FromSeconds(value);
Equal((Rules.SearchRange(Seconds(9)), Rules.SearchRange(Seconds(10)), Rules.SearchRange(Seconds(999))), (100, 150, 400), "search range");
Equal(Rules.FindPair([(1000, Seconds(0)), (1090, Seconds(0)), (1100, Seconds(0))]), (1, 2), "closest pair");
Equal(Rules.FindPair([(1000, Seconds(60)), (1200, Seconds(0))]), null, "both must accept the gap");
Equal(Rules.FindPair([(1000, Seconds(20)), (1200, Seconds(20))]), (0, 1), "wider range");

// Duel flow.
var now = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
Match NewMatch(int bestOf)
{
    var match = new Match(bestOf, Seconds(5), Seconds(120), Seconds(3));
    match.Prepare(now);
    return match;
}
var duel = NewMatch(3);
Equal(duel.Death(0, now), Step.None, "death in the countdown does not count");
Equal(duel.Tick(now.AddSeconds(4), 1, 1), Step.None, "countdown");
Equal(duel.Tick(now.AddSeconds(5), 1, 1), Step.Fight, "fight");
Equal(duel.Death(0, now.AddSeconds(6)), Step.RoundOver, "first point");
Equal(duel.Death(1, now.AddSeconds(6)), Step.None, "second death of the same round");
Equal((duel.Score(0), duel.Score(1)), (0, 1), "score");
Equal(duel.Tick(now.AddSeconds(9), 1, 1), Step.NextRound, "next round");
Equal(duel.Tick(now.AddSeconds(14), 1, 1), Step.Fight, "second fight");
Equal(duel.Tick(now.AddSeconds(134), 0.5, 0.5), Step.RoundOver, "draw");
Equal((duel.RoundWinner, duel.Round), (null, 2), "a draw is replayed");
duel.Tick(now.AddSeconds(137), 1, 1);
Equal(duel.Round, 2, "round number after a draw");
duel.Tick(now.AddSeconds(142), 1, 1);
Equal(duel.Tick(now.AddSeconds(262), 0.4, 0.5), Step.Finished, "time out goes to the healthier player");
Equal((duel.Winner, duel.Forfeited), (1, false), "winner");
Equal(duel.Forfeit(1), Step.None, "a finished duel cannot change");
var idle = new Match(1, Seconds(5), Seconds(120), Seconds(3), () => 1);
idle.Prepare(now);
var time = now;
int replays = 0;
while (idle.Phase != Phase.Finished)
    if (idle.Tick(time = idle.Deadline, 1, 1) == Step.RoundOver) replays++;
Equal((replays, idle.Winner), (2, 1), "the third draw is decided by lot");
var left = NewMatch(7);
Equal((left.Forfeit(0), left.Winner, left.Forfeited, left.Needed), (Step.Finished, 1, true, 4), "forfeit");

// Brackets: play every size with the stronger seed winning.
for (int players = 2; players <= 33; players++)
{
    var bracket = new Bracket([.. Enumerable.Range(1, players)]);
    int matches = 0;
    while (bracket.Ready().Select(item => ((int, int, int)?)item).FirstOrDefault() is var (node, first, second))
    {
        bracket.Report(node, Math.Min(first, second));
        matches++;
    }
    Equal((bracket.Finished, bracket.Champion, matches), (true, 1, players - 1), $"bracket of {players}");
    Equal((bracket.Places.Count, bracket.Places[1], bracket.Places[2]), (players, 1, 2), $"places of {players}");
}
var absent = new Bracket([1, 2, 3, 4]);
var ready = absent.Ready().ToArray();
Equal(ready.Length, 2, "semifinals");
Equal((Bracket.StageOf(1), Bracket.StageOf(2), Bracket.StageOf(3), Bracket.StageOf(5)), (1, 2, 2, 4), "stages");
absent.Report(ready[0].Node, null);
absent.Report(ready[1].Node, ready[1].First);
Equal(absent.Champion, ready[1].First, "nobody came to the other semifinal");
Equal(absent.Places[ready[0].First], 4, "place of an absent player");
Check(Rules.TournamentPoints(1, 8, 1000) == 100 && Rules.TournamentPoints(1, 32, 1000) > 100 &&
    Rules.TournamentPoints(1, 8, 1400) > Rules.TournamentPoints(1, 8, 1000), "tournament points");

// Balance.
var balance = new Dictionary<string, BalanceRule>
{
    ["item:1"] = new() { Damage = 80 }, ["item:2"] = new() { Crit = 25 }, ["item:3"] = new() { Dealt = 150 },
    ["item:4"] = new() { Taken = 50 }, ["item:5"] = new() { Banned = true }, ["projectile:1"] = new() { Damage = 50 }
};
(int, bool, string?) Hit(int item, int projectile = 0, int[]? attacker = null, int[]? victim = null, double roll = 0.5) =>
    BalanceMath.Apply(100, false, item, projectile, attacker ?? [], victim ?? [], balance.GetValueOrDefault, roll);
Equal(Hit(9), (100, false, null), "ordinary item");
Equal(Hit(1), (80, false, null), "damage");
Equal(Hit(1, 1), (40, false, null), "projectile of a changed weapon");
Equal(Hit(2, roll: 0.24), (200, true, null), "critical hit");
Equal(Hit(2, roll: 0.25), (100, false, null), "no critical hit");
Equal(Hit(1, attacker: [3], victim: [4]), (60, false, null), "equipment");
Equal(Hit(9, attacker: [5]).Item3, "item:5", "banned equipment");
Equal(Hit(9, victim: [5]).Item3, null, "banned equipment of the victim");

// Tags.
Equal(ChatTags.Format([("Медь", "C87941"), ("", ""), ("5", "C87941")]), "[c/C87941:Медь] [c/C87941:5] ", "colored tags");
string all = ChatTags.Format([("Адамантит", "E0486A"), ("210", "E0486A"), ("Гладиатор", "FFB347"), ("Король турниров", "B98CFF"), ("12x winner", "FF5C8A")]);
Check(all.Length <= 64 && all.Contains("Король турниров") && all.Contains("12x winner"), "every chosen tag is kept: " + all);

// Settings.
Equal(Settings.Validate(new()), null, "default settings");
Check(Settings.Validate(new() { QueueBestOf = 2 }) is not null && Settings.Validate(new() { TimeZone = "Mars" }) is not null, "wrong settings");

Console.WriteLine("All tests passed.");
