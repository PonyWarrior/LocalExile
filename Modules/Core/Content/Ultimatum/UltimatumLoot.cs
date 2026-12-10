using System.Text.Json;
using GameServer.Core.Protocol.Instance;

namespace GameServer.Modules.Ultimatum;

public sealed partial class UltimatumModule
{
    const string LootKey = "Ultimatum/Loot";
    const double LootSaveSeconds = 1;

    sealed record HeldItem(string Owner, CharacterSaves.SavedItem Item);

    static List<HeldItem> Loot(InstanceState instance, Live live) => live.Loot ??=
        instance.ContentState.TryGetValue(LootKey, out string? json) ? JsonSerializer.Deserialize<List<HeldItem>>(json) ?? [] : [];

    static bool LootOver(Live live) => live.Run.Current is UltimatumRun.Stage.Claimed or UltimatumRun.Stage.Failed;

    /// <summary>A trial's monsters drop nothing while it runs: their items wait for its end, or their killer's.
    /// The Trialmaster's arena carries its own loot out.</summary>
    void HoldLoot(DropRoll drop)
    {
        if (stopped || Of(drop.Player) is not { Arena: null } live || LootOver(live)
            || !live.Members.ContainsKey(drop.Monster.ObjectId)) return;
        string owner = CharacterName(drop.Player);
        drop.AddTransform(drops =>
        {
            lock (live.Members)
            {
                Loot(drop.Player.Instance, live).AddRange(drops.Select(d => new HeldItem(owner, CharacterSaves.ToSaved(d.Item))));
                live.LootChanged = true;
            }
            drops.Clear();
        });
    }

    static void SaveLoot(InstanceState instance, Live live)
    {
        lock (live.Members)
        {
            if (!live.LootChanged) return;
            live.LootChanged = false;
            instance.ContentState[LootKey] = JsonSerializer.Serialize(Loot(instance, live));
        }
    }

    /// <summary>Drops, round the altar, what waits for this challenger: theirs once they are out, and what nobody present
    /// owns once the trial is over.</summary>
    async Task TickLoot(Player p, Live live)
    {
        double now = AreaTime(p);
        if (now >= live.NextLootSave || now < live.NextLootSave - LootSaveSeconds)
        {
            live.NextLootSave = now + LootSaveSeconds;
            SaveLoot(p.Instance, live);
        }
        string name = CharacterName(p);
        bool over = LootOver(live), status = live.Party.Find(name) is { Status: not UltimatumParty.Status.Active };
        if (!p.HasClient || p.Closed || p.LeavingArea || !over && !status) return;
        List<HeldItem> held;
        lock (live.Members)
        {
            var loot = Loot(p.Instance, live);
            if (loot.Count == 0) return;
            var present = Clients(p).Select(CharacterName).ToHashSet();
            held = loot.FindAll(h => h.Owner == name || over && !present.Contains(h.Owner));
            if (held.Count == 0) return;
            // Committed before any network await; a replay cannot drop them again.
            loot.RemoveAll(held.Contains);
            live.LootChanged = true;
            SaveLoot(p.Instance, live);
        }
        var items = ItemsFor(p);
        var drops = new List<ItemDrops.Drop>();
        foreach (var saved in held)
        {
            var item = CharacterSaves.FromSaved(saved.Item, items);
            if (items.ByHash(item.TypeHash) is { } type) drops.Add(new(item, type));
        }
        int i = 0;
        foreach (var drop in ItemDrops.Stacked(drops))
        {
            double angle = i * 2.399963229728653, radius = 3 + 2 * Math.Sqrt(i);
            i++;
            var at = p.Layout.Validated(((int)Math.Round(live.X + Math.Cos(angle) * radius), (int)Math.Round(live.Y + Math.Sin(angle) * radius)));
            var ground = new WorldItemObject(at.X, at.Y, drop.Item);
            await SendGroundItem(p, p.Instance.Ground.Add(ground, p), ground, "Ultimatum monster loot", justDropped: true);
        }
        Console.WriteLine($"[ultimatum] {i} held monster drops for {name}");
    }
}
