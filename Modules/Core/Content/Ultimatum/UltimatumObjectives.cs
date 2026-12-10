using GameServer.Core;
using GameServer.Core.Protocol.Instance;
using GameServer.Core.World;
using GameServer.Core.Projectiles;

namespace GameServer.Modules.Ultimatum;

public sealed partial class UltimatumModule
{
    const string AltarType = "Metadata/Terrain/Leagues/Ultimatum/Objects/UltimatumChallengeInteractable";
    const string RuneType = "Metadata/Terrain/Leagues/Ultimatum/Objects/CaptureRune";
    static (IReadOnlyList<string> Components, StateMachineData? States) AltarData, RuneData;
    sealed record AltarContact(SpawnedMonster Monster, MonsterAttack Attack, int Generation, double At);

    static void LoadObjectives()
    {
        var types = ClientTables.TableOrNull("object_types");
        var shared = ObjectTypes.SharedStates();
        (IReadOnlyList<string>, StateMachineData?) Read(string path) =>
            types is { Count: > 0 } && types.First("type", path) is { } row
                ? (ObjectTypes.Components(row), ObjectTypes.StateMachine(row, shared)) : ([], null);
        AltarData = Read(AltarType);
        RuneData = Read(RuneType);
    }

    static bool ObjectivesSupported()
    {
        var altar = AltarData; var rune = RuneData;
        return MonsterObject.CanSerializeActor(altar.Components, altar.States is not null)
            && QuestObject.CanSerialize(rune.Components, rune.States is not null);
    }

    static UltimatumObjective.Kind ObjectiveKind(Live live) => live.Run.BossRound ? UltimatumObjective.Kind.Exterminate
        : (UltimatumObjective.Kind)(UltimatumTables.Encounters.FirstOrDefault(e => e.Row == live.Encounter)?.Kind ?? 0);

    /// <summary>Attackers to slay in a defence, and the waves they come in. In a retail recording (2026-12-10) the bar rested only
    /// on forty-seconds; the target here is raised at the owner's wish. A wave is about 18, and the next comes some 8 seconds later. Here one that is nearly dead
    /// brings the next at once, so a strong character does not stand waiting.</summary>
    const int DefenseKills = 60, DefenseWave = 18, DefenseAlive = 40;
    const double DefenseWaveSeconds = 8;

    /// <summary>A kill round's monsters come in waves, the next once the last is nearly dead. The sizes are server data: estimates.</summary>
    const int ExterminateKills = 60, ExterminateWave = 15;
    const double ExterminateWaveSeconds = 6, WaveGapSeconds = 2;

    /// <summary>How long a new monster cannot be hurt, though it already fights: an estimate.</summary>
    const double EmergeSeconds = 0.7;

    /// <summary>How much faster the wave's monsters attack and cast, and walk: server calibration, not a retail value.</summary>
    const int WaveActionSpeed = 40, WaveWalkSpeed = 25;

    static int KillTarget(Player p, Live live) => Math.Clamp((int)(ExterminateKills * Length(live)
        * Math.Max(0L, 100L + S(p, "map_ultimatum_exterminate_encounter_monsters_required_+%")) / 100), 1, 200);

    static int Length(Live live) => live.Trial is null ? 1 : InscribedLength;

    static double WaveSeconds(UltimatumObjective.Kind kind) => kind switch
    {
        UltimatumObjective.Kind.Defense => DefenseWaveSeconds,
        UltimatumObjective.Kind.Exterminate => ExterminateWaveSeconds,
        _ => WaveGapSeconds,
    };

    static bool WaveDue(Live live, double now)
    {
        if (live.Run.BossRound || live.Run.Objective is not { Replenishes: true } objective
            || objective.Unsent(live.Run.Living.Count) == 0) return false;
        return objective.State.Kind switch
        {
            UltimatumObjective.Kind.Defense or UltimatumObjective.Kind.Exterminate => now >= live.NextRefill
                || live.Run.Living.Count <= 3 && now >= live.NextRefill - (WaveSeconds(objective.State.Kind) - WaveGapSeconds),
            _ => now >= live.NextRefill,
        };
    }

