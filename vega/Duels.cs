using Vega.Contracts.Messaging;
using Vega.Contracts.Players;

namespace PvPArenas;

internal enum DuelKind { Challenge, Queue, Tournament }

internal sealed record DuelRequest(Session First, Session Second, int BestOf, DuelKind Kind, bool Rated, Tournament? Tournament = null, int Node = 0)
{
    public DateTime Since { get; } = DateTime.UtcNow;
}

internal sealed class Duel(DuelRequest request, Arena arena, Match match)
{
    public DuelRequest Request => request;
    public Arena Arena => arena;
    public Match Match => match;
    public readonly Session[] Sides = [request.First, request.Second];
    /// <summary>Since when a side cannot fight: dead or with banned equipment.</summary>
    public readonly DateTime?[] StuckSince = [null, null];
    public DateTime NextHud;

    public int SideOf(Session session) => session == Sides[0] ? 0 : 1;
    public PlayerPosition Spawn(int side) => (side == 0 ? arena.SpawnA : arena.SpawnB)!.Value;
}

public sealed partial class ArenasPlugin
{
    private const float SpawnTolerance = 4 * 16;
    private static readonly TimeSpan StuckLimit = TimeSpan.FromSeconds(15), PendingLimit = TimeSpan.FromMinutes(5);

    private readonly List<Duel> duels = [];
    private readonly List<DuelRequest> pending = [];
    private readonly List<(Session Session, DateTime Since)> queue = [];
    private readonly Dictionary<Guid, (Session From, int BestOf, DateTime Until)> challenges = [];

    private static bool IsReady(Arena arena) => arena is { Kind: ArenaKind.Duel, Disabled: false, SpawnA: not null, SpawnB: not null };

    private Arena? FreeDuelArena()
    {
        var free = arenas.All.Select(item => item.Value).Where(arena => IsReady(arena) && regions.ContainsKey(arena.Region) &&
            duels.All(duel => duel.Arena.Name != arena.Name)).ToArray();
        return free.Length == 0 ? null : free[Random.Shared.Next(free.Length)];
    }

    /// <summary>Explains why the player cannot start another duel, or returns null.</summary>
    private string? WhyBusy(Session session) =>
        session.Account == 0 ? "нужно войти в аккаунт"
        : session.Duel is not null || pending.Any(item => item.First == session || item.Second == session) ? "уже идёт или ждёт арену другая дуэль, выйти: /d leave"
        : tournament is { Bracket: not null } running && running.IsAlive(session.Account) ? "идёт турнир"
        : null;

    private string? Challenge(Session from, Session to, int bestOf)
    {
        if (from == to) return "Нельзя вызвать самого себя.";
        if (WhyBusy(from) is { } own) return $"Дуэль невозможна: {own}.";
        if (WhyBusy(to) is { } other) return $"{to.Player.Name} сейчас не может драться: {other}.";
        if (!arenas.All.Any(item => IsReady(item.Value))) return "Пока нет ни одной настроенной арены для дуэлей.";
        if (challenges.ContainsKey(to.Id)) return $"{to.Player.Name} ещё не ответил на другой вызов.";
        challenges[to.Id] = (from, bestOf, DateTime.UtcNow.AddSeconds(Config.ChallengeSeconds));
        string rated = GapAllowsRating(from, to) ? "рейтинговую" : "нерейтинговую";
        to.Player.SendMessage($"{from.Player.Name} ({ProfileOf(from)!.Rating}) вызывает тебя на {rated} дуэль bo{bestOf}. " +
            $"Принять: /d +   Отказаться: /d -   Время: {Config.ChallengeSeconds} с", MessageSeverity.Warning);
        return null;
    }

