using System.Collections.Concurrent;
using Vega.Contracts.Items;
using Vega.Contracts.Messaging;
using Vega.Contracts.Players;
using Vega.PluginSdk;

namespace PvPArenas;

/// <summary>Kits, worn equipment and redelivery of items with changed stats.</summary>
public sealed partial class ArenasPlugin
{
    private const int FirstCoin = 50, FirstAmmo = 54, Cursor = 58, WornSlots = 10;
    private static readonly TimeSpan PickupTime = TimeSpan.FromSeconds(10);
    /// <summary>Changed items are delivered one by one, so large stacks of the same type keep the ordinary stats.</summary>
    private const int MaxDelivered = 10;

    // Backpack, ammunition and equipment. Coins, the cursor, private banks and other loadouts are never touched.
    private static readonly int[] KitSlots = [.. Enumerable.Range(0, CharacterInventorySlots.Piggy).Where(slot => slot is < FirstCoin or >= FirstAmmo and not Cursor)];

    private readonly ConcurrentDictionary<string, byte> recipes = new();

    private void CheckInventory(Session session)
    {
        if (session.Busy || session.Player.IsDead) return;
        Tasks.TryRunIo(async ct => await session.Player.CaptureInventoryAsync(ct, InventoryScope.Character),
            bag => { if (bag is not null) Inspect(session, bag); }, "inventory");
    }

    private void Inspect(Session session, PlayerInventorySnapshot bag)
    {
        session.Gear = [.. bag.Items.Where(item => item.ItemType > 0 && item.Slot >= CharacterInventorySlots.Armor &&
            item.Slot < CharacterInventorySlots.Armor + WornSlots).Select(item => item.ItemType)];
        session.Held = bag.Items.FirstOrDefault(item => item.Slot == bag.SelectedSlot && item.ItemType > 0).ItemType;
        // Without server-side characters the client keeps the original, so a redelivery would duplicate it.
        if (!bag.IsServerAuthoritative || session.Busy || session.WantPvp || session.Duel is not null || ProfileOf(session) is not { } profile) return;

        if (profile.Owed.Length > 0)
        {
            Save(session, profile with { Owed = [] });
            foreach (var group in profile.Owed.GroupBy(item => item.Type))
                session.Issued[group.Key] = bag.Items.Where(item => item.ItemType == group.Key && item.Slot < FirstCoin).Sum(item => item.Stack) + group.Count();
            Deliver(session, profile.Owed);
            return;
        }
        var changed = bag.Items.Where(item => item.Slot < FirstCoin && balance[BalanceMath.ItemKey(item.ItemType)] is { HasItemStats: true })
            .GroupBy(item => item.ItemType).Where(group => group.Sum(item => item.Stack) <= MaxDelivered).ToDictionary(group => group.Key, group => group.ToArray());
        if (session.Pending.Count > 0 && now - session.IssuedAt < PickupTime &&
            session.Pending.Any(item => (changed.GetValueOrDefault(item.Type)?.Sum(owned => owned.Stack) ?? 0) < session.Issued.GetValueOrDefault(item.Type))) return;
        session.Pending.Clear();

        // More items of a type than were delivered means that an ordinary one has appeared.
        var fresh = changed.Where(item => item.Value.Sum(owned => owned.Stack) > session.Issued.GetValueOrDefault(item.Key)).SelectMany(item => item.Value).ToArray();
        foreach (var (type, items) in changed) session.Issued[type] = items.Sum(item => item.Stack);
        foreach (int type in session.Issued.Keys.Where(type => !changed.ContainsKey(type)).ToArray()) session.Issued.Remove(type);
        if (fresh.Length > 0) Reissue(session, bag, fresh);
    }

    private void Reissue(Session session, PlayerInventorySnapshot bag, InventoryItemSnapshot[] items)
    {
        session.Busy = true;
        if (!Tasks.TryRunIo(async ct =>
        {
            var removed = await session.Player.ReplaceInventorySlotsAsync(bag, [.. items.Select(item => new InventorySlotReplacement(item.Slot, 0, 0))], ct);
            return removed.IsSuccess;
        }, removed =>
        {
            session.Busy = false;
            if (removed) Deliver(session, [.. items.SelectMany(item => Enumerable.Repeat(new OwedItem(item.ItemType, item.Prefix), item.Stack))]);
            else foreach (var item in items) session.Issued.Remove(item.ItemType);
        }, "reissue"))
        {
            session.Busy = false;
            foreach (var item in items) session.Issued.Remove(item.ItemType);
        }
    }