    static void Emerge(Player p, Live live, double now)
    {
        foreach (uint id in live.Run.Living)
            if (p.Area.Monsters.TryGetValue(id, out var m) && m.EntranceGrace
                && (!live.Births.TryGetValue(id, out double born) || now < born || now - born >= EmergeSeconds))
                m.EntranceGrace = false;
    }

    static UltimatumObjective MakeObjective(Player p, Live live, UltimatumObjective.Kind kind, int count)
    {
        // Duration, capture count and altar life are server calibration, not values exported by the retail server.
        if (kind == UltimatumObjective.Kind.Survival)
            // The wiki gives 15 seconds. A retail recording (2026-12-10) has 11.9 in round 7 and 12.8 in round 8, which are
            // 15 and 16 under the Atlas's 20% reduction; which of its passives were taken is not known: an estimate.
            return new(kind, Math.Clamp(Math.Max(15, 9 + live.Run.Completed) * Length(live) * (1 + S(p, "map_ultimatum_survival_encounter_time_+%") / 100d), 1, 3600));
        if (kind == UltimatumObjective.Kind.Defense)
        {
            long life = (Monsters.BaseLife(UltimatumTables.Monsters[0], live.Level) ?? 100) * 50L;
            life = Math.Clamp(life * Math.Max(1L, 100L + S(p, "map_ultimatum_defense_encounter_altar_life_+%")) / 100, 1, int.MaxValue);
            return new(kind, DefenseKills * Length(live), (uint)life);
        }
        if (kind != UltimatumObjective.Kind.Conquer) return new(kind, count);
        // A retail recording (2026-12-10): two circles in rounds 1 to 3, three in 4 to 6. Later rounds go on from that: UNVERIFIED.
        int circles = live.Trial is not null ? InscribedCircles : Math.Min(5, 2 + live.Run.Completed / 3);
        var cells = new List<UltimatumObjective.Circle>();
        double circleRadius = Math.Clamp(CircleBaseRadius * (1 + S(p, "map_ultimatum_conquer_encounter_radius_+%") / 100d), 1, 60);
        // Each round rolls new places: the whole circle inside the ring, clear of the others, and on open ground.
        var spots = CircleSpots(p, live, circleRadius);
        var random = new Random(unchecked(live.Run.Seed ^ (live.Run.Completed + 1) * 7919));
        for (int i = 0; i < circles; i++)
        {
            double Gap((int X, int Y, double Open) spot) =>
                cells.Count == 0 ? double.MaxValue : cells.Min(c => Distance((spot.X, spot.Y), (c.X, c.Y)));
            (int X, int Y, double Open)[] fit = [];
            foreach (double apart in new[] { 2, 1.5, 1 })
                foreach (double open in new[] { .95, .85, .75, .65, .5 })
                    if (fit.Length == 0) fit = [.. spots.Where(spot => spot.Open >= open && Gap(spot) >= circleRadius * apart)];
            var at = fit.Length > 0 ? fit[random.Next(fit.Length)]
                : spots.Count > 0 ? spots.MaxBy(spot => spot.Open + Math.Min(1, Gap(spot) / (circleRadius * 2)))
                : (live.X, live.Y, 0);
            cells.Add(new(at.X, at.Y));
        }
        // The same recording's bar takes 3 seconds a circle.
        return new(kind, 3, circleRadius: circleRadius,
            circles: [.. cells]);
    }