    private string Answer(Session to, bool accepted)
    {
        if (!challenges.Remove(to.Id, out var challenge) || DateTime.UtcNow > challenge.Until || !sessions.ContainsKey(challenge.From.Id))
            return "Тебя никто не вызывал, или время вышло.";
        if (!accepted)
        {
            challenge.From.Player.SendMessage($"{to.Player.Name} отказался от дуэли.", MessageSeverity.Warning);
            return "Вызов отклонён.";
        }
        if ((WhyBusy(challenge.From) ?? WhyBusy(to)) is { } reason) return $"Дуэль невозможна: {reason}.";
        AddDuel(new(challenge.From, to, challenge.BestOf, DuelKind.Challenge, GapAllowsRating(challenge.From, to)));
        challenge.From.Player.SendMessage($"{to.Player.Name} принял вызов.", MessageSeverity.Success);
        return FreeDuelArena() is null ? "Вызов принят. Все арены заняты, дуэль начнётся, как только одна освободится." : "Вызов принят.";
    }

    private bool GapAllowsRating(Session first, Session second) =>
        Math.Abs((ProfileOf(first)?.Rating ?? 0) - (ProfileOf(second)?.Rating ?? 0)) <= Rules.MaxRatedGap;

    private void ExpireChallenges()
    {
        foreach (var (id, challenge) in challenges.ToArray())
        {
            bool gone = !sessions.TryGetValue(id, out var target);
            if (!gone && now <= challenge.Until && sessions.ContainsKey(challenge.From.Id)) continue;
            challenges.Remove(id);
            challenge.From.Player.SendMessage(gone ? "Соперник вышел с сервера." : $"{target!.Player.Name} не ответил на вызов.", MessageSeverity.Warning);
        }
    }

    /// <summary>Returns the reason when the player cannot join.</summary>
    private string? JoinQueue(Session session)
    {
        if (queue.Any(item => item.Session == session)) return "Ты уже в очереди.";
        if (WhyBusy(session) is { } reason) return $"В очередь нельзя: {reason}.";
        queue.Add((session, DateTime.UtcNow));
        return null;
    }

    private bool LeaveQueue(Session session) => queue.RemoveAll(item => item.Session == session) > 0;

    private void MatchQueue()
    {
        queue.RemoveAll(item => !sessions.ContainsKey(item.Session.Id) || WhyBusy(item.Session) is not null);
        // A duel that still waits here has a player busy in a free arena, not a lack of arenas.
        while (FreeDuelArena() is not null &&
            Rules.FindPair([.. queue.Select(item => (ProfileOf(item.Session)!.Rating, now - item.Since))]) is { } pair)
        {
            var (first, second) = (queue[pair.First].Session, queue[pair.Second].Session);
            AddDuel(new(first, second, Config.QueueBestOf, DuelKind.Queue, true));
            StartPendingDuels();
        }
    }

    private void AddDuel(DuelRequest request)
    {
        LeaveQueue(request.First);
        LeaveQueue(request.Second);
        // The tournament does not wait behind ordinary duels.
        if (request.Kind == DuelKind.Tournament) pending.Insert(0, request); else pending.Add(request);
    }

    private void StartPendingDuels()
    {
        foreach (var request in pending.ToArray())
        {
            if (request.Kind != DuelKind.Tournament && now - request.Since > PendingLimit)
            {
                CancelPending(request.First, "слишком долгое ожидание");
                continue;
            }
            if (FreeDuelArena() is not { } arena) return;
            // A duel is not a way out of a fight in a free arena.
            if (new[] { request.First, request.Second }.Any(session => session.Player.IsDead || session.Pending.Count > 0 ||
                request.Kind != DuelKind.Tournament && session.Arena is not null && now < session.CombatUntil)) continue;
            pending.Remove(request);
            StartDuel(request, arena);
        }
    }

    private bool CancelPending(Session session, string reason)
    {
        foreach (var request in pending.Where(item => item.First == session || item.Second == session).ToArray())
        {
            pending.Remove(request);
            if (request.Kind == DuelKind.Tournament) { ReturnToBracket(request); continue; }
            foreach (var side in new[] { request.First, request.Second })
                if (sessions.ContainsKey(side.Id)) side.Player.SendMessage($"Дуэль отменена: {reason}.", MessageSeverity.Warning);
            return true;
        }
        return false;
    }