    // Items stay in Pending until they are seen in the inventory, so a disconnect does not lose them.
    private void Deliver(Session session, IReadOnlyList<OwedItem> items)
    {
        session.Pending.AddRange(items);
        session.IssuedAt = now;
        foreach (var item in items) _ = DeliverAsync(session, item);
    }

    private async Task DeliverAsync(Session session, OwedItem item)
    {
        string? recipe = balance[BalanceMath.ItemKey(item.Type)] is { HasItemStats: true } rule ? Recipe(item, rule) : null;
        if (recipe is not null)
        {
            var changed = await session.Player.GiveCustomAsync(recipe);
            if (changed.IsSuccess) return;
            // For example, a sword without projectiles has no shoot speed. The player must still get the item back.
            Log.Warn($"Stats of item {item.Type} were not applied: {changed.ErrorCode ?? changed.Status.ToString()}.");
        }
        if ((await session.Player.GiveAsync(item.Type.ToString(), 1, item.Prefix)).IsSuccess) return;
        Tasks.Post(() =>
        {
            // After a disconnect the item is already saved from Pending. Otherwise the next inventory check tries again.
            if (!session.Pending.Remove(item) || !sessions.ContainsKey(session.Id) || ProfileOf(session) is not { } profile) return;
            Save(session, profile with { Owed = [.. profile.Owed, item] });
            Notice(session, $"Не удалось выдать [i:{item.Type}]. Освободи место в инвентаре.");
        }, "owed-item");
    }

    private string Recipe(OwedItem item, BalanceRule rule)
    {
        string name = $"{item.Type}.{item.Prefix}.{rule.Knockback}.{rule.UseTime}.{rule.ShootSpeed}.{rule.Scale}";
        if (recipes.TryAdd(name, 0))
            CustomItems.Register(new(name, item.Type, 1, item.Prefix)
            {
                WorldStats = new CustomWorldItemStats
                {
                    Knockback = rule.Knockback, UseTime = (ushort?)rule.UseTime, UseAnimation = (ushort?)rule.UseTime,
                    ShootSpeed = rule.ShootSpeed, Scale = rule.Scale / 100f
                }
            });
        return name;
    }

    private static KitItem[] KitItems(PlayerInventorySnapshot bag) => [.. bag.Items.Where(item => item.ItemType > 0 && KitSlots.Contains(item.Slot))
        .Select(item => new KitItem(item.Slot, item.ItemType, item.Stack, item.Prefix))];

    private async ValueTask<string> SaveKitAsync(Session session, string name, CancellationToken ct)
    {
        if (await session.Player.CaptureInventoryAsync(ct, InventoryScope.Character) is not { } bag) return "Инвентарь сейчас недоступен.";
        var items = KitItems(bag);
        if (items.Length == 0) return "Инвентарь пуст.";
        kits.Set(name, new(name, items));
        return $"Пак {name} сохранён: {items.Length} предметов.";
    }

    /// <summary>Applies a kit, or returns the player's own inventory when the kit is null.</summary>
    private async ValueTask<string> ApplyKitAsync(Session session, Kit? kit, CancellationToken ct)
    {
        string key = session.Account.ToString();
        var own = backups[key];
        if (kit is null && own is null) return "Сейчас у тебя и так свой инвентарь.";
        session.Busy = true;
        try
        {
            // The client can change something between the two calls, then the revision differs.
            for (int attempt = 0; attempt < 3; attempt++)
            {
                if (await session.Player.CaptureInventoryAsync(ct, InventoryScope.Character) is not { } bag) return "Инвентарь сейчас недоступен.";
                if (!bag.IsServerAuthoritative) return "Паки работают только с инвентарём на сервере (SSC).";
                // The first kit remembers the player's own items, the next ones replace only the previous kit.
                if (own is null) backups.Set(key, new("own", KitItems(bag)));
                var items = (kit ?? own!).Items.ToDictionary(item => item.Slot);
                var result = await session.Player.ReplaceInventorySlotsAsync(bag, [.. KitSlots.Select(slot => items.TryGetValue(slot, out var item)
                    ? new InventorySlotReplacement(slot, item.Type, item.Stack, item.Prefix) : new(slot, 0, 0))], ct);
                if (result.IsSuccess)
                {
                    if (kit is null) backups.Remove(key);
                    Tasks.Post(session.Issued.Clear, "kit");
                    return kit is null ? "Твой инвентарь возвращён." : $"Выдан пак {kit.Name}. Вернуть свои вещи: /kit back";
                }
                if (own is null) backups.Remove(key);
                if (result.Status != InventoryMutationStatus.RevisionConflict) return $"Не получилось: {result.ErrorCode ?? result.Status.ToString()}";
            }
            return "Инвентарь меняется прямо сейчас, попробуй ещё раз.";
        }
        finally { session.Busy = false; }
    }
}