    /// <summary>Where a circle can stand: cells a challenger can walk to without leaving the ring, with the share of the
    /// circle round each that can be walked to as well.</summary>
    static List<(int X, int Y, double Open)> CircleSpots(Player p, Live live, double circleRadius)
    {
        int radius = Radius(p, live), side = radius * 2 + 1;
        double limit = Math.Max(0, radius - circleRadius);
        var reached = new bool[side * side];
        var queue = new Queue<(int X, int Y)>();
        void Visit(int x, int y, bool start = false)
        {
            if (x * x + y * y > radius * radius) return;
            int index = (y + radius) * side + x + radius;
            if (reached[index] || !start && !p.Layout.WalkableFor(live.X + x, live.Y + y, 2)) return;
            reached[index] = true; queue.Enqueue((x, y));
        }
        // The altar itself may block its own cell, so the walk starts where a challenger already stands.
        double now = AreaTime(p);
        foreach (var peer in Challengers(p, live).Where(peer => peer.PlayerLife > 0))
        {
            var here = peer.Walk.Position(now);
            Visit(here.X - live.X, here.Y - live.Y, start: true);
        }
        if (queue.Count == 0)
        {
            var near = p.Layout.Near((live.X, live.Y));
            Visit(near.X - live.X, near.Y - live.Y, start: true);
        }
        while (queue.TryDequeue(out var cell))
            for (int dy = -1; dy <= 1; dy++)
                for (int dx = -1; dx <= 1; dx++)
                    if (dx != 0 || dy != 0) Visit(cell.X + dx, cell.Y + dy);
        bool Reached(int x, int y) => Math.Abs(x) <= radius && Math.Abs(y) <= radius && reached[(y + radius) * side + x + radius];
        var spots = new List<(int, int, double)>();
        int reach = (int)circleRadius;
        for (int y = -radius; y <= radius; y += 2)
            for (int x = -radius; x <= radius; x += 2)
            {
                if (x * x + y * y > limit * limit || !Reached(x, y)) continue;
                int open = 0, all = 0;
                for (int dy = -reach; dy <= reach; dy += 2)
                    for (int dx = -reach; dx <= reach; dx += 2)
                    {
                        if (dx * dx + dy * dy > circleRadius * circleRadius) continue;
                        all++;
                        if (Reached(x + dx, y + dy)) open++;
                    }
                spots.Add((live.X + x, live.Y + y, all == 0 ? 0 : (double)open / all));
            }
        return spots;
    }

    async Task ResetObjectives(Player p, Live live)
    {
        foreach (uint id in live.Runes)
        {
            foreach (var peer in Clients(p)) if (views.TryGetValue(peer, out var view))
                { view.Objects.Remove(id); view.Animations.Remove(id); view.Fading.Remove(id); }
            await SendWorldRemoval(p, id, "Ultimatum previous rune");
        }
        live.Runes = []; live.Contacts.Clear(); live.Batches = 0; live.Outside.Clear();
    }

    async Task ShowAllObjectives(Player p, Live live)
    {
        foreach (var peer in Clients(p)) await ShowObjectives(peer, live);
    }

    async Task ShowObjectives(Player p, Live live)
    {
        var previous = Program.ViewOf.Value;
        Program.ViewOf.Value = p;
        try { await ShowObjectiveView(p, live); }
        finally { Program.ViewOf.Value = previous; }
    }

    static int NpcAreaState(Live live) => live.Run.Current switch
    {
        UltimatumRun.Stage.Building or UltimatumRun.Stage.Fighting => 3,
        UltimatumRun.Stage.Complete => 4,
        UltimatumRun.Stage.Failed or UltimatumRun.Stage.Claimed => 5,
        _ => 2,
    };

    static StateMachineData? NpcStates(NpcCatalog.Npc npc, Live live) => npc.StateMachine?
        .Set("in_area", NpcAreaState(live))
        .Set("defeated_boss", live.Run.HasBoss && live.Run.Completed == live.Run.Limit ? 1 : 0);

