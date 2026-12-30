using System.Collections.Concurrent;
using Vega.Contracts.Modules;
using Vega.Contracts.Players;
using Vega.PluginSdk;

namespace PvPArenas;

// Stored values are immutable: change a copy and pass it to Store.Set.

public enum ArenaKind { Ffa, Duel }

public sealed record Arena
{
    public string Name { get; init; } = "";
    public ArenaKind Kind { get; init; }
    /// <summary>Region ids survive renaming.</summary>
    public int Region { get; init; }
    public int? SafeRegion { get; init; }
    /// <summary>Entry point of a free arena or the first spawn of a duel arena.</summary>
    public PlayerPosition? SpawnA { get; init; }
    public PlayerPosition? SpawnB { get; init; }
    public bool Disabled { get; init; }
}

public sealed record Portal
{
    public string Name { get; init; } = "";
    public int Region { get; init; }
    /// <summary>Name of a free arena, "queue" or "lobby".</summary>
    public string Target { get; init; } = "";
}

/// <summary>Lobby, season and tournament timetable of this world.</summary>
public sealed record WorldState
{
    public PlayerPosition? Lobby { get; init; }
    public int Season { get; init; } = 1;
    public DateTime SeasonStarted { get; init; } = DateTime.UtcNow;
    public ScheduledTournament[] Schedule { get; init; } = [];
}

public sealed record ScheduledTournament(DayOfWeek? Day, string Time, int BestOf);

public sealed record Profile
{
    public string Name { get; init; } = "";
    public long Xp { get; init; }
    public int Rating { get; init; } = Rules.StartRating;
    public int BestRating { get; init; } = Rules.StartRating;
    public int RatedGames { get; init; }
    public int Wins { get; init; }
    public int Losses { get; init; }
    public int Kills { get; init; }
    public int Deaths { get; init; }
    public int TournamentRating { get; init; }
    public int TournamentWins { get; init; }
    /// <summary>Tags chosen by the player, in order. Null means the default set.</summary>
    public string[]? Tags { get; init; }
    /// <summary>Day the two counters below belong to.</summary>
    public DateOnly Day { get; init; }
    /// <summary>Rated duels today by opponent account.</summary>
    public Dictionary<int, int> Duels { get; init; } = [];
    /// <summary>Kills and duel wins today by victim account.</summary>
    public Dictionary<int, int> Victims { get; init; } = [];
    /// <summary>Items taken for a stat change whose delivery was interrupted by a disconnect.</summary>
    public OwedItem[] Owed { get; init; } = [];

    public int Level => Rules.LevelOf(Xp);
}

public sealed record OwedItem(int Type, int Prefix);

public sealed record KitItem(int Slot, int Type, int Stack, byte Prefix);
public sealed record Kit(string Name, KitItem[] Items);

public sealed record BalanceChange(string Key, string Text, string Author, DateTime At);

public sealed record SeasonResult(int Season, DateTime Started, DateTime Ended, string[] Rating, string[] Tournaments);

/// <summary>All records of one collection in memory. The game reads and changes them directly, FlushAsync saves changes later.</summary>
internal sealed class Store<T>(IPluginData data, string name) where T : class
{
    private const int CommitSize = 32;
    private readonly PluginCollection<T> collection = data.Collection<T>(name);
    private readonly ConcurrentDictionary<string, T> values = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, byte> changed = new(StringComparer.OrdinalIgnoreCase);
    // Only the loading and saving task uses revisions.
    private readonly Dictionary<string, long> revisions = new(StringComparer.OrdinalIgnoreCase);

    public T? this[string key] => values.GetValueOrDefault(key);
    public IEnumerable<KeyValuePair<string, T>> All => values;
    public int Count => values.Count;

    public void Set(string key, T value) { values[key] = value; changed[key] = 0; }

    public bool Remove(string key)
    {
        if (!values.TryRemove(key, out _)) return false;
        changed[key] = 0;
        return true;
    }

    public async ValueTask LoadAsync(CancellationToken ct)
    {
        string? after = null;
        while (true)
        {
            var page = await collection.ListAsync(after, 100, ct);
            foreach (var record in page)
            {
                revisions[record.Key] = record.Revision;
                if (record.Value is { } value) values[record.Key] = value;
            }
            if (page.Count < 100) return;
            after = page[^1].Key;
        }
    }

    public async ValueTask FlushAsync(CancellationToken ct)
    {
        foreach (var keys in changed.Keys.ToArray().Chunk(CommitSize))
        {
            var written = new List<(string Key, bool Exists)>();
            var mutations = new List<PluginDocumentMutation>();
            foreach (string key in keys)
            {
                changed.TryRemove(key, out _);
                long revision = revisions.GetValueOrDefault(key);
                if (values.TryGetValue(key, out var value)) mutations.Add(collection.Set(key, revision, value));
                else if (revision > 0) mutations.Add(collection.Delete(key, revision));
                else continue;
                written.Add((key, value is not null));
            }
            if (mutations.Count == 0) continue;
            bool saved = false;
            try { saved = await data.CommitAsync(mutations, ct); }
            finally { if (!saved) foreach (var (key, _) in written) changed[key] = 0; }
            foreach (var (key, exists) in written)
            {
                if (saved && !exists) revisions.Remove(key);
                else if (saved && revisions.TryGetValue(key, out long known)) revisions[key] = known + 1;
                // A deleted key continues its old numbering, and after a conflict the current number is unknown.
                else if (await collection.ReadAsync(key, ct) is { } current) revisions[key] = current.Revision;
                else revisions.Remove(key);
            }
        }
    }
}
