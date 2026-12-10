using System.Collections.Concurrent;
using GameServer.Core;
using GameServer.Core.Protocol.Instance;
using GameServer.Modding;

namespace GameServer.Modules.Ultimatum;

/// <summary>The Trialmaster's own round: the party leaves the map for the Tower of Ordeals and comes back to be paid.</summary>
public sealed partial class UltimatumModule
{
    const string TrialArena = "UltimatumBossArena";
    const int TrialmasterSalt = 0x54524d41;
    // poewiki "The Trialmaster": area level 81 and up, about 3% of the trials that get to their last round.
    const int TrialmasterLevel = 81, TrialmasterPerTenThousand = 300;
    // Server calibration: the pause before he attacks, how long a late or loading member is waited for, and the stay after the fight.
    const double ArenaGrace = 4, ArenaPatience = 15, ArenaLoading = 60, ArenaStay = 5;

    public sealed record ArenaOrigin(ushort Area, ulong Instance, int X, int Y);
    sealed record Outcome(UltimatumRun.Snapshot Run, UltimatumParty.Member[] Party, Item[] Loot);

    // Both live only as long as the gateway: a trial restored without its outcome is a trial its challengers left.
    readonly ConcurrentDictionary<string, Kept> arrivals = new(StringComparer.Ordinal);
    readonly ConcurrentDictionary<(ushort Area, ulong Instance), Outcome> outcomes = new();

    static bool MeetsTrialmaster(Player p, byte level, int seed)
    {
        if (S(p, "map_ultimatum_trialmaster_cannot_spawn") > 0) return false;
        if (S(p, "map_ultimatum_leads_to_boss") > 0) return true;
        long chance = TrialmasterPerTenThousand * Math.Max(0L, 100L + S(p, "map_ultimatum_trialmaster_spawn_chance_+%")) / 100;
        return level >= TrialmasterLevel && new Random(seed ^ TrialmasterSalt).Next(10000) < chance;
    }

    /// <summary>Sends the party to the arena. The first one opens it, the others follow into the same instance.</summary>
    bool DepartForArena(Player p, Live live)
    {
        if (!live.Run.BossRound || AreaTransitionCatalog.HashOf(TrialArena) is not ushort hash) return false;
        var members = Challengers(p, live).Where(peer => peer.PlayerLife > 0).OrderBy(peer => peer.Id).ToArray();
        if (members.Length == 0) return false;
        var origin = new ArenaOrigin(p.Layout.Hash, p.InstanceNumber, live.X, live.Y);
        Keep(p, live);
        var saved = live.Snapshot with { Arena = origin, Altar = 0, Runes = null, Members = null, Hazards = null, EffectsAt = null, Ring = 0, RingRadius = 0 };
        if (!live.Run.Depart()) return false;
        outcomes.TryRemove((origin.Area, origin.Instance), out _);
        foreach (var peer in members) arrivals[CharacterName(peer)] = saved;
        Keep(p, live);
        var area = new MapDevice.MapArea(hash, TrialArena, "The Tower of Ordeals", 0) { Level = live.Level };
        PendingTransfer To(Player peer, ulong instance, Action<ControlResponse>? done) => new(hash, instance, instance == 0, AtSpawn: true)
        {
            TransitionType = InstanceTransfer.TransitionMapPortal,
            Map = new MapDevice.Run(CharacterName(peer), area, MapRunOf(peer)?.Mods ?? MapMods.None,
                ReturnTo: new(origin.Area, origin.Instance, origin.X, origin.Y)) { Atlas = false },
            Done = done,
        };
        var leader = members[0];
        _ = leader.Frames.Run(async () =>
        {
            await ReleasePause(leader);
            await ChangeArea(leader, To(leader, 0, response =>
            {
                if (!response.Ok) { _ = leader.Frames.Run(() => StayForBoss(leader, live)); return; }
                foreach (var peer in members.Skip(1))
                    _ = peer.Frames.Run(() => ChangeArea(peer, To(peer, response.Instance, null), "Trialmaster's arena"));
            }), "Trialmaster's arena");
        });
        return true;
    }

    async Task StayForBoss(Player p, Live live)
    {
        await live.Gate.WaitAsync();
        try
        {
            foreach (var member in live.Party.Active) arrivals.TryRemove(member.Name, out _);
            if (stopped || !live.Run.Stay()) return;
            Console.WriteLine("[Ultimatum] the Trialmaster's arena did not open; the round is fought in the map");
            await StartRound(p, live);
            await Publish(p, live);
        }
        finally { live.Gate.Release(); }
    }

    async Task EnterArena(Player p)
    {
        var live = Of(p);
        if (arrivals.TryRemove(CharacterName(p), out var saved) && live is null
            && UltimatumRun.Restore(saved.Run) is { } run)
        {
            var centre = ArenaCentre(p.Layout);
            live = runs.GetValue(p.Instance, _ => new(saved with { X = centre.X, Y = centre.Y }, run));
        }
        if (live is null) return;
        var view = views.GetValue(p, _ => new());
        view.Preview = false;
        view.Settled = false;
        p.Instance.ContentState.TryRemove(PreviewKey(p), out _);
        view.Objects.Clear(); view.Animations.Clear(); view.Arrows = null; view.Gauge = -1; view.Second = -1; view.AltarMaximum = 0; view.AltarState = -1; view.Npc = 0;
        await live.Gate.WaitAsync();
        try
        {
            if (live.ArenaStart == 0) live.ArenaStart = AreaTime(p);
            Keep(p, live);
            await ShowObjectives(p, live);
            await RestoreTrialmaster(p, live.Fight);
            await PlayerOf(p).Send(InstanceRulesets.Attach(InstanceUltimatum.RulesetRow));
            if (live.Run.Current is UltimatumRun.Stage.Building or UltimatumRun.Stage.Fighting) await Present(p, live);
        }
        finally { live.Gate.Release(); }
    }

