using System.Collections.Concurrent;
using Vega.Contracts.Commands;
using Vega.Contracts.Messaging;
using Vega.Contracts.Modules;
using Vega.Contracts.Players;
using Vega.Contracts.Regions;
using Vega.Contracts.Worlds;
using Vega.PluginSdk;

namespace PvPArenas;

/// <summary>One connection. Only the game thread touches it.</summary>
internal sealed class Session(Guid id)
{
    public readonly Guid Id = id;
    /// <summary>State at the start of the current tick.</summary>
    public PluginPlayer Player = null!;
    /// <summary>Account id, or zero before login.</summary>
    public int Account;

    /// <summary>PvP state required by the current place. The player cannot change it.</summary>
    public bool WantPvp;
    public DateTime PvpRetryAt;
    /// <summary>Administrators can turn the arena rules off for themselves.</summary>
    public bool Bypass;

    public Arena? Arena;
    public Duel? Duel;
    public string? Portal;
    public DateTime PortalAt;
    public int Counted;

    public DateTime CombatUntil, LastHitAt, DiedAt, RespawnAt;
    public Guid LastAttacker;
    /// <summary>Destination after the respawn or the end of a duel.</summary>
    public PlayerPosition? ReturnTo;
    /// <summary>Last position inside the free arena.</summary>
    public PlayerPosition ArenaPosition;

    /// <summary>Worn armor and accessories.</summary>
    public int[] Gear = [];
    /// <summary>Selected item, or zero.</summary>
    public int Held;
    /// <summary>Items already delivered with changed stats, by type.</summary>
    public readonly Dictionary<int, int> Issued = [];
    public readonly List<OwedItem> Pending = [];
    public DateTime IssuedAt;

    public readonly Dictionary<string, DateTime> Notices = [];
}

[ApiVersion(1, 0)]
public sealed partial class ArenasPlugin : VegaPlugin
{
    private const string AdminPermission = "pvp.admin", UnsavedFile = "unsaved.json";

    private readonly Dictionary<Guid, Session> sessions = [];
    private Dictionary<int, RegionSnapshot> regions = [];
    private IPluginConfig<Settings> config = null!;
    private Store<Arena> arenas = null!;
    private Store<Portal> portals = null!;
    private Store<WorldState> worldState = null!;
    private Store<Profile> profiles = null!;
    private Store<BalanceRule> balance = null!;
    private Store<BalanceChange> balanceHistory = null!;
    private Store<Kit> kits = null!;
    private Store<Kit> backups = null!;
    private Store<SeasonResult> seasons = null!;
    private volatile bool ready;
    private DateTime now;
    private DateTime nextSecond;

    public override VegaModuleDescriptor Descriptor { get; } = new("PvPArenas", "1.0.0", ["Vega.PluginSdk"]);

    private Settings Config => config.Current;
    private WorldState State => worldState["state"] ?? new();

    protected override void Configure()
    {
        config = Configuration.Use<Settings>(validate: Settings.Validate);
        arenas = new(Data, "arenas");
        portals = new(Data, "portals");
        worldState = new(Data, "world");
        profiles = new(Data, "profiles");
        balance = new(Data, "balance");
        balanceHistory = new(Data, "balance-history");
        kits = new(Data, "kits");
        backups = new(Data, "backups");
        seasons = new(Data, "seasons");

        Tasks.EveryAsync(TimeSpan.FromSeconds(2), SaveAsync, "save", runImmediately: true);
        Tasks.Every(TimeSpan.FromMilliseconds(100), Tick, "tick");
        Players.Events.AllowPlayerPvpChange(AllowPvpChange);
        Players.Events.AdjustPlayerHits(AdjustHit);
        Players.Events.OnPlayerDeathObserved(OnDeath);
        Commands.Events.BeforePlayerCommand(AllowCommand);
        Chat.OnChatPresentation(PresentChat);
        RegisterCommands();
    }

    // The database is already closed for a stopping plugin, so the latest changes wait in a file until the next start.
    protected override ValueTask OnStoppingAsync(CancellationToken cancellationToken)
    {
        if (!ready) return ValueTask.CompletedTask;
        foreach (var session in sessions.Values) OwePending(session);
        var unsaved = new UnsavedData
        {
            Profiles = profiles.Unsaved(), Arenas = arenas.Unsaved(), Portals = portals.Unsaved(), World = worldState.Unsaved(), Balance = balance.Unsaved(),
            History = balanceHistory.Unsaved(), Kits = kits.Unsaved(), Backups = backups.Unsaved(), Seasons = seasons.Unsaved()
        };
        if (!unsaved.IsEmpty) Storage.SaveJson(UnsavedFile, unsaved);
        return ValueTask.CompletedTask;
    }

