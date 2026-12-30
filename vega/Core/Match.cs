namespace PvPArenas;

internal enum Phase { Countdown, Fight, Pause, Finished }
internal enum Step { None, Fight, RoundOver, NextRound, Finished }

/// <summary>Round flow and score of one duel. Sides are 0 and 1.</summary>
internal sealed class Match(int bestOf, TimeSpan countdown, TimeSpan round, TimeSpan pause, Func<int>? lot = null)
{
    /// <summary>Two inactive players must not hold an arena forever, so the third draw in a row is decided by lot.</summary>
    private const int MaxDraws = 2;
    private readonly int[] score = [0, 0];
    private int draws;

    public int BestOf => bestOf;
    public int Needed => bestOf / 2 + 1;
    public Phase Phase { get; private set; }
    public DateTime Deadline { get; private set; }
    public int Round { get; private set; } = 1;
    /// <summary>Winner of the last finished round, or null for a draw.</summary>
    public int? RoundWinner { get; private set; }
    public int? Winner { get; private set; }
    public bool Forfeited { get; private set; }

    public int Score(int side) => score[side];

    /// <summary>Starts or restarts the countdown, for example while a player is still dead.</summary>
    public void Prepare(DateTime now) => (Phase, Deadline) = (Phase.Countdown, now + countdown);

    /// <param name="life0">Remaining share of health, used when the round time runs out.</param>
    public Step Tick(DateTime now, double life0, double life1)
    {
        if (Phase == Phase.Finished || now < Deadline) return Step.None;
        switch (Phase)
        {
            case Phase.Countdown:
                (Phase, Deadline) = (Phase.Fight, now + round);
                return Step.Fight;
            case Phase.Fight:
                return EndRound(life0 != life1 ? life0 > life1 ? 0 : 1 : draws < MaxDraws ? null : (lot ?? (() => Random.Shared.Next(2)))(), now);
            default:
                if (RoundWinner is not null) Round++;
                Prepare(now);
                return Step.NextRound;
        }
    }

    /// <summary>Any death during the fight gives the point to the opponent. Later deaths of the same round do not count.</summary>
    public Step Death(int side, DateTime now) => Phase == Phase.Fight ? EndRound(1 - side, now) : Step.None;

    public Step Forfeit(int side)
    {
        if (Phase == Phase.Finished) return Step.None;
        (Phase, Winner, Forfeited) = (Phase.Finished, 1 - side, true);
        return Step.Finished;
    }

    private Step EndRound(int? winner, DateTime now)
    {
        RoundWinner = winner;
        draws = winner is null ? draws + 1 : 0;
        if (winner is { } side && ++score[side] == Needed)
        {
            (Phase, Winner) = (Phase.Finished, side);
            return Step.Finished;
        }
        (Phase, Deadline) = (Phase.Pause, now + pause);
        return Step.RoundOver;
    }
}