    private void StartDuel(DuelRequest request, Arena arena)
    {
        var duel = new Duel(request, arena, new(request.BestOf, TimeSpan.FromSeconds(Config.CountdownSeconds),
            TimeSpan.FromSeconds(Config.RoundSeconds), TimeSpan.FromSeconds(Config.PauseSeconds)));
        duels.Add(duel);
        foreach (var session in duel.Sides)
        {
            (session.Duel, session.Arena, session.Portal, session.WantPvp, session.ReturnTo) = (duel, null, null, false, null);
            session.CombatUntil = default;
            challenges.Remove(session.Id);
        }
        for (int side = 0; side < 2; side++)
        {
            var opponent = duel.Sides[1 - side];
            duel.Sides[side].Player.SendMessage($"Дуэль с {opponent.Player.Name} ({ProfileOf(opponent)?.Rating}), bo{request.BestOf}, " +
                (request.Kind == DuelKind.Tournament ? "турнир." : request.Rated ? "рейтинговая." : "без рейтинга."), MessageSeverity.Info);
        }
        BeginRound(duel);
    }

    private void BeginRound(Duel duel)
    {
        duel.Match.Prepare(now);
        for (int side = 0; side < 2; side++)
        {
            var session = duel.Sides[side];
            (session.Counted, session.WantPvp) = (0, false);
            if (!session.Player.IsDead) _ = session.Player.TeleportAsync(duel.Spawn(side));
        }
    }

    private void StepDuel(Duel duel)
    {
        for (int side = 0; side < 2; side++)
        {
            var session = duel.Sides[side];
            var player = session.Player;
            var phase = duel.Match.Phase;
            bool stuck = player.IsDead && phase != Phase.Fight || phase == Phase.Fight && !player.IsDead && !player.IsHostile;
            duel.StuckSince[side] = stuck ? duel.StuckSince[side] ?? now : null;
            if (now - duel.StuckSince[side] > StuckLimit)
            {
                Broadcast($"{player.Name} не может продолжать дуэль.");
                Advance(duel, duel.Match.Forfeit(side));
                return;
            }
            if (player.IsDead)
            {
                if (now >= session.RespawnAt)
                {
                    session.RespawnAt = now.AddSeconds(2);
                    _ = player.RespawnAsync();
                }
                if (phase == Phase.Countdown) duel.Match.Prepare(now);
                continue;
            }
            if (phase == Phase.Countdown)
            {
                Countdown(session, duel.Match.Deadline);
                if (Distance(player.Position, duel.Spawn(side)) > SpawnTolerance) _ = player.TeleportAsync(duel.Spawn(side));
            }
            else if (!Inside(player, duel.Arena.Region)) _ = player.TeleportAsync(duel.Spawn(side));
        }
        if (now >= duel.NextHud)
        {
            duel.NextHud = now.AddSeconds(1);
            ShowScore(duel);
        }
        Advance(duel, duel.Match.Tick(now, Life(duel.Sides[0]), Life(duel.Sides[1])));
    }

    private static double Life(Session session) => session.Player.IsDead ? 0 : (double)session.Player.Life / Math.Max(1, session.Player.MaxLife);

    private static float Distance(PlayerPosition from, PlayerPosition to) => MathF.Max(MathF.Abs(from.X - to.X), MathF.Abs(from.Y - to.Y));

    private void Advance(Duel duel, Step step)
    {
        switch (step)
        {
            case Step.Fight:
                foreach (var session in duel.Sides)
                {
                    session.WantPvp = true;
                    session.PvpRetryAt = default;
                    _ = session.Player.HealAsync();
                    foreach (string buff in Config.DuelBuffs) _ = session.Player.BuffAsync(buff, Config.RoundSeconds);
                    session.Player.ShowCombatText("БОЙ!", session.Player, new(255, 90, 90));
                }
                break;
            case Step.RoundOver:
                // Turning PvP off also removes the projectiles of both players.
                foreach (var session in duel.Sides) session.WantPvp = false;
                string round = duel.Match.RoundWinner is { } winner ? $"Раунд за {duel.Sides[winner].Player.Name}." : "Время вышло, ничья. Раунд будет переигран.";
                foreach (var session in duel.Sides)
                    session.Player.SendMessage($"{round} Счёт {duel.Match.Score(0)}:{duel.Match.Score(1)}.", MessageSeverity.Info);
                break;
            case Step.NextRound: BeginRound(duel); break;
            case Step.Finished: Finish(duel); break;
        }
    }