    async Task ShowObjectiveView(Player p, Live live)
    {
        var view = views.GetValue(p, _ => new());
        int npcState = NpcAreaState(live) + (live.Run.HasBoss && live.Run.Completed == live.Run.Limit ? 16 : 0);
        if (view.Npc != 0 && view.NpcState != npcState && Npcs.Find(UltimatumTables.Trialmaster) is { } npc
            && NpcStates(npc, live) is { } npcStates && npc.Components?.ToList().IndexOf("StateMachine") is >= 0 and var component)
        {
            await SendWorldRecord(p, view.Npc, InstanceEntities.StateMachineUpdate(view.Npc, (byte)component, npcStates), null);
            view.NpcState = npcState;
        }
        await ShowRing(p, live, view);
        var altarType = AltarData;
        if (altarType.States is null) return;
        if (live.Altar == 0) { live.Altar = p.TakeObjectId(); Keep(p, live); }
        var objective = live.Run.Objective;
        bool fighting = live.Run.Current == UltimatumRun.Stage.Fighting;
        bool failed = live.Run.Current == UltimatumRun.Stage.Failed;
        bool terminal = failed || live.Run.Current == UltimatumRun.Stage.Claimed;
        uint life = objective?.State.Kind == UltimatumObjective.Kind.Defense ? objective.State.AltarLife : 1;
        uint maximum = objective?.State.Kind == UltimatumObjective.Kind.Defense ? objective.State.AltarMaximum : 1;
        int damaged = life == 0 ? 3 : life * 3L <= maximum ? 2 : life * 3L <= maximum * 2L ? 1 : 0;
        var states = altarType.States.Set("encounter_started", live.Run.Current == UltimatumRun.Stage.Waiting ? 0 : 1)
            .Set("encounter_finished", terminal ? failed ? 2 : 1 : 0).Set("damaged", damaged)
            .Set("show_minimap_icon", terminal ? 0 : 1);
        int state = (live.Run.Current == UltimatumRun.Stage.Waiting ? 0 : 1) + (terminal ? failed ? 4 : 2 : 0) + damaged * 8;
        if (view.Objects.Add(live.Altar) && !p.Connection.WorldOutput.Has(live.Altar))
        {
            var body = new MonsterObject(live.X, live.Y, Math.Max(1u, life), altarType.Components,
                StateMachine: states, Team: 0, Stats: [(Stat.MaximumLife, (int)maximum), (Stat.BaseMaximumLife, (int)maximum)])
                { ObjectFlags = 2 };
            await SendWorldCreate(p, live.Altar, () => InstanceEntities.CreateObject(live.Altar,
                InstanceEntities.ObjectTypeHash(AltarType), body.Blob()), "Ultimatum altar", awaitBirth: false);
        }
        else if (state != view.AltarState) await SendWorldRecord(p, live.Altar, InstanceEntities.StateMachineUpdate(live.Altar,
            (byte)altarType.Components.ToList().IndexOf("StateMachine"), states), null);
        if (view.AltarMaximum != maximum)
            await SendWorldRecord(p, live.Altar, InstanceEntities.StatsUpdate(live.Altar,
                [(Stat.MaximumLife, (int)maximum), (Stat.BaseMaximumLife, (int)maximum)]), null);
        if (view.AltarLife != life) await SendWorldRecord(p, live.Altar, InstanceProtocol.LifeUpdate(live.Altar, life), null);
        view.AltarState = state; view.AltarMaximum = maximum; view.AltarLife = life;

        if (objective?.State.Kind != UltimatumObjective.Kind.Conquer) return;
        var runeType = RuneData;
        if (runeType.States is null) return;
        // Per circle: the capture rune, then its ring and posts, kept after the runes so ResetObjectives removes them all.
        int count = objective.State.Circles.Length, art = 1 + CirclePosts;
        if (live.Runes.Length != count * (1 + art))
        {
            live.Runes = [.. Enumerable.Range(0, count * (1 + art)).Select(_ => p.TakeObjectId())]; Keep(p, live);
        }
        float scale = (float)(objective.State.CircleRadius / RuneModelRadius), ringScale = (float)(objective.State.CircleRadius / CircleRingRadius);
        double now = AreaTime(p);
        for (int i = 0; i < count; i++)
        {
            var circle = objective.State.Circles[i]; uint id = live.Runes[i];
            bool captured = circle.Seconds >= objective.State.Target;
            bool occupied = fighting && !captured && Challengers(p, live).Any(peer =>
                Distance(peer.Walk.Position(now), (circle.X, circle.Y)) <= objective.State.CircleRadius);
            double filled = Math.Clamp(circle.Seconds / objective.State.Target, 0, 1);
            var sm = runeType.States.Set("stage", !fighting ? 4 : captured ? 3 : 1);
            // Pinned rig.amd: koh_charge 2 (1000 ms), koh_end 4, koh_idle 5. The clip's speed drives its
            // particles, so none is ever held at speed 0: an empty circle idles and the charge fills over the target time.
            uint animation = !fighting || captured ? 4u : occupied ? 2u : 5u;
            // A conquered circle plays its end once, then leaves; a client that comes later is never shown it.
            if (captured && view.Fading.TryGetValue(id, out double ends) && now >= ends && view.Objects.Remove(id))
                await SendWorldRemoval(p, id, "Ultimatum circle conquered");
            if (captured && view.Objects.Contains(id)) view.Fading.TryAdd(id, now + CircleFadeSeconds);
            if ((!captured || view.Objects.Contains(id)) && view.Objects.Add(id) && !p.Connection.WorldOutput.Has(id))
            {
                var body = new QuestObject(circle.X, circle.Y, runeType.Components)
                    { Awake = true, StateMachine = sm, Scale = scale };
                await SendWorldCreate(p, id, () => InstanceEntities.CreateObject(id, InstanceEntities.ObjectTypeHash(RuneType), body.Blob()), "Ultimatum capture rune", awaitBirth: false);
            }
            if (view.Objects.Contains(id) && (!view.Animations.TryGetValue(id, out uint prior) || prior != animation))
            {
                await SendWorldRecord(p, id, InstanceEntities.StateMachineUpdate(id,
                    (byte)runeType.Components.ToList().IndexOf("StateMachine"), sm), null);
                await SendWorldRecord(p, id, InstanceProtocol.AnimationUpdate(id, 0, animation,
                    animation == 2 ? (float)(1 / objective.State.Target) : 1), null);
                if (animation == 2 && filled > 0)
                    await SendWorldRecord(p, id, InstanceProtocol.AnimationUpdate(id, 2, speed: (float)filled), null);
                view.Animations[id] = animation;
            }
            for (int part = 0; part < art; part++)
            {
                uint piece = live.Runes[count + i * art + part];
                if (!fighting || captured && view.Fading.TryGetValue(piece, out double over) && now >= over)
                {
                    if (view.Objects.Remove(piece)) await SendWorldRemoval(p, piece, "Ultimatum circle ended");
                    view.Animations.Remove(piece);
                    continue;
                }
                if (captured)
                {
                    // Pinned koh_altar rig.amd: fade_out 1 (1000 ms); the ring's carries the conquered blast and sound.
                    if (view.Objects.Contains(piece) && view.Fading.TryAdd(piece, now + CircleFadeSeconds))
                        await SendWorldRecord(p, piece, InstanceProtocol.AnimationUpdate(piece, 0, 1, 1), null);
                    continue;
                }
                if (view.Objects.Add(piece) && !p.Connection.WorldOutput.Has(piece))
                {
                    double angle = Math.Tau * (part - 1) / CirclePosts;
                    var at = part == 0 ? (circle.X, circle.Y)
                        : (X: circle.X + (int)Math.Round(Math.Cos(angle) * objective.State.CircleRadius),
                           Y: circle.Y + (int)Math.Round(Math.Sin(angle) * objective.State.CircleRadius));
                    var blob = new EffectObject(at.X, at.Y, part == 0 ? CircleRingModel : CirclePostModel)
                        { Flags0 = EffectObject.FixedRotation, Scale = part == 0 ? ringScale : 1 }.Blob();
                    await SendWorldCreate(p, piece, () => InstanceEntities.CreateObject(piece,
                        InstanceEntities.ObjectTypeHash(EffectObject.TypePath), blob), null, wake: true, awaitBirth: false);
                }
                // Pinned koh_altar rig.amd: light_up 3. The posts light in turn as the circle fills.
                if (part > 0 && filled * CirclePosts >= part && view.Animations.TryAdd(piece, 3))
                    await SendWorldRecord(p, piece, InstanceProtocol.AnimationUpdate(piece, 0, 3, 1), null);
            }
        }
    }

