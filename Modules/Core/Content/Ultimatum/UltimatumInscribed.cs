using System.Text.Json;
using GameServer.Core;
using GameServer.Core.Protocol.Instance;
using GameServer.Data.Terrain.Generation;
using GameServer.Modding;

namespace GameServer.Modules.Ultimatum;

/// <summary>An Inscribed Ultimatum: the map device opens its arena, the owner puts the item it asks for on the altar, and one
/// long round with the item's own modifiers either pays its reward or keeps what was put there.</summary>
public sealed partial class UltimatumModule
{
    const string InscribedArena = "UltimatumArenaEndgame";
    const string InscribedKey = "Ultimatum/Inscribed";
    /// <summary>Inventories row UltimatumCraftingItem: the window's sacrifice slot (0x1406938b3).</summary>
    const byte SacrificeRow = 66;
    // encounter_arena_endgame_1.arm: the altar's own place in its room, and the room's size, in cells.
    const int InscribedAltarX = 207, InscribedAltarY = 206, InscribedRadius = 100;
    const string InscribedRoom = "encounter_arena_endgame";
    /// <summary>The one round's length against an ordinary round's, and its circles. poewiki says one continuous wave and
    /// gives no numbers: estimates.</summary>
    const int InscribedLength = 2, InscribedCircles = 5;

    /// <summary>What the item says, and what the sacrifice will pay once it is made.</summary>
    sealed record InscribedTrial(UltimatumTrialData Data, CharacterSaves.SavedItem[]? Payout = null);

    static bool Inscribed(Player p) => p.Layout.Id == InscribedArena;

    static UltimatumTrialData? InscribedOf(Player p)
    {
        if (!Inscribed(p) || MapRunOf(p)?.ContentData?.GetValueOrDefault(InscribedKey) is not { } json) return null;
        try { return JsonSerializer.Deserialize<UltimatumTrialData>(json); }
        catch (JsonException) { return null; }
    }

    static ClientRow? InscribedReward(UltimatumTrialData trial) =>
        ClientTables.TableOrEmpty("UltimatumItemisedRewards")
            .Where(r => (ushort)r.Int("HASH16") == trial.Reward).Select(r => (ClientRow?)r).FirstOrDefault();

    static void OpenInscribed(MapOpening request)
    {
        if (request.Campaign || request.Opening is not { } opening || opening.Area.Id != InscribedArena
            || request.Slots.FirstOrDefault(s => s.BaseId == UltimatumTables.ItemisedTrial).SourceItem?.UltimatumTrial is not { } trial) return;
        var stats = new Dictionary<uint, int>();
        foreach (int row in InscribedReward(trial)?.Ints("TrialMods") ?? [])
            foreach (var stat in ItemsFor(request.Player).Mods.Row(row)?.Stats ?? [])
                if (stat.Min != 0) stats[stat.Id] = stats.GetValueOrDefault(stat.Id) + stat.Min;
        request.Opening = opening with
        {
            Area = opening.Area with { Level = trial.AreaLevel, UsesAtlas = false },
            Mods = stats.Count == 0 ? MapMods.None : new MapMods(stats) { Implicit = stats },
            ContentData = new Dictionary<string, string>(StringComparer.Ordinal) { [InscribedKey] = JsonSerializer.Serialize(trial) },
        };
    }

    /// <summary>S→C 0x1d's extra data: bit 1 of its first flags byte is the Ultimatum's block (0x141eccca0), which the client
    /// keeps for the area and which alone turns the choice window into the sacrifice's. Its second byte (block +4) is read
    /// by nothing found: UNVERIFIED.</summary>
    static AreaHeader? InscribedHeader(Player p)
    {
        if (InscribedOf(p) is not { } trial) return null;
        var modifiers = trial.Modifiers.Where(h => UltimatumTables.Find(h) is not null).Distinct().ToArray();
        var w = new BlobWriter().U8(0x02).U8(0)
            .U8(trial.AreaLevel).U8(0).U16(trial.Encounter).U16(trial.Reward).U8((byte)modifiers.Length);
        foreach (ushort hash in modifiers) w.U16(hash);
        // The client takes the kind from its own row, so a hash it has no row for brings nothing more.
        int kind = InscribedReward(trial)?.Int("RewardType") ?? 0;
        if (kind is 2 or 4) w.U32(trial.Sacrifice);
        if (kind == 4) w.U32(trial.Result);
        return new AreaHeader(w.ToArray(), null);
    }