    private async ValueTask SaveAsync(CancellationToken ct)
    {
        try { await (ready ? FlushAsync(ct) : LoadAsync(ct)); }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            // Unsaved changes stay in memory. An unavailable database must not unload the plugin.
            Log.Error("The database is unavailable, trying again in 10 seconds.", ex);
            await Task.Delay(TimeSpan.FromSeconds(10), ct);
        }
    }

    // Nothing works until everything is loaded, otherwise empty profiles would replace the saved ones.
    private async ValueTask LoadAsync(CancellationToken ct)
    {
        await arenas.LoadAsync(ct);
        await portals.LoadAsync(ct);
        await worldState.LoadAsync(ct);
        await profiles.LoadAsync(ct);
        await balance.LoadAsync(ct);
        await balanceHistory.LoadAsync(ct);
        await kits.LoadAsync(ct);
        await backups.LoadAsync(ct);
        await seasons.LoadAsync(ct);
        string file = Path.Combine(Storage.DataDirectory, UnsavedFile);
        if (File.Exists(file))
        {
            var unsaved = Storage.LoadJson(UnsavedFile, () => new UnsavedData());
            profiles.Restore(unsaved.Profiles);
            arenas.Restore(unsaved.Arenas);
            portals.Restore(unsaved.Portals);
            worldState.Restore(unsaved.World);
            balance.Restore(unsaved.Balance);
            balanceHistory.Restore(unsaved.History);
            kits.Restore(unsaved.Kits);
            backups.Restore(unsaved.Backups);
            seasons.Restore(unsaved.Seasons);
            await FlushAsync(ct);
            File.Delete(file);
        }
        ready = true;
        Log.Info($"Loaded {arenas.Count} arenas, {profiles.Count} players and {balance.Count} balance rules.");
    }

    private async ValueTask FlushAsync(CancellationToken ct)
    {
        await profiles.FlushAsync(ct);
        await arenas.FlushAsync(ct);
        await portals.FlushAsync(ct);
        await worldState.FlushAsync(ct);
        await balance.FlushAsync(ct);
        await balanceHistory.FlushAsync(ct);
        await kits.FlushAsync(ct);
        await backups.FlushAsync(ct);
        await seasons.FlushAsync(ct);
    }

    private void Tick()
    {
        if (!ready) return;
        now = DateTime.UtcNow;
        regions = World.Regions.Snapshot().ToDictionary(region => region.Id);
        var online = new HashSet<Guid>();
        foreach (var player in Players.Online)
        {
            if (player.SessionId is not { } id || player.WorldId != World.Current) continue;
            online.Add(id.Value);
            if (!sessions.TryGetValue(id.Value, out var session)) sessions[id.Value] = session = new(id.Value);
            session.Player = player;
        }
        foreach (var session in sessions.Values.Where(session => !online.Contains(session.Id)).ToArray()) Leave(session);

        foreach (var session in sessions.Values) if (session.Pending.Count > 0) CheckInventory(session);
        foreach (var session in sessions.Values) if (session.Duel is null) Roam(session);
        foreach (var duel in duels.ToArray()) StepDuel(duel);
        foreach (var session in sessions.Values) ApplyPvp(session);
        StartPendingDuels();

        if (now < nextSecond) return;
        nextSecond = now.AddSeconds(1);
        foreach (var session in sessions.Values)
        {
            UpdateAccount(session);
            CheckInventory(session);
        }
        ExpireChallenges();
        MatchQueue();
        TickTournament();
    }

    private void Leave(Session session)
    {
        sessions.Remove(session.Id);
        AbandonFight(session);
        OwePending(session);
        tags.TryRemove(session.Id, out _);
    }

    /// <summary>Leaving the server or the account during a fight counts as a defeat.</summary>
    private void AbandonFight(Session session)
    {
        if (session.Duel is { } duel) Advance(duel, duel.Match.Forfeit(duel.SideOf(session)));
        else if (session.Arena is not null && now < session.CombatUntil) CreditKill(session);
        CancelPending(session, "соперник вышел");
        LeaveQueue(session);
    }

    // Lobby, portals and free arenas.
    private void Roam(Session session)
    {
        var player = session.Player;
        if (player.IsDead)
        {
            session.Portal = null;
            if (session.RespawnAt != default && now >= session.RespawnAt)
            {
                session.RespawnAt = now.AddSeconds(2);
                _ = player.RespawnAsync();
            }
            return;
        }
        // The player's state is refreshed after the death event, so a tick in between still sees a living player.
        if (now < session.DiedAt.AddMilliseconds(500)) return;
        session.RespawnAt = default;
        if (session.ReturnTo is { } destination)
        {
            session.ReturnTo = null;
            _ = player.TeleportAsync(destination);
            _ = player.HealAsync();
            return;
        }
        if (session.Bypass) { session.Arena = null; session.WantPvp = player.IsHostile; return; }

        var arena = arenas.All.Select(item => item.Value).FirstOrDefault(item => item is { Kind: ArenaKind.Ffa, Disabled: false } && Inside(player, item.Region));
        // A player cannot run away from a fight into the safe zone or out of the arena.
        bool fighting = session.Arena is not null && now < session.CombatUntil;
        if (arena is not null) session.ArenaPosition = player.Position;
        else if (fighting)
        {
            // Walking out, a mirror or a potion must not end a fight.
            _ = player.TeleportAsync(session.ArenaPosition);
            Notice(session, "Из боя нельзя уйти с арены.");
            return;
        }
        session.Arena = arena;
        session.WantPvp = fighting || arena is not null && !(arena.SafeRegion is { } safe && Inside(player, safe));

        if (duels.Any(duel => Inside(player, duel.Arena.Region)))
        {
            Notice(session, "Здесь идёт дуэль.");
            if ((State.Lobby ?? FreeArenaEntry()) is { } outside) _ = player.TeleportAsync(outside);
            return;
        }
        StepPortal(session, fighting);
    }

    private PlayerPosition? FreeArenaEntry() => arenas.All.Select(item => item.Value)
        .FirstOrDefault(item => item is { Kind: ArenaKind.Ffa, Disabled: false, SpawnA: not null })?.SpawnA;

    private void StepPortal(Session session, bool fighting)
    {
        var portal = fighting ? null : portals.All.Select(item => item.Value).FirstOrDefault(item => Inside(session.Player, item.Region));
        if (portal is null || queue.Any(item => item.Session == session))
        {
            session.Portal = null;
            return;
        }
        if (session.Portal != portal.Name)
        {
            (session.Portal, session.PortalAt, session.Counted) = (portal.Name, now.AddSeconds(Config.PortalSeconds), 0);
        }
        // The portal stays used until the player leaves it.
        if (session.PortalAt == DateTime.MaxValue) return;
        if (Countdown(session, session.PortalAt)) return;
        session.PortalAt = DateTime.MaxValue;
        switch (portal.Target)
        {
            case "queue":
                session.Player.SendMessage(JoinQueue(session) ?? "Ты в очереди на дуэль. Выйти: /queue off", MessageSeverity.Info);
                break;
            case "lobby" when State.Lobby is { } lobby:
                _ = session.Player.TeleportAsync(lobby);
                break;
            default:
                if (arenas[portal.Target] is { Kind: ArenaKind.Ffa, Disabled: false, SpawnA: { } entry }) _ = session.Player.TeleportAsync(entry);
                else session.Player.SendMessage("Эта арена сейчас закрыта.", MessageSeverity.Error);
                break;
        }
    }

    /// <summary>Shows the remaining seconds above the player's head. Returns false when the time is over.</summary>
    private bool Countdown(Session session, DateTime deadline)
    {
        int left = (int)Math.Ceiling((deadline - now).TotalSeconds);
        if (left <= 0) return false;
        if (left == session.Counted) return true;
        session.Counted = left;
        session.Player.ShowCombatText(left.ToString(), session.Player, new(255, 210, 80));
        return true;
    }

    private bool Inside(PluginPlayer player, int region) =>
        regions.TryGetValue(region, out var area) && area.Contains((int)((player.Position.X + 10) / 16), (int)((player.Position.Y + 21) / 16));

    private void ApplyPvp(Session session)
    {
        if (session.Player.IsDead || session.Player.IsHostile == session.WantPvp || now < session.PvpRetryAt) return;
        session.PvpRetryAt = now.AddMilliseconds(500);
        _ = SetPvpAsync(session, session.WantPvp);
    }

    private async Task SetPvpAsync(Session session, bool enabled)
    {
        var result = await session.Player.SetPvpAsync(enabled);
        if (result.ErrorCode == "pvp.invalid_gear")
            Tasks.Post(() => Notice(session, "PvP не включается: на тебе запрещённая экипировка или бафф. Сними их."), "pvp-notice");
    }

    private bool AllowPvpChange(PlayerPvpChangeRequestedEvent request)
    {
        if (!ready || !sessions.TryGetValue(request.SessionId.Value, out var session) || session.Bypass) return true;
        // Teammates cannot hit each other, so a team would be a way to avoid a fight.
        if (request.Kind == PlayerPvpChangeKind.Team)
        {
            if (request.RequestedTeam is null or 0) return true;
            Notice(session, "Команды здесь отключены.");
            return false;
        }
        if (request.RequestedHostile == session.WantPvp) return true;
        Notice(session, session.WantPvp ? "На арене PvP нельзя выключить." : "PvP включается само на арене.");
        return false;
    }

    private PlayerHitAdjustment AdjustHit(PlayerHitRequest hit)
    {
        if (!ready) return default;
        if (!sessions.TryGetValue(hit.AttackerSession.Value, out var attacker) || !sessions.TryGetValue(hit.VictimSession.Value, out var victim))
            return new(Reject: true);
        bool allowed = attacker.Duel is { } duel ? duel == victim.Duel && duel.Match.Phase == Phase.Fight
            : victim.Duel is null && attacker.Arena is not null && attacker.Arena.Name == victim.Arena?.Name && attacker.WantPvp && victim.WantPvp;
        if (!allowed) return new(Reject: true);

        var (damage, critical, banned) = BalanceMath.Apply(hit.Damage, hit.Critical, hit.ItemType, hit.ProjectileType,
            attacker.Gear, victim.Gear, key => balance[key], Random.Shared.NextDouble());
        if (banned is not null)
        {
            Notice(attacker, $"{BalanceTitle(banned)} под запретом: урона не будет.");
            return new(Reject: true);
        }
        var time = DateTime.UtcNow;
        (victim.LastAttacker, victim.LastHitAt) = (attacker.Id, time);
        attacker.CombatUntil = victim.CombatUntil = time.AddSeconds(Config.CombatSeconds);
        return new(damage, critical);
    }

    private void OnDeath(PlayerDeathObservedEvent death)
    {
        if (!ready || !sessions.TryGetValue(death.After.SessionId.Value, out var session)) return;
        now = session.DiedAt = DateTime.UtcNow;
        if (session.Duel is { } duel)
        {
            session.RespawnAt = now.AddSeconds(1);
            Advance(duel, duel.Match.Death(duel.SideOf(session), now));
            return;
        }
        if (session.Arena is not { } arena) return;
        CreditKill(session);
        session.CombatUntil = default;
        session.RespawnAt = now.AddSeconds(Config.FfaRespawnSeconds);
        session.ReturnTo = arena.SpawnA ?? State.Lobby;
    }

    private void CreditKill(Session victim)
    {
        if (now - victim.LastHitAt > TimeSpan.FromSeconds(Config.KillCreditSeconds) ||
            !sessions.TryGetValue(victim.LastAttacker, out var killer) || killer == victim) return;
        victim.LastAttacker = default;
        if (!killer.Player.IsDead && Config.HealOnKill > 0) _ = killer.Player.HealAsync(Config.HealOnKill);
        int xp = 0;
        if (ProfileOf(killer) is { } winner && victim.Account != 0)
        {
            xp = Rules.Diminish(Config.KillXp, winner.Victims.GetValueOrDefault(victim.Account));
            Save(killer, winner with { Kills = winner.Kills + 1, Xp = winner.Xp + xp, Victims = Count(winner.Victims, victim.Account) });
        }
        if (ProfileOf(victim) is { } loser) Save(victim, loser with { Deaths = loser.Deaths + 1 });
        killer.Player.SendMessage($"Убит {victim.Player.Name}{(xp > 0 ? $", +{xp} опыта" : "")}.", MessageSeverity.Success);
        if (sessions.ContainsKey(victim.Id)) victim.Player.SendMessage($"Тебя убил {killer.Player.Name}.", MessageSeverity.Error);
    }

    private CommandPolicyDecision AllowCommand(PlayerCommandContext command)
    {
        if (!ready || command.Player.SessionId is not { } id || !sessions.TryGetValue(id.Value, out var session) || session.Bypass ||
            session.Duel is null && !(session.Arena is not null && DateTime.UtcNow < session.CombatUntil) ||
            !Config.BlockedInFight.Contains(command.CommandName, StringComparer.OrdinalIgnoreCase)) return CommandPolicyDecision.Allow;
        return CommandPolicyDecision.Reject("Во время боя эта команда недоступна.");
    }

    private void Notice(Session session, string text)
    {
        var time = DateTime.UtcNow;
        if (session.Notices.TryGetValue(text, out var next) && time < next) return;
        session.Notices[text] = time.AddSeconds(5);
        session.Player.SendMessage(text, MessageSeverity.Error);
    }

    private void Broadcast(string text, ChatColor? color = null)
    {
        foreach (var session in sessions.Values) session.Player.SendMessage(text, color ?? new(255, 210, 80));
    }
}