    /// <summary>MiscAnimated UltimatumCaptureRuneRing and UltimatumCaptureRuneEdgePoint. A retail
    /// recording shows eight posts.</summary>
    const string CircleRingModel = "Metadata/Effects/Spells/monsters_effects/League_Ultimatum/mechanics/koh_altar_zone01.ao",
        CirclePostModel = "Metadata/Effects/Spells/monsters_effects/League_Ultimatum/mechanics/koh_altar01.ao";
    const int CirclePosts = 8;
    /// <summary>Shorter than the models' 1 s fade_out: at its end they delete themselves on the client.</summary>
    const double CircleFadeSeconds = .6;
    /// <summary>Cells the models span at scale 1: koh_zone.ao draws its 100-unit ring mesh at 2.525 and koh_altar_zone01.ao
    /// its own over 125 units (MiscAnimated), with 250 / 23 units per cell. </summary>
    const double RuneModelRadius = 252.5 * 23 / 250, CircleRingRadius = 125 * 23 / 250d;

    /// <summary>A circle's radius in cells: two retail recordings measure about 30 and 34 against the player's life bar, the second
    /// what the Atlas's 15% makes of 30. An estimate.</summary>
    const double CircleBaseRadius = 30;

    /// <summary>The red ring an Ultimatum outside its own arena is fought in: MiscAnimated UltimatumChallengeRangeIndicator,
    /// drawn over 1090 units at scale 1.</summary>
    const string RingModel = "Metadata/Effects/Spells/monsters_effects/League_Ultimatum/mechanics/arena_limit.ao";
    const double RingModelRadius = 1090 * 23 / 250d;
    /// <summary>How long a challenger may stay outside the ring. Player guides say 4 seconds; the client has no value.</summary>
    const uint RingSeconds = 4;