    static (int X, int Y) InscribedAltar(AreaLayout layout)
    {
        foreach (var record in layout.Level?.Records ?? [])
            foreach (var room in record.Rooms)
                if (room.Orientation is >= 0 and <= 7 && room.Room.Path.Contains(InscribedRoom, StringComparison.OrdinalIgnoreCase))
                {
                    var (x, y) = Orientation.Map(room.Orientation, InscribedAltarX, InscribedAltarY, room.Room.Width * 23, room.Room.Height * 23);
                    return (room.X * 23 + x, room.Y * 23 + y);
                }
        return layout.Near((layout.SpawnX - 31, layout.SpawnY - 33));
    }

    void PlaceInscribed(Player p)
    {
        if (stopped || Of(p) is not null || InscribedOf(p) is not { } trial
            || UltimatumTables.Encounters.FirstOrDefault(e => e.Hash == trial.Encounter) is not { } encounter
            || ItemsFor(p).Find(UltimatumTables.ItemisedTrial) is not { } type || !ObjectivesSupported()) return;
        var at = InscribedAltar(p.Layout);
        var run = new UltimatumRun(AreaPopulation.PopulationSeed(p.Layout.Hash, p.Seed), limit: 1);
        string owner = MapRunOf(p)?.Owner is { Length: > 0 } name ? name : CharacterName(p);
        // The preview is only a place-holder: the payout is known when the sacrifice is made.
        var saved = new Kept(owner, at.X, at.Y, trial.AreaLevel, encounter.Row, 0,
            CharacterSaves.ToSaved(ItemCatalog.Create(type)), run.Save(), Inscribed: new(trial));
        Keep(p, runs.GetValue(p.Instance, _ => new(saved, run)));
        Console.WriteLine($"[ultimatum] Inscribed trial at ({at.X}, {at.Y}), level {trial.AreaLevel}, encounter {encounter.Id}, owner {owner}");
    }

    /// <summary>The modifiers shown: the item's own until the trial runs with them.</summary>
    static IReadOnlyList<ushort> ShownModifiers(Live live) =>
        live.Run.Current == UltimatumRun.Stage.Waiting && live.Trial is { } trial ? InscribedModifiers(trial.Data) : live.Run.Active;

    static ushort[] InscribedModifiers(UltimatumTrialData trial) =>
        [.. trial.Modifiers.Where(h => UltimatumTables.Find(h) is not null).Distinct().Take(13)];

    /// <summary>The amount taken from what lies in the slot and what it pays, or why it is not what the trial asks for.</summary>
    static (int Amount, Item[] Payout, string? Why) Sacrifice(Player p, UltimatumTrialData trial, Item? offered)
    {
        var items = ItemsFor(p);
        int kind = InscribedReward(trial)?.Int("RewardType") ?? trial.RewardType;
        if (kind is 1 or 2)
        {
            var row = InscribedReward(trial);
            var type = kind == 2 ? items.ByHash(trial.Sacrifice)
                : row?.IntOrNull("SacrificeItem") is int wanted ? items.All.FirstOrDefault(t => t.Row == wanted) : null;
            if (type is null) return (0, [], "This Ultimatum's reward is not supported.");
            // poewiki: a card trial takes half a stack.
            int amount = kind == 2 ? Math.Max(1, (type.MaxStack + 1) / 2) : Math.Max(1, row!.Value.Int("SacrificeAmount"));
            if (offered is null || offered.TypeHash != type.Hash || offered.StackSize < amount)
                return (0, [], $"This Ultimatum requires {amount}x {type.Name}.");
            var payout = new List<Item>();
            for (int left = amount * 2, most = Math.Max(1, (int)type.MaxStack); left > 0; left -= most)
                payout.Add(offered with { StackSize = (ushort)Math.Min(left, most) });
            return (amount, [.. payout], null);
        }
        if (kind == 3)
            return offered is { Rarity: ItemRarity.Rare, Mirrored: false } && RollsFor(p).Mirror(offered) is { } copy
                ? (1, [offered, copy], null) : (0, [], "This Ultimatum requires a mirrorable rare item.");
        var uniques = UniquesFor(p);
        var asked = uniques.All.FirstOrDefault(u => uniques.NameWord(u) == trial.Sacrifice);
        if (offered is not { Rarity: ItemRarity.Unique } || uniques.DefinitionOf(offered) is not { } own || uniques.NameWord(own) != trial.Sacrifice)
            return (0, [], $"This Ultimatum requires {asked?.Name ?? "another unique item"}.");
        return uniques.All.FirstOrDefault(u => uniques.NameWord(u) == trial.Result) is { } result
            && uniques.Create(result, new Random((int)p.Seed ^ 0x554c5449)) is { } made ? (1, [made], null)
            : (0, [], "This Ultimatum's reward is not supported.");
    }

