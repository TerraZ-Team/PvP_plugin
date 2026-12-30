namespace PvPArenas;

/// <summary>Single elimination bracket. Node 1 is the final, children of node n are 2n and 2n+1.
/// Players must be ordered from the strongest: free slots of the first round go to the best seeds.</summary>
internal sealed class Bracket
{
    private const int Unknown = 0, Nobody = -1;
    private readonly int[] nodes;
    private readonly Dictionary<int, int> places = [];

    public Bracket(IReadOnlyList<int> players)
    {
        if (players.Count < 2 || players.Any(id => id <= 0)) throw new ArgumentException("At least two players are required.", nameof(players));
        int size = 2;
        while (size < players.Count) size *= 2;
        nodes = new int[size * 2];
        var seeds = Seeds(size);
        for (int i = 0; i < size; i++) nodes[size + i] = seeds[i] <= players.Count ? players[seeds[i] - 1] : Nobody;
        for (int node = size - 1; node >= 1; node--) Advance(node);
    }

    public int Champion => nodes[1] > 0 ? nodes[1] : 0;
    public bool Finished => nodes[1] != Unknown;
    /// <summary>Best place guaranteed to an eliminated player: 2, then 4, 8 and so on. The champion has place 1.</summary>
    public IReadOnlyDictionary<int, int> Places => places;

    /// <summary>Matches with both players known and no result yet, the earliest round first.</summary>
    public IEnumerable<(int Node, int First, int Second)> Ready()
    {
        for (int node = nodes.Length / 2 - 1; node >= 1; node--)
            if (nodes[node] == Unknown && nodes[node * 2] > 0 && nodes[node * 2 + 1] > 0)
                yield return (node, nodes[node * 2], nodes[node * 2 + 1]);
    }

    /// <summary>Records a result. A null winner means that neither player showed up.</summary>
    public void Report(int node, int? winner)
    {
        int first = nodes[node * 2], second = nodes[node * 2 + 1];
        if (nodes[node] != Unknown || first <= 0 || second <= 0 || winner is { } id && id != first && id != second)
            throw new InvalidOperationException("This match has no such result.");
        nodes[node] = winner ?? Nobody;
        int place = PlaceOfLoser(node);
        if (winner != first) places[first] = place;
        if (winner != second) places[second] = place;
        if (node == 1) { if (winner is { } champion) places[champion] = 1; return; }
        for (int parent = node / 2; parent >= 1 && Advance(parent); parent /= 2) { }
    }

    /// <summary>1 for the final, 2 for a semifinal, 4 for a quarterfinal.</summary>
    public static int StageOf(int node) => (int)System.Numerics.BitOperations.RoundUpToPowerOf2((uint)node + 1) / 2;

    private static int PlaceOfLoser(int node) => StageOf(node) * 2;

    // A player without an opponent goes further without a match.
    private bool Advance(int node)
    {
        int first = nodes[node * 2], second = nodes[node * 2 + 1];
        if (nodes[node] != Unknown || first == Unknown || second == Unknown || first > 0 && second > 0) return false;
        nodes[node] = first > 0 ? first : second;
        if (node == 1 && nodes[1] > 0) places[nodes[1]] = 1;
        return true;
    }

    private static int[] Seeds(int size)
    {
        int[] seeds = [1];
        while (seeds.Length < size)
        {
            int sum = seeds.Length * 2 + 1;
            seeds = [.. seeds.SelectMany(seed => new[] { seed, sum - seed })];
        }
        return seeds;
    }
}