    private void ShowScore(Duel duel)
    {
        int left = Math.Max(0, (int)(duel.Match.Deadline - now).TotalSeconds);
        string stage = duel.Match.Phase == Phase.Fight ? $"Осталось {left} с" : "Подготовка";
        string text = $"Раунд {duel.Match.Round}, bo{duel.Match.BestOf}\n{duel.Sides[0].Player.Name} {duel.Match.Score(0)}:{duel.Match.Score(1)} {duel.Sides[1].Player.Name}\n{stage}";
        foreach (var session in duel.Sides) _ = session.Player.SetStatusTextAsync(text);
    }

    private void Finish(Duel duel)
    {
        duels.Remove(duel);
        int side = duel.Match.Winner!.Value;
        Session winner = duel.Sides[side], loser = duel.Sides[1 - side];
        foreach (var session in duel.Sides)
        {
            (session.Duel, session.WantPvp, session.LastAttacker, session.ReturnTo) = (null, false, default, State.Lobby);
            session.CombatUntil = default;
            _ = session.Player.SetStatusTextAsync("");
        }

        string text = $"{winner.Player.Name} победил {loser.Player.Name} {duel.Match.Score(side)}:{duel.Match.Score(1 - side)}";
        if (duel.Match.Forfeited) text += " (соперник не продолжил)";
        if (ProfileOf(winner) is { } first && ProfileOf(loser) is { } second)
        {
            int beaten = first.Victims.GetValueOrDefault(loser.Account);
            // A duel abandoned before the first point gives nothing, otherwise it would be a free source of experience.
            bool played = duel.Match.Score(0) + duel.Match.Score(1) > 0;
            int winXp = played ? Rules.Diminish(Config.DuelWinXp * duel.Match.Needed / 2, beaten) : 0;
            int lossXp = played && !duel.Match.Forfeited ? Rules.Diminish(Config.DuelLossXp * duel.Match.Needed / 2, beaten) : 0;
            var next = first with { Wins = first.Wins + 1, Xp = first.Xp + winXp, Victims = Count(first.Victims, loser.Account) };
            var other = second with { Losses = second.Losses + 1, Xp = second.Xp + lossXp };
            if (duel.Request.Rated)
            {
                var (gain, loss) = Rules.RatingChange(first.Rating, second.Rating, duel.Match.BestOf, first.Duels.GetValueOrDefault(loser.Account),
                    first.RatedGames < Rules.NewcomerGames, second.RatedGames < Rules.NewcomerGames);
                next = next with { Rating = first.Rating + gain, BestRating = Math.Max(first.BestRating, first.Rating + gain),
                    RatedGames = first.RatedGames + 1, Duels = Count(first.Duels, loser.Account) };
                other = other with { Rating = second.Rating - loss, RatedGames = second.RatedGames + 1, Duels = Count(second.Duels, winner.Account) };
                text += $". Рейтинг: {next.Rating} (+{gain}) и {other.Rating} (-{loss})";
                if (gain == 0) winner.Player.SendMessage("Рейтинг не изменился: с этим соперником сегодня уже было три дуэли.", MessageSeverity.Info);
            }
            Save(winner, next);
            Save(loser, other);
            if (winXp > 0) winner.Player.SendMessage($"+{winXp} опыта.", MessageSeverity.Success);
            if (lossXp > 0) loser.Player.SendMessage($"+{lossXp} опыта.", MessageSeverity.Info);
        }
        Broadcast(text + ".");
        if (duel.Request.Kind == DuelKind.Tournament) ReportTournament(duel.Request, winner.Account);
    }
}