    static (int X, int Y) ArenaCentre(AreaLayout layout)
    {
        if (layout.Level?.Records is { Count: > 0 } records
            && AreaPopulation.LayoutRoomPoints(records).MonsterPoints.FirstOrDefault(point =>
                point.Name.StartsWith("mapboss", StringComparison.OrdinalIgnoreCase)) is { } boss)
            return layout.Near((boss.X, boss.Y));
        return layout.Near((layout.SpawnX, layout.SpawnY));
    }

    /// <summary>Before the fight, waits for the party; after it, sends whoever stands home.</summary>
    async Task TickArena(Player p, Live live)
    {
        if (Clients(p).MinBy(peer => peer.Id) is not { } driver || !ReferenceEquals(driver, p) || !await live.Gate.WaitAsync(0)) return;
        try
        {
            double now = AreaTime(p);
            if (live.Run.Current == UltimatumRun.Stage.Building)
            {
                if (live.ArenaStart == 0) live.ArenaStart = now;
                double waited = now - live.ArenaStart;
                var here = Challengers(p, live).Select(CharacterName).ToHashSet(StringComparer.Ordinal);
                var absent = live.Party.Active.Where(member => !here.Contains(member.Name)).ToArray();
                bool loading = Challengers(p, live).Any(peer => !views.GetValue(peer, _ => new()).Settled);
                if (waited < (loading ? ArenaLoading : absent.Length == 0 ? ArenaGrace : ArenaPatience)) return;
                foreach (var member in absent)
                {
                    arrivals.TryRemove(member.Name, out _);
                    if (live.Party.Fail(member.Name)) await TrialResult(p, member.Name, won: false);
                }
                if (!live.Party.Any) { await EndFight(p, live); return; }
                foreach (var peer in Challengers(p, live)) await PlayerEffects(peer, live);
                await StartRound(p, live);
                await Publish(p, live);
                return;
            }
            if (live.Run.Current is not (UltimatumRun.Stage.Complete or UltimatumRun.Stage.Failed)) return;
            if (live.ArenaReturn == 0) { live.ArenaReturn = now + ArenaStay; return; }
            if (now < live.ArenaReturn || live.Returning) return;
            live.Returning = true;
            SettleArena(p, live);
            foreach (var peer in Clients(p).ToArray())
                // The dead leave by the resurrection, which sends them to the same place.
                if (peer.PlayerLife > 0) _ = peer.Frames.Run(() => ChangeArea(peer, HomeOf(live.Arena!), "Trialmaster's arena return"));
        }
        finally { live.Gate.Release(); }
    }

    static PendingTransfer HomeOf(ArenaOrigin origin) => new(origin.Area, origin.Instance, false, ArriveAt: (origin.X, origin.Y))
        { TransitionType = InstanceTransfer.TransitionMapPortal };

    /// <summary>Records what the arena's trial came to, with the boss's loot, for the map the party returns to.</summary>
    void SettleArena(Player p, Live live)
    {
        if (live.Arena is not { } origin) return;
        Item[] loot = [];
        if (live.Run.Current == UltimatumRun.Stage.Complete)
        {
            var ground = p.Instance.Ground.All().ToArray();
            loot = [.. ground.Where(entry => p.Instance.Ground.Take(entry.Id) is not null).Select(entry => entry.Item.Item)];
        }
        outcomes[(origin.Area, origin.Instance)] = new(live.Run.Save(), live.Party.Save(), loot);
    }

    /// <summary>The map's trial takes the arena's outcome from the first one back.</summary>
    async Task LandFromArena(Player p, Live live)
    {
        if (live.Run.Current != UltimatumRun.Stage.Away) return;
        if (outcomes.TryRemove((p.Layout.Hash, p.InstanceNumber), out var outcome)
            && UltimatumRun.Restore(outcome.Run) is { } run && UltimatumParty.Restore(outcome.Party) is { } party)
        {
            live.Run = run; live.Party = party;
            Keep(p, live);
            foreach (var item in outcome.Loot)
            {
                var at = p.Layout.Near((live.X + Random.Shared.Next(-6, 7), live.Y + Random.Shared.Next(-6, 7)));
                var ground = new WorldItemObject(at.X, at.Y, item);
                uint id = p.Instance.Ground.Redrop(ground, p, true, null);
                await SendGroundItem(p, id, ground, "Trialmaster loot", justDropped: true);
            }
            return;
        }
        // Back before the fight was decided: this challenger gave it up.
        live.Party.Fail(CharacterName(p));
        if (!live.Party.Any) live.Run.Fail();
        Keep(p, live);
    }
}
