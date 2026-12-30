using System.Globalization;
using Vega.Contracts.Messaging;

namespace PvPArenas;

internal sealed class Tournament(int bestOf, DateTime registrationUntil)
{
    public int BestOf => bestOf;
    public int FinalBestOf => Math.Min(7, bestOf + 2);
    public DateTime RegistrationUntil => registrationUntil;
    public bool Reminded;
    /// <summary>Names by account.</summary>
    public readonly Dictionary<int, string> Players = [];
    public Bracket? Bracket;
    public double AverageRating;
    /// <summary>Since when a match has been waiting for its players.</summary>
    public readonly Dictionary<int, DateTime> Waiting = [];
    public readonly HashSet<int> Playing = [];

    public bool IsAlive(int account) => Players.ContainsKey(account) && Bracket?.Places.ContainsKey(account) == false;

    public string StageName(int node) => PvPArenas.Bracket.StageOf(node) switch { 1 => "Финал", 2 => "Полуфинал", 4 => "Четвертьфинал", var stage => $"1/{stage} финала" };
}

/// <remarks>A running tournament lives in memory: a server restart cancels it.</remarks>
public sealed partial class ArenasPlugin
{
    private static readonly ChatColor TournamentColor = new(185, 140, 255);
    private Tournament? tournament;
    private string? lastScheduled;

    private void OpenTournament(int bestOf, int minutes)
    {
        tournament = new(bestOf, DateTime.UtcNow.AddMinutes(minutes));
        Broadcast($"Открыта регистрация на турнир bo{bestOf}, финал bo{tournament.FinalBestOf}! Записаться: /tour join. Начало через {minutes} мин.", TournamentColor);
    }

    private void TickTournament()
    {
        var local = LocalNow();
        string minute = local.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
        if (minute != lastScheduled && State.Schedule.FirstOrDefault(item => item.Time == minute[11..] && (item.Day ?? local.DayOfWeek) == local.DayOfWeek) is { } scheduled)
        {
            lastScheduled = minute;
            if (tournament is null) OpenTournament(scheduled.BestOf, Config.TournamentRegistrationMinutes);
        }

        if (tournament is not { } current) return;
        if (current.Bracket is { } bracket) { StepBracket(current, bracket); return; }
        if (now >= current.RegistrationUntil) { StartTournament(current); return; }
        if (current.Reminded || current.RegistrationUntil - now > TimeSpan.FromMinutes(1)) return;
        current.Reminded = true;
        Broadcast($"Турнир начнётся через минуту. Записались: {current.Players.Count}. Участвовать: /tour join", TournamentColor);
    }

    private void StartTournament(Tournament current)
    {
        // Somebody who left before the start does not take a place in the bracket.
        foreach (int account in current.Players.Keys.Where(account => FindSession(account) is null).ToArray()) current.Players.Remove(account);
        if (current.Players.Count < Config.TournamentMinPlayers)
        {
            tournament = null;
            Broadcast($"Турнир отменён: нужно {Config.TournamentMinPlayers} игроков, пришло {current.Players.Count}.", TournamentColor);
            return;
        }
        var seeded = current.Players.Keys.OrderByDescending(account => ProfileOf(account)?.Rating ?? 0).ToArray();
        current.AverageRating = seeded.Average(account => ProfileOf(account)?.Rating ?? Rules.StartRating);
        current.Bracket = new(seeded);
        foreach (int account in seeded) if (FindSession(account) is { } session) LeaveQueue(session);
        Broadcast($"Турнир начался! Участников: {seeded.Length}. Сетка: /tour", TournamentColor);
    }

