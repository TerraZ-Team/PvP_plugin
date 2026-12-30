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

    private readonly HashSet<string> recipes = [];

    /// <summary>Inventory operations started on the game thread finish before they return. This keeps
    /// a removal and the following delivery inside one tick, without a chance to disconnect in between.</summary>
    private static T Now<T>(ValueTask<T> operation) =>
        operation.IsCompleted ? operation.GetAwaiter().GetResult() : throw new InvalidOperationException("An inventory operation must run on the game thread.");

    private static int CountItems(PlayerInventorySnapshot bag, int type) =>
        bag.Items.Where(item => item.ItemType == type && item.Slot < FirstCoin).Sum(item => item.Stack);

    private void CheckInventory(Session session)
    {
        if (!session.Player.IsDead && Now(session.Player.CaptureInventoryAsync(scope: InventoryScope.Character)) is { } bag) Inspect(session, bag);
    }

    private void Inspect(Session session, PlayerInventorySnapshot bag)
    {
        session.Gear = [.. bag.Items.Where(item => item.ItemType > 0 && item.Slot >= CharacterInventorySlots.Armor &&
            item.Slot < CharacterInventorySlots.Armor + WornSlots).Select(item => item.ItemType)];
        session.Held = bag.Items.FirstOrDefault(item => item.Slot == bag.SelectedSlot && item.ItemType > 0).ItemType;

        if (session.Pending.Count > 0)
        {
            bool arrived = session.Pending.All(item => CountItems(bag, item.Type) >= session.Issued.GetValueOrDefault(item.Type));
            if (!arrived && now - session.IssuedAt < PickupTime) return;
            if (!arrived) Log.Warn($"{session.Player.Name} has not picked up: {string.Join(", ", session.Pending.Select(item => item.Type))}.");
            session.Pending.Clear();
        }
        // Without server-side characters the client keeps the original, so a redelivery would duplicate it.
        if (!bag.IsServerAuthoritative || session.WantPvp || session.Duel is not null || ProfileOf(session) is not { } profile) return;

        // The player's own items wait until the kit is returned.
        if (profile.Owed.Length > 0 && backups[session.Account.ToString()] is null)
        {
            if (Enumerable.Range(0, FirstCoin).Count(slot => !bag.Items.Any(item => item.Slot == slot && item.ItemType > 0)) < profile.Owed.Length)
            {
                Notice(session, $"Освободи {profile.Owed.Length} мест в инвентаре: тебя ждут твои предметы.");
                return;
            }
            Save(session, profile with { Owed = [] });
            Deliver(session, bag, profile.Owed);
            return;
        }

        // More items of a type than were delivered means that an ordinary one has appeared.
        var changed = bag.Items.Where(item => item.Slot < FirstCoin && balance[BalanceMath.ItemKey(item.ItemType)] is { HasItemStats: true })
            .GroupBy(item => item.ItemType).Where(group => group.Sum(item => item.Stack) <= MaxDelivered).ToArray();
        var fresh = changed.Where(group => group.Sum(item => item.Stack) > session.Issued.GetValueOrDefault(group.Key)).SelectMany(group => group).ToArray();
        session.Issued.Clear();
        foreach (var group in changed) session.Issued[group.Key] = group.Sum(item => item.Stack);
        if (fresh.Length == 0) return;
        var removed = Now(session.Player.ReplaceInventorySlotsAsync(bag, [.. fresh.Select(item => new InventorySlotReplacement(item.Slot, 0, 0))]));
        if (removed is { IsSuccess: true, Snapshot: { } rest })
            Deliver(session, rest, [.. fresh.SelectMany(item => Enumerable.Repeat(new OwedItem(item.ItemType, item.Prefix), item.Stack))]);
        else foreach (var item in fresh) session.Issued.Remove(item.ItemType);
    }

    // Items stay in Pending until they are seen in the inventory, so a disconnect does not lose them.
    private void Deliver(Session session, PlayerInventorySnapshot bag, IReadOnlyList<OwedItem> items)
    {
        foreach (var group in items.GroupBy(item => item.Type)) session.Issued[group.Key] = CountItems(bag, group.Key) + group.Count();
        session.IssuedAt = now;
        foreach (var item in items)
        {
            if (TryGive(session, item)) { session.Pending.Add(item); continue; }
            session.Issued[item.Type]--;
            if (ProfileOf(session) is { } profile) Save(session, profile with { Owed = [.. profile.Owed, item] });
        }
    }

    private bool TryGive(Session session, OwedItem item)
    {
        if (balance[BalanceMath.ItemKey(item.Type)] is { HasItemStats: true } rule)
        {
            var changed = Now(session.Player.GiveCustomAsync(Recipe(item, rule)));
            if (changed.IsSuccess) return true;
            // For example, a sword without projectiles has no shoot speed. The player must still get the item back.
            Log.Warn($"Stats of item {item.Type} were not applied: {changed.ErrorCode ?? changed.Status.ToString()}.");
        }
        return Now(session.Player.GiveAsync(item.Type.ToString(), 1, item.Prefix)).IsSuccess;
    }

    private void OwePending(Session session)
    {
        if (session.Pending.Count == 0 || ProfileOf(session) is not { } profile) return;
        profiles.Set(session.Account.ToString(), profile with { Owed = [.. profile.Owed, .. session.Pending] });
        session.Pending.Clear();
    }

    private string Recipe(OwedItem item, BalanceRule rule)
    {
        string name = $"{item.Type}.{item.Prefix}.{rule.Knockback}.{rule.UseTime}.{rule.ShootSpeed}.{rule.Scale}";
        if (recipes.Add(name))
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

    private string SaveKit(Session session, string name)
    {
        if (Now(session.Player.CaptureInventoryAsync(scope: InventoryScope.Character)) is not { } bag) return "Инвентарь сейчас недоступен.";
        var items = KitItems(bag);
        if (items.Length == 0) return "Инвентарь пуст.";
        kits.Set(name, new(name, items));
        return $"Пак {name} сохранён: {items.Length} предметов.";
    }

    /// <summary>Applies a kit, or returns the player's own inventory when the kit is null.</summary>
    private string ApplyKit(Session session, Kit? kit)
    {
        string key = session.Account.ToString();
        var own = backups[key];
        if (kit is null && own is null) return "Сейчас у тебя и так свой инвентарь.";
        // A changed item on its way would land in the wrong inventory.
        if (session.Pending.Count > 0) return "Предметы ещё выдаются, попробуй через пару секунд.";
        if (Now(session.Player.CaptureInventoryAsync(scope: InventoryScope.Character)) is not { } bag) return "Инвентарь сейчас недоступен.";
        if (!bag.IsServerAuthoritative) return "Паки работают только с инвентарём на сервере (SSC).";
        // The items worn in another set are still in its place and would be overwritten.
        if (own?.Loadout is { } loadout && loadout != bag.CurrentLoadoutIndex)
            return $"Сначала переключись на комплект экипировки {loadout + 1}: в нём были надеты твои вещи.";

        var items = (kit ?? own!).Items.ToDictionary(item => item.Slot);
        var result = Now(session.Player.ReplaceInventorySlotsAsync(bag, [.. KitSlots.Select(slot => items.TryGetValue(slot, out var item)
            ? new InventorySlotReplacement(slot, item.Type, item.Stack, item.Prefix) : new(slot, 0, 0))]));
        if (!result.IsSuccess) return $"Не получилось: {result.ErrorCode ?? result.Status.ToString()}. Возможно, среди предметов есть запрещённые на сервере.";
        session.Issued.Clear();
        if (kit is null)
        {
            backups.Remove(key);
            return "Твой инвентарь возвращён.";
        }
        // The first kit remembers the player's own items, the next ones replace only the previous kit.
        if (own is null) backups.Set(key, new("own", KitItems(bag), bag.CurrentLoadoutIndex));
        return $"Выдан пак {kit.Name}. Вернуть свои вещи: /kit back";
    }
}