    async Task ShowRing(Player p, Live live, View view)
    {
        bool shown = live.Arena is null && live.Trial is null && (live.Run.Current is UltimatumRun.Stage.Building or UltimatumRun.Stage.Fighting
            || live.Run.Current == UltimatumRun.Stage.Choosing && live.Run.Completed > 0);
        int radius = shown ? Radius(p, live) : 0;
        if (live.RingRadius != radius)
        {
            live.RingRadius = radius;
            live.Ring = radius > 0 ? p.TakeObjectId() : 0;
            Keep(p, live);
        }
        if (view.Ring != live.Ring)
        {
            if (view.Ring != 0 && view.Objects.Remove(view.Ring)) await SendWorldRemoval(p, view.Ring, "Ultimatum ring ended");
            view.Ring = live.Ring;
        }
        uint id = live.Ring;
        if (id == 0 || !view.Objects.Add(id) || p.Connection.WorldOutput.Has(id)) return;
        var blob = new EffectObject(live.X, live.Y, RingModel)
            { Flags0 = EffectObject.FixedRotation, Scale = (float)(radius / RingModelRadius) }.Blob();
        await SendWorldCreate(p, id, () => InstanceEntities.CreateObject(id,
            InstanceEntities.ObjectTypeHash(EffectObject.TypePath), blob), "Ultimatum ring", wake: true, awaitBirth: false);
    }

    /// <summary>The client's own "Return to the Ring" banner and countdown (0x14069f730); 0 seconds hides it.</summary>
    static Task ReturnToRing(Player p, uint seconds) =>
        PlayerOf(p).Send(InstanceTimers.MissionTimer(InstanceTimers.MissionTimerType.Ultimatum, seconds));

    static float Remaining(Live live) => live.Run.Current == UltimatumRun.Stage.Fighting
        && live.Run.Objective?.State is { Kind: UltimatumObjective.Kind.Survival } s ? (float)Math.Max(0, s.Target - s.Elapsed) : 0;

    /// <summary>S→C 0x164 kind 3 (handler 0x142156c87): the float at instance +0xd7d4, the fill of the round's progress bar
    /// (0x14069ccf0), 0 to 1. The client empties it itself when the choice between rounds begins (0x14175febb).</summary>
    const byte ProgressGauge = 3;