    private void StepBracket(Tournament current, Bracket bracket)
    {
        foreach (var (node, first, second) in bracket.Ready().ToArray())
        {
            if (current.Playing.Contains(node)) continue;
            Session? left = FindSession(first), right = FindSession(second);
            if (current.Waiting.TryAdd(node, now))
                Broadcast($"{current.StageName(node)}: {current.Players[first]} против {current.Players[second]}.", TournamentColor);
            if (left is not null && right is not null)
            {
                current.Waiting[node] = now;
                if (InDuel(left) || InDuel(right)) continue;
                current.Playing.Add(node);
                AddDuel(new(left, right, node == 1 ? current.FinalBestOf : current.BestOf, DuelKind.Tournament, false, current, node));
            }
            else if (now - current.Waiting[node] >= TimeSpan.FromSeconds(Config.TournamentNoShowSeconds))
            {
                int? winner = left is not null ? first : right is not null ? second : null;
                Broadcast(winner is { } present ? $"{current.Players[present]} проходит дальше: соперник не пришёл." : "Оба соперника не пришли.", TournamentColor);
                bracket.Report(node, winner);
            }
        }
        if (bracket.Finished) FinishTournament(current, bracket);
    }

    private bool InDuel(Session session) => session.Duel is not null || pending.Any(item => item.First == session || item.Second == session);

    private Session? FindSession(int account) => sessions.Values.FirstOrDefault(session => session.Account == account);

    private void ReportTournament(DuelRequest request, int winner)
    {
        // The tournament could have been cancelled and replaced during the duel.
        if (tournament is { Bracket: { } bracket } current && current == request.Tournament && current.Playing.Remove(request.Node)) bracket.Report(request.Node, winner);
    }

    /// <summary>The players of a match that has not started left. They get the usual time to come back.</summary>
    private void ReturnToBracket(DuelRequest request)
    {
        if (tournament is { } current && current == request.Tournament && current.Playing.Remove(request.Node)) current.Waiting[request.Node] = now;
    }

    private void FinishTournament(Tournament current, Bracket bracket)
    {
        tournament = null;
        foreach (var (account, place) in bracket.Places)
        {
            if (ProfileOf(account) is not { } profile) continue;
            int points = Rules.TournamentPoints(place, current.Players.Count, current.AverageRating);
            profile = profile with { TournamentRating = profile.TournamentRating + points, TournamentWins = profile.TournamentWins + (place == 1 ? 1 : 0),
                Xp = profile.Xp + Config.TournamentPlaceXp / place };
            if (FindSession(account) is { } session)
            {
                Save(session, profile);
                session.Player.SendMessage($"Турнир: {(place <= 2 ? $"{place}-е место" : $"топ-{place}")}, +{points} турнирного рейтинга.", MessageSeverity.Success);
            }
            else profiles.Set(account.ToString(), profile);
        }
        Broadcast(bracket.Champion is var champion and > 0 ? $"Победитель турнира: {current.Players[champion]}!" : "Турнир закончился без победителя.", TournamentColor);
    }

    private string CancelTournament()
    {
        if (tournament is null) return "Турнира сейчас нет.";
        tournament = null;
        pending.RemoveAll(item => item.Kind == DuelKind.Tournament);
        Broadcast("Турнир отменён.", TournamentColor);
        return "Готово.";
    }

    private string DescribeTournament()
    {
        if (tournament is not { } current) return State.Schedule.Length == 0 ? "Турнира сейчас нет." : "Турнира сейчас нет. Расписание:\n" + DescribeSchedule();
        if (current.Bracket is not { } bracket)
            return $"Регистрация, осталось {Math.Max(0, (int)(current.RegistrationUntil - DateTime.UtcNow).TotalSeconds)} с. Участники ({current.Players.Count}): {string.Join(", ", current.Players.Values)}";
        var matches = bracket.Ready().Select(item =>
            $"{current.StageName(item.Node)}: {current.Players[item.First]} против {current.Players[item.Second]}{(current.Playing.Contains(item.Node) ? " (идёт)" : "")}");
        return string.Join('\n', matches.Append("Остались: " + string.Join(", ", current.Players.Where(item => current.IsAlive(item.Key)).Select(item => item.Value))));
    }

    private string DescribeSchedule() => string.Join('\n', State.Schedule.Select((item, i) =>
        $"{i + 1}. {(item.Day is { } day ? CultureInfo.GetCultureInfo("ru-RU").DateTimeFormat.GetDayName(day) : "каждый день")} {item.Time}, bo{item.BestOf}"));
}