    /// <summary>"Accept trial": takes what lies in the window's slot and starts the one round.</summary>
    async Task BeginInscribed(Player p, Live live, InstanceUltimatum.Choice choice)
    {
        if (!choice.Confirmed || choice.Index == 255 || live.Trial is not { } trial || !Owner(p, live)) return;
        var items = ItemsOf(p);
        var held = items.Items(SacrificeRow).FirstOrDefault();
        var (amount, payout, why) = Sacrifice(p, trial.Data, held?.Item);
        if (why is not null || held is null)
        {
            Console.WriteLine($"[ultimatum] Inscribed sacrifice refused for {CharacterName(p)}: {why}");
            await PlayerOf(p).Send(InstanceChat.ChatLine(why!), "Inscribed Ultimatum sacrifice refused");
            return;
        }
        InventoryItem? left = null;
        if (held.Item.StackSize > amount)
        {
            left = items.Change(SacrificeRow, held.Id, item => item with { StackSize = (ushort)(item.StackSize - amount) });
            if (left is null) return;
        }
        else if (items.Remove(SacrificeRow, held.Id) is null) return;
        live.Trial = trial with { Payout = [.. payout.Select(item => CharacterSaves.ToSaved(item))] };
        foreach (var peer in Clients(p).Prepend(p).Distinct().Where(peer => peer.PlayerLife > 0).Take(6))
            live.Party.Join(CharacterName(peer), live.Trial.Payout[0]);
        live.Run.OpenInscribed(InscribedModifiers(trial.Data));
        foreach (ushort hash in live.Run.Active) live.EffectsAt.TryAdd(hash, AreaTime(p));
        Keep(p, live);
        Console.WriteLine($"[ultimatum] Inscribed trial begun by {CharacterName(p)}");
        // Nobody comes in once it has begun (poewiki).
        if (MapDevice.InInstance(p.Layout.Hash, p.InstanceNumber) is { } open) MapDevice.Close(open.Owner, open.Map.Run);
        await PlayerOf(p).Send(InstanceItems.InventoryChange(PlayerInventories.InventoryId(SacrificeRow),
            items.NextRevision(SacrificeRow), [held.Id], left is null ? [] : [left]), "Inscribed Ultimatum sacrifice");
        foreach (var peer in Challengers(p, live)) await PlayerEffects(peer, live);
        await ResetObjectives(p, live);
        await StartRound(p, live);
        await Publish(p, live);
    }

    /// <summary>The slot takes items only while a trial of its owner's waits for one.</summary>
    string? SacrificeRefusal(Player p, byte row) => row != SacrificeRow
        || Of(p) is { Trial: not null, Run.Current: UltimatumRun.Stage.Waiting } live && Owner(p, live) ? null : "no trial waits for a sacrifice";

    /// <summary>What was put in the slot and not sacrificed goes back to its owner's inventory when there is room; else it
    /// waits in the slot.</summary>
    static void ReturnSacrifice(Player p)
    {
        if (!Inscribed(p)) return;
        var items = ItemsOf(p);
        foreach (var item in items.Items(SacrificeRow)) ItemMoves.MoveToSlot(items, SacrificeRow, item.Id, intoSlot: false, ShapeOf);
    }
}