    async Task Progress(Player p, Live live)
    {
        if (live.Total == 0) return;
        var objective = live.Run.Objective;
        var s = objective?.State;
        var view = views.GetValue(p, _ => new());
        if (live.Run.Current == UltimatumRun.Stage.Fighting && objective is not null && view.Gauge != (float)objective.Fraction)
        {
            view.Gauge = (float)objective.Fraction;
            await PlayerOf(p).Send(InstanceHeist.HudGauge(BitConverter.SingleToUInt32Bits(view.Gauge), ProgressGauge));
        }
        // An unchanged list is not repeated: rounds publish four times a second and on every kill.
        (uint X, uint Y)[] arrows = s?.Kind == UltimatumObjective.Kind.Conquer && live.Run.Current == UltimatumRun.Stage.Fighting
            ? [.. s.Circles.Where(c => c.Seconds < s.Target).Select(c => ((uint)c.X, (uint)c.Y))] : [];
        if (view.Arrows is { } sent && sent.SequenceEqual(arrows)) return;
        view.Arrows = arrows;
        await PlayerOf(p).Send(InstanceUltimatum.RuneArrows(arrows));
    }

    async Task PublishProgress(Player p, Live live)
    {
        foreach (var peer in Clients(p))
        {
            await ShowObjectives(peer, live);
            await Progress(peer, live);
            // The client counts the seconds down itself between these.
            var view = views.GetValue(peer, _ => new());
            int second = (int)Remaining(live);
            if (live.Run.Current == UltimatumRun.Stage.Fighting && ObjectiveKind(live) == UltimatumObjective.Kind.Survival && view.Second != second)
            {
                view.Second = second;
                await PlayerOf(peer).Send(InstanceUltimatum.Choices(1, Remaining(live), Voters(live), Finished(live), Rounds(live), false, 255,
                    UltimatumTables.WireRows(live.Run.Active), UltimatumTables.WireRows(live.Run.Offered)));
            }
        }
    }

    /// <summary>Damage comes from a living attacker's ordinary rolled skill contact, never elapsed-time altar decay.</summary>
    public static uint AltarHit(SpawnedMonster source, MonsterAttack attack, UltimatumObjective objective, double now, Random rng)
        => AltarDamage(source, attack, objective, now, rng, launched: false);

    static uint AltarDamage(SpawnedMonster source, MonsterAttack attack, UltimatumObjective objective, double now, Random rng, bool launched)
    {
        if (!launched && (source.Dead || source.Life == 0 || source.FlinchUntil > now || MonsterActionFactor(source, now) <= 0)
            || source.Effects[Stat.CannotDamageUltimatumAltar] != 0
            || objective.State.Kind != UltimatumObjective.Kind.Defense) return 0;
        var rolled = MonsterModHit(source, MonsterTemporaryHit(source, attack.Damage, rng).Roll(rng),
            objective.State.AltarLife, objective.State.AltarMaximum, rng, out _, now: now);
        uint damage = (uint)Math.Clamp(rolled.MinTotal, 0, int.MaxValue);
        objective.Damage(damage);
        return damage;
    }

    async Task Defend(Player p, Live live, double now)
    {
        if (live.Run.Objective is not { } objective) return;
        var altar = (live.X, live.Y);
        foreach (var pair in live.Contacts.ToArray())
        {
            var hit = pair.Value; var m = hit.Monster;
            if (m.Dead || m.Life == 0 || m.ActionGeneration != hit.Generation || !live.Run.Living.Contains(pair.Key))
            { live.Contacts.Remove(pair.Key); continue; }
            if (now < hit.At) continue;
            live.Contacts.Remove(pair.Key);
            if (hit.Attack.Projectile is { } shot)
            {
                LaunchAltarProjectile(p, live, objective, pair.Key, m, hit.Attack, shot, hit.Generation, altar);
                continue;
            }
            if (Distance(m.Walk.Position(now), altar) <= hit.Attack.Range + 5)
                AltarHit(m, hit.Attack, objective, now, p.IncomingHitRandom);
        }
        if (objective.Destroyed) return;
        var players = Challengers(p, live).Where(peer => peer.PlayerLife > 0 && !InGracePeriod(peer)).ToArray();
        foreach (uint id in live.Run.Living)
        {
            if (!p.Area.Monsters.TryGetValue(id, out var m) || m.Dead || m.Life == 0
                || m.Attack is null || now < m.BusyUntil || now < m.FlinchUntil || MonsterActionFactor(m, now) <= 0
                || live.Contacts.ContainsKey(id)) continue;
            var here = m.Walk.Position(now);
            var target = m.TauntedUntil > now ? players.FirstOrDefault(peer => peer.Id == m.TauntingPlayerId) : null;
            target ??= players.MinBy(peer => Distance(here, peer.Walk.Position(now)));
            bool taunted = target is not null && m.TauntedUntil > now && m.TauntingPlayerId == target.Id;
            bool playerTarget = target is not null && (taunted || m.Effects[Stat.CannotDamageUltimatumAltar] != 0
                || Distance(here, target.Walk.Position(now)) < Distance(here, altar));
            var aim = playerTarget ? target!.Walk.Position(now) : altar;
            var attack = BossKits.Choose(m, now, Distance(here, aim), a => playerTarget
                || a.Use is null && a.Summon is null && a.Trap is null && a.Storm is null && a.Strike is null) ?? m.Attack;
            if (Distance(here, aim) > attack.Range + (playerTarget ? 0 : 3))
            {
                if (m.Walk.MovementBlocked(now) || now < m.Walk.ArrivesAt && m.LastTarget == aim) continue;
                double d = Distance(here, aim), fraction = Math.Max(1, attack.Range - 1) / d;
                var to = p.Layout.Near(((int)(aim.X + (here.X - aim.X) * fraction), (int)(aim.Y + (here.Y - aim.Y) * fraction)));
                m.LastTarget = aim; m.ActionGeneration++; m.Walk.Order(to.X, to.Y, now);
                await SendWorldRecord(p, id, InstanceProtocol.ActionStarted(id, here.X, here.Y, to.X, to.Y,
                    0x2909, m.NextSequence(), p.MonsterOrderFlags), "Ultimatum defender chase");
                continue;
            }
            int generation = ++m.ActionGeneration;
            BossKits.Consume(m, attack, now);
            m.Walk.StopAt(now); m.LastTarget = null;
            double seconds = attack.Seconds / MonsterActionFactor(m, now);
            m.BusyUntil = now + seconds;
            if (playerTarget) { _ = MonsterSwing(target!, id, m, generation, use: attack); continue; }
            live.Contacts[id] = new(m, attack, generation, now + seconds * (attack.Release?.Fraction ?? .5));
            await SendWorldRecord(p, id, InstanceProtocol.ActionStarted(id, here.X, here.Y, live.X, live.Y,
                attack.SkillId, m.NextSequence(), p.MonsterOrderFlags, targetObjectId: live.Altar), "Ultimatum altar attack");
        }
    }

    void LaunchAltarProjectile(Player p, Live live, UltimatumObjective objective, uint id, SpawnedMonster body,
        MonsterAttack attack, SkillCatalog.MonsterProjectileInfo projectile, int generation, (int X, int Y) altar)
    {
        var session = ProjectilesFor(p);
        session.Advance();
        session.Schedule(session.Runtime.Now,
            () => !stopped && ReferenceEquals(live.Run.Objective, objective) && MonsterActionCurrent(p, id, body, generation),
            () =>
            {
                var use = MonsterProjectileUse(session, id, body, attack, projectile, generation,
                    orderedAim: altar, sequence: body.Sequence);
                var offense = (HostileProjectileOffense)use.Payload!;
                var ground = offense.OnEnd;
                return use with
                {
                    Profile = projectile.Lobbed ? use.Profile : use.Profile with
                    { Range = (use.Aim - use.Origin).Length, Chain = 0, TerrainChainChance = 0 },
                    Payload = offense with { OnEnd = async at =>
                    {
                        if (ground is not null) await ground(at);
                        double radius = projectile.Lobbed ? Math.Max(1, projectile.AreaRadius > 0 ? projectile.AreaRadius : MonsterMortarRadius())
                            : Math.Max(3, projectile.CollisionRadius);
                        if (Distance(at, altar) > radius) return;
                        await SendWorldRecord(p, live.Altar, [], null, atGate: () =>
                        {
                            if (!stopped && live.Run.Current == UltimatumRun.Stage.Fighting && ReferenceEquals(live.Run.Objective, objective))
                            { AltarDamage(body, attack, objective, AreaTime(p), p.IncomingHitRandom, launched: true); Keep(p, live); }
                            return null;
                        });
                    } },
                };
            });
    }
}
