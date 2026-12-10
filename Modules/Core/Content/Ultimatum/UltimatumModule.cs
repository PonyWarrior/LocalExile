using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using GameServer.Core;
using GameServer.Core.Protocol.Instance;
using GameServer.Modding;

namespace GameServer.Modules.Ultimatum;

/// <summary>An instance-owned trial. The native choice packet is the only way to accept the next round.</summary>
public sealed partial class UltimatumModule : IModule
{
    const string StateKey = "Ultimatum/Trial";
    // S>C 0x7b kind 0x3a opens the choice window (0x14216ae60); its first u32 delays it in milliseconds.
    const byte ChoiceUi = 0x3a;
    // A pick sent in 0x16f locks the client's other choices for the rest of the scene (+0x1f0, 0x140cc36b2).
    const byte NoPick = 255;
    const uint NoInventory = uint.MaxValue; // 0x16d: no inventory.
    const uint PreviewInventory = 0x554c, EarnedInventory = 0x554d, OtherEarnedInventory = 0x554e;
    static string PreviewKey(Player p) => $"Ultimatum/Preview/{p.Id}";
    readonly ConditionalWeakTable<InstanceState, Live> runs = new();
    readonly ConditionalWeakTable<Player, View> views = new();
    volatile bool stopped;

    sealed class View
    {
        public uint Npc, AltarMaximum, AltarLife, Ring, Earned;
        public int AltarState = -1, NpcState = -1;
        public bool Preview, ApproachShouted, Settled, Offered;
        public int Window = -1;
        public readonly HashSet<uint> Objects = [];
        public (uint X, uint Y)[]? Arrows;
        public float Gauge = -1;
        public int Second = -1;
        public readonly Dictionary<uint, uint> Animations = [];
        public readonly Dictionary<uint, double> Fading = [];
        public ushort[] Effects = [];
        public int DynamicPhase = -1;
        public readonly HashSet<ushort> Buffs = [];
    }
    sealed class Live(Kept saved, UltimatumRun run)
    {
        public readonly SemaphoreSlim Gate = new(1);
        public UltimatumRun Run = run;
        public readonly ArenaOrigin? Arena = saved.Arena;
        public InscribedTrial? Trial = saved.Inscribed;
        public double ArenaStart, ArenaReturn;
        public bool Returning;
        public UltimatumParty Party = saved.Party is { } party ? UltimatumParty.Restore(party)!
            : LegacyParty(saved, run);
        public readonly Dictionary<string, double> Outside = new(StringComparer.Ordinal);
        public readonly List<Rune> Hazards = [.. saved.Hazards ?? []];
        public readonly List<Totem> Totems = [.. saved.Totems ?? []];
        public readonly List<TotemEffect> TotemEffects = [.. saved.TotemEffects ?? []];
        public readonly List<Daemon> Daemons = [.. saved.Daemons ?? []];
        public readonly Dictionary<ushort, double> DaemonNext = saved.DaemonNext ?? [];
        public double NextDaemonEffects;
        public readonly HashSet<uint> Raised = [.. saved.Raised ?? []];
        public readonly List<DaemonCast> DaemonCasts = [.. saved.DaemonCasts ?? []];
        public readonly List<BladeGround> BladeBlood = [.. saved.BladeBlood ?? []];
        public readonly Dictionary<uint, double> Births = saved.Births ?? [];
        public double NextEscalation, NextLootSave;
        public List<HeldItem>? Loot;
        public bool LootChanged;
        TrialmasterFight? fight;
        public TrialmasterFight Fight => Volatile.Read(ref fight)
            ?? LazyInitializer.EnsureInitialized(ref fight, () => new TrialmasterFight((X, Y), Level, Snapshot.Boss, this));
        public TrialmasterState? Boss { get => Fight.Boss; set => Fight.Boss = value; }
        public readonly string Owner = saved.Owner;
        public readonly int X = saved.X, Y = saved.Y;
        public readonly byte Level = saved.Level, Encounter = saved.Encounter;
        public CharacterSaves.SavedItem Preview = saved.Preview;
        public readonly ConcurrentDictionary<uint, byte> Members = new((saved.Members ?? [])
            .Select(id => new KeyValuePair<uint, byte>(id, 0)));
        public volatile Kept Snapshot = saved;
        public int Total = saved.Total;

        public readonly Dictionary<ushort, double> EffectsAt = saved.EffectsAt ?? [];
        public readonly UltimatumDecisionClock Decision = new(saved.ChoiceSeconds ?? UltimatumDecisionClock.Duration);
        public long ChoiceTick = System.Diagnostics.Stopwatch.GetTimestamp();
        public int PublishedChoiceSecond = -1;

        public double LastTick = -1, NextProgress, NextRefill;
        public int Batches;
        public uint Altar = saved.Altar;
        public uint[] Runes = saved.Runes ?? [];
        public uint Ring = saved.Ring;
        public int RingRadius = saved.RingRadius;
        public readonly Dictionary<uint, AltarContact> Contacts = [];
        public double NextAuras, NextCorpses;
        public readonly Dictionary<uint, double> Fallen = [];
        public readonly Dictionary<uint, EnemyAuraRecipient> EnemyAuras = [];
    }
    sealed record Kept(string Owner, int X, int Y, byte Level, byte Encounter, int Total,
        CharacterSaves.SavedItem Preview, UltimatumRun.Snapshot Run, uint[]? Members = null,
        uint Altar = 0, uint[]? Runes = null, UltimatumParty.Member[]? Party = null, Rune[]? Hazards = null,
        Dictionary<ushort, double>? EffectsAt = null, double? ChoiceSeconds = null,
        Totem[]? Totems = null, TotemEffect[]? TotemEffects = null, Daemon[]? Daemons = null,
        Dictionary<ushort, double>? DaemonNext = null, uint[]? Raised = null,
        DaemonCast[]? DaemonCasts = null, BladeGround[]? BladeBlood = null, Dictionary<uint, double>? Births = null,
        TrialmasterState? Boss = null, ArenaOrigin? Arena = null, uint Ring = 0, int RingRadius = 0,
        InscribedTrial? Inscribed = null);
    sealed class Cleanup(Action action) : IDisposable { public void Dispose() => action(); }

    public void Load(IModuleContext module)
    {
        UltimatumTables.LoadData();
        LoadScarabs();
        LoadObjectives();
        string id = module.Manifest.Id;
        bossPause = $"Ultimatum/Trialmaster/{module.Lifetime.Generation}";
        module.Lifetime.Own(new Cleanup(() =>
        {
            stopped = true;
            foreach (var entry in views) ClearPlayerEffects(entry.Key);
            foreach (var entry in runs)
            {
                SaveLoot(entry.Key, entry.Value);
                if (InGame.Keys.FirstOrDefault(p => ReferenceEquals(p.Instance, entry.Key) && !p.Closed) is { } peer)
                {
                    ClearEnemyAuras(peer, entry.Value); ClearTotemEffects(peer, entry.Value); ClearDaemonEffects(peer);
                    ClearMonsterEffects(peer, entry.Value);
                    _ = peer.Frames.Run(() => ReleasePause(peer));
                }
                else Unfreeze(entry.Key);
                StopTrialmaster(entry.Key, entry.Value.Fight);
            }
            foreach (var (instance, fight) in standaloneTrialmasters)
                StopTrialmaster(instance, fight);
            standaloneTrialmasters.Clear();
            runs.Clear(); views.Clear();
        }));
        GameEvents.ScriptedMonster.Add(id, StandaloneTrialmasterPlan);
        GameEvents.AreaTick.Add(id, GameEvents.InArea(StandaloneTrialmasterArea, TickStandaloneTrialmaster));
        GameEvents.AreaPopulated.Add(id, area => Place(module, area));
        // The choice window joins the ruleset's listeners while the scene loads (0x14068c5a1): one attached later leaves it empty.
        GameEvents.AreaRuleset.Add(id, p => p.Layout.Id == TrialArena || Inscribed(p) || p.Instance.ContentState.ContainsKey(StateKey)
            || CanPlace(p) && Rolls(p, AreaPopulation.PopulationSeed(p.Layout.Hash, p.Seed)) ? (InstanceUltimatum.RulesetRow, null) : null);
        GameEvents.PlayerEntered.Add(id, Enter);
        GameEvents.AreaHeader.Add(id, InscribedHeader);
        GameEvents.InventoryRefusal.Add(id, (p, row, _) => SacrificeRefusal(p, row));
        GameEvents.MapOpening.Add(id, OpenInscribed);
        // The paused driver calls outside the area's frame, which alone may change the area's state or its clock.
        GameEvents.PausedTick.Add(id, p => p.Frames.Run(async () =>
        {
            var fight = p.Layout.Id == StandaloneTrialmasterArea ? StandaloneTrialmaster(p) : Of(p)?.Fight;
            if (fight is null || !(fight.Trial?.Run.Current == UltimatumRun.Stage.Choosing || fight.Boss?.FreezeSeconds > 0)
                || !await fight.Gate.WaitAsync(0)) return;
            try
            {
                if (fight.Boss?.FreezeSeconds > 0) await TickFrozenBoss(p, fight);
                else if (fight.Trial is { } live) await TickDecision(p, live);
            }
            finally { fight.Gate.Release(); }
        }));
        // The first player frame can bind its tick before population has placed the trial.
        GameEvents.AreaTick.Add(id, p => p.Layout.Id == TrialArena || Inscribed(p) || p.Instance.ContentState.ContainsKey(StateKey) || CanPlace(p)
            ? (player, _) => Tick(player) : null);
        GameEvents.NpcTalk.Add(id, Talk);
        GameEvents.NpcUsesLeagueFlags.Add(id, (_, npc) => npc.Id == UltimatumTables.Trialmaster);
        GameEvents.ObjectUse.Add(id, TakeBossCurrency);
        GameEvents.MonsterKilled.Add(id, Killed);
        GameEvents.Drops.Add(id, HoldLoot);
        // The wraith's dash clip carries seven events, five of them for its trailing images: only the closing cleave casts the nova.
        module.Lifetime.Own(MonsterKitHooks.AddComboBindings((_, parent) => parent >= 0
            && parent == Program.Skills.EffectRow("EmptyActionDashWraith") && Program.Skills.EffectRow("GSWraithIceNova") is >= 0 and var nova
                ? [new("cleave", nova)] : null));
        GameEvents.HitReceived.Add(id, ReceiveRuin);
        GameEvents.Packet(InstanceUltimatum.ChoiceId).Add(id, Choose);
        GameEvents.Packet(SceneEnteredId).Add(id, SceneEntered);
        GameEvents.Packet(InstanceUltimatum.WithdrawId).Add(id, Withdraw);
        module.Lifetime.Own(MonsterModEffects.HandOverMore(
            [Stat.Of("ultimatum_monster_life_+%_final")], [Stat.Of("ultimatum_monster_damage_+%_final")], []));
        // An area whose last player has gone runs its work only while its clock does: a hold left behind would keep the
        // connection from ever ending, and its character from entering again.
        GameEvents.TransientClosing.Add(id, p => { if (p.Instance is { } instance) Unfreeze(instance); });
        foreach (var gone in InGame.Keys.Where(p => p.Closed && p.Instance is not null)) Unfreeze(gone.Instance!);
        GameEvents.PlayerDied.Add(id, (p, _) => Fail(p, deferIfBusy: true));
        GameEvents.PlayerLeaving.Add(id, async (p, _) =>
        {
            ReturnSacrifice(p);
            ClearPlayerEffects(p); visibleTimeStopMarkers.Remove(p);
            await ClearGroundRecipient(p); await Fail(p);
            await LeaveStandaloneTrialmaster(p);
        });
        GameEvents.StateBuilding.Add(id, Describe);
        GameEvents.MapOpening.Add(id, request =>
        {
            if (request.Opening is not { } opening || request.Campaign || !MapDevices.IsMapArea(opening.Area.Hash16)
                || Npcs.Find(UltimatumTables.Trialmaster) is not { Supported: true }
                || UltimatumTables.Monsters.Count == 0 || UltimatumTables.MonsterChoices.Count < 3) return;
            bool containsTrial = opening.Mods.Get(Stat.Of("map_area_contains_ultimatum")) > 0;
            if (!containsTrial && !request.ContentWarnings.Any(w => w.Content == "Ultimatum")) return;
            request.HandledContent.Add("Ultimatum");
            if (opening.Mods.Get(Stat.Of("map_nuke_everything")) != 0
                || opening.Mods.Get(Stat.Of("atlas_keystone_no_extra_content")) != 0
                || (opening.Mods.Get(Stat.Of("map_disable_leagues")) & (1 << 24)) != 0)
                request.ContentWarnings.Add(("Ultimatum.Disabled", $"area={opening.Area.Id} content=Ultimatum: map rules block the trial"));
            else if (containsTrial)
                module.Log("Ultimatum: four objectives, party decisions, player modifiers, daemon hazards, Trialmaster and Inscription rewards enabled; encounter timing and reward weights use local calibration");
        });
    }

    Live? Of(Player p)
    {
        if (stopped || p.Instance is not { } instance) return null;
        return runs.TryGetValue(instance, out var run) ? run : Restore(instance);
    }

    Live? Restore(InstanceState instance)
    {
        if (!instance.ContentState.TryGetValue(StateKey, out string? json)) return null;
        Kept? saved;
        try { saved = JsonSerializer.Deserialize<Kept>(json); }
        catch (JsonException) { return null; }
        if (saved is null || UltimatumRun.Restore(saved.Run) is not { } restored
            || saved.Party is { } party && UltimatumParty.Restore(party) is null) return null;
        // A generation interrupted before its complete wave was recorded must never pay that wave.
        restored.CancelBuild();
        return runs.GetValue(instance, _ => new(saved, restored));
    }

    static IReadOnlyDictionary<uint, int> Stats(Player p) => p.Instance.KeptAreaStats ?? AreaLeagueStats(p);
    static int S(Player p, string id) => Stats(p).GetValueOrDefault(Stat.Of(id));
    static bool FaridunModifiers(Player p) => Stats(p).GetValueOrDefault(Stat.MapUltimatumFaridunSpecialModifiersEnabled) > 0;
    static bool ReadyClient(Player peer, InstanceState instance) =>
        peer.HasClient && peer.Connection.PlayerSent && !peer.Closed && !peer.LeavingArea
        && ReferenceEquals(peer.Instance, instance);

    static IEnumerable<Player> Clients(Player p)
    {
        var instance = p.Instance;
        if (ReadyClient(p, instance) && instance.Player(p.Id) is not null) yield return p;
        foreach (var peer in instance.PlayersExcept(p.Id))
            if (ReadyClient(peer, instance)) yield return peer;
    }
    static bool Owner(Player p, Live run) => CharacterName(p) == run.Owner;
    static bool Active(Player p, Live live) => live.Party.Find(CharacterName(p))?.Status == UltimatumParty.Status.Active;
    static IEnumerable<Player> Challengers(Player p, Live live) => Clients(p).Where(peer => Active(peer, live));
    static UltimatumParty LegacyParty(Kept saved, UltimatumRun run)
    {
        var party = new UltimatumParty();
        if (run.Current != UltimatumRun.Stage.Waiting)
        {
            party.Join(saved.Owner, saved.Preview, run.Rewards);
            if (run.Current is UltimatumRun.Stage.Failed or UltimatumRun.Stage.Claimed) party.Fail(saved.Owner);
        }
        return party;
    }
    const string PauseOwner = "Ultimatum/Choice";
    /// <summary>Time stands still between rounds. Before the first one the trial has not begun, and the area may hold
    /// monsters still: a stopped world there only holds its players fast.</summary>
    static bool TimeStopped(Live live) => live.Run is { Current: UltimatumRun.Stage.Choosing, Completed: > 0 } && live.Party.Any;

    static Task Pause(Player p, Live live) => SetModulePause(p, PauseOwner, TimeStopped(live));

    /// <summary>Drops this module's holds on an area nobody is in any more, and starts its clock unless something else holds it.</summary>
    void Unfreeze(InstanceState instance)
    {
        if (instance.PlayersExcept(0).Any(p => !p.Closed && !p.LeavingArea)) return;
        var world = instance.World;
        if (!world.HasModulePause) return;
        world.SetModulePauseHold(PauseOwner, false);
        world.SetModulePauseHold(bossPause, false);
        if (!world.HasModulePause && world.PausedBy is not { Closed: false } && !world.Clock.IsRunning) world.Clock.Start();
    }

    static async Task ReleasePause(Player p)
    {
        try { await SetModulePause(p, PauseOwner, false); }
        catch (Exception e) when (e is IOException or ObjectDisposedException) { }
    }

    async Task SayTrialmaster(Player p, (ushort NpcRow, ushort AudioRow)? line, string label)
    {
        if (line is not var (npcRow, audioRow) || !p.HasClient || p.Closed || p.LeavingArea || !p.Connection.PlayerSent) return;
        uint npcId = views.TryGetValue(p, out var view) ? view.Npc : 0;
        if (npcId == 0)
            lock (p.Npcs) npcId = p.Npcs.FirstOrDefault(e => e.Value.Npc.Id == UltimatumTables.Trialmaster).Key;
        if (npcId == 0) return;
        try
        {
            await PlayerOf(p).Send(InstanceNpcs.TextAudio(npcId, npcRow, audioRow),
                $"0x01c7 Trialmaster {label} (NPCs {npcRow}, NPCTextAudio {audioRow})");
        }
        catch (Exception e) when (e is IOException or ObjectDisposedException) { }
    }

    Task Greet(Player p, View view)
    {
        if (view.ApproachShouted || view.Npc == 0) return Task.CompletedTask;
        view.ApproachShouted = true;
        var history = TrialmasterHistory.For(CharacterName(p));
        return SayTrialmaster(p, UltimatumTables.PickTrialmasterAudio("ApproachShout", history.Streak, history.WithdrawnRound), "approach shout");
    }

    Task TrialResult(Player p, string character, bool won)
    {
        int previous = TrialmasterHistory.Finish(character, won);
        var peer = Clients(p).FirstOrDefault(c => CharacterName(c) == character);
        string result = won ? "PlayerWon" : "PlayerLost";
        return peer is null ? Task.CompletedTask : SayTrialmaster(peer, UltimatumTables.PickTrialmasterAudio(result, previous), result);
    }

    const int NaturalRollSalt = 0x554c544e;

    /// <summary>Whether the area may hold the trial: forced by its map stats, or a map that rolls random league content
    /// (no boss arena, vault or unique map), where <see cref="Rolls"/> decides. The tick binds on this, before population.</summary>
    static bool CanPlace(Player p) => MapDevices.IsMapArea(p.Layout.Hash) && S(p, "map_nuke_everything") == 0
        && S(p, "atlas_keystone_no_extra_content") == 0 && (S(p, "map_disable_leagues") & (1 << LeagueChances.Ultimatum)) == 0
        && (S(p, "map_area_contains_ultimatum") > 0 || AllowsRandomLeagueEncounters(p));

    /// <summary>Whether the trial is placed: forced (<c>map_area_contains_ultimatum</c>), or the natural roll. CoreLeagues
    /// row 24 is one the generator does not roll (+0xa0 set, as Expedition's row 21), so the chance is Expedition's: the
    /// area's WorldAreaLeagueChances chance (+116; the Ruthless row in a HardMode league), the map's league stats, then
    /// the row's own stats. The row's disable stat holds unless its chance +% stat is above 0.</summary>
    static bool Rolls(Player p, int seed)
    {
        if (S(p, "map_area_contains_ultimatum") > 0) return true;
        if (S(p, "map_disable_ultimatum_from_chance") != 0 && S(p, "map_ultimatum_encounter_chance_+%") <= 0) return false;
        int natural = LeagueChances.Current.ChanceOf(p.Layout.Id, LeagueChances.Ultimatum, LeagueFor(p).HardMode).Chance;
        int baseChance = S(p, "map_extra_content_has_no_base_chance_to_spawn") > 0 || natural <= 0 ? 0 : natural;
        long chance = baseChance * Math.Max(0L, 100L + S(p, "map_league_base_chance_+%_final")) / 100
            + S(p, "map_league_content_additional_chance_%") + S(p, "map_ultimatum_encounter_additional_chance_%");
        long multiplier = Math.Max(0L, 100L + S(p, "map_ultimatum_encounter_chance_+%"));
        long percent = Math.Clamp(chance, 0L, 10000L) * Math.Min(multiplier, 10000L) / 100;
        return percent > 0 && (percent >= 100 || new Random(seed ^ NaturalRollSalt).Next(100) < percent);
    }

    async Task Place(IModuleContext module, AreaPopulated area)
    {
        var p = area.Player;
        if (stopped || Inscribed(p) || Of(p) is not null || !CanPlace(p) || !Rolls(p, area.Seed)) return;
        var rng = new Random(area.Seed ^ 0x554c5449);
        if (Npcs.Find(UltimatumTables.Trialmaster) is not { Supported: true }
            || UltimatumTables.Monsters.Count == 0 || UltimatumTables.MonsterChoices.Count < 3) return;
        if (AreaPopulation.EncounterSpot(area, area.Taken, rng) is not { } at) return;
        var run = new UltimatumRun(area.Seed, S(p, "map_ultimatum_lasts_13_rounds") > 0 ? 13 : 10,
            MeetsTrialmaster(p, area.Level, area.Seed));
        var preview = Reward(p, area.Level, 1, rng);
        var encounter = UltimatumTables.PickEncounter(rng, id => S(p, id));
        if (preview is null || encounter is null || !ObjectivesSupported()) return;
        var saved = new Kept(CharacterName(p), at.X, at.Y, area.Level, encounter.Row, 0, CharacterSaves.ToSaved(preview), run.Save());
        var live = runs.GetValue(p.Instance, _ => new(saved, run));
        Keep(p, live);
        module.Log($"Ultimatum placed at ({live.X}, {live.Y}) in {p.Layout.Id}, owner={live.Owner}");
        await Task.CompletedTask;
    }

    static void Keep(Player p, Live live)
    {
        var saved = new Kept(live.Owner, live.X, live.Y, live.Level, live.Encounter, live.Total, live.Preview,
            live.Run.Save(), [.. live.Members.Keys], live.Altar, live.Runes, live.Party.Save(), [.. live.Hazards],
            new(live.EffectsAt), live.Decision.Remaining, [.. live.Totems], [.. live.TotemEffects], [.. live.Daemons], new(live.DaemonNext), [.. live.Raised],
            [.. live.DaemonCasts], [.. live.BladeBlood], new(live.Births), live.Boss, live.Arena, live.Ring, live.RingRadius, live.Trial);
        p.Instance.ContentState[StateKey] = JsonSerializer.Serialize(saved);
        live.Snapshot = saved;
    }

    async Task Enter(Player p)
    {
        if (p.Layout.Id == TrialArena) { await EnterArena(p); return; }
        if (Inscribed(p)) PlaceInscribed(p);
        if (Of(p) is not { } live)
        {
            if (p.Layout.Id == StandaloneTrialmasterArea) await EnterStandaloneTrialmaster(p);
            return;
        }
        if (Npcs.Find(UltimatumTables.Trialmaster) is not { Supported: true } npc) return;
        var view = views.GetValue(p, _ => new());
        // A new scene has a new inventory manager even if restored NPC ids happen to match the previous scene.
        view.Preview = false;
        view.ApproachShouted = false;
        view.Settled = false; view.Offered = false; view.Window = -1;
        p.Instance.ContentState.TryRemove(PreviewKey(p), out _);
        view.Objects.Clear();
        view.Animations.Clear(); view.Arrows = null; view.Gauge = -1; view.Second = -1; view.AltarMaximum = 0; view.AltarState = -1;
        lock (p.Npcs)
            view.Npc = p.Npcs.FirstOrDefault(e => e.Value.Npc.Id == UltimatumTables.Trialmaster).Key;
        if (view.Npc == 0) view.Npc = await SpawnNpc(p, npc with { StateMachine = NpcStates(npc, live) }, live.X, live.Y, 0);
        view.NpcState = -1;
        await live.Gate.WaitAsync();
        try
        {
            await LandFromArena(p, live);
            await Pause(p, live);
            await ShowObjectives(p, live);
            await RestoreTrialmaster(p, live.Fight);
            if (live.Fight.Boss is { FreezeSeconds: > 0 } frozen)
                await PresentTimeStopMarkers(p, frozen.Casts ?? []);
            // Object construction supplies the NPC and altar globals before ClientUltimatum resolves its anchor.
            await PlayerOf(p).Send(InstanceRulesets.Attach(InstanceUltimatum.RulesetRow));
            if (live.Run.Current == UltimatumRun.Stage.Failed) await EndFight(p, live);
            if (live.Run.Current is UltimatumRun.Stage.Choosing or UltimatumRun.Stage.Building
                or UltimatumRun.Stage.Fighting or UltimatumRun.Stage.Complete) await Present(p, live);
        }
        finally { live.Gate.Release(); }
        if (live.Arena is null && live.Run is { Current: UltimatumRun.Stage.Complete, HasBoss: true } && Active(p, live))
            await Decide(p, new(255, true)); // The way back from the arena pays what was earned.
    }

    async Task<bool> Talk(Player p, uint id, SpawnedNpc npc)
    {
        if (npc.Npc.Id != UltimatumTables.Trialmaster || Of(p) is not { } live) return false;
        await live.Gate.WaitAsync();
        try
        {
            if (live.Run.Current == UltimatumRun.Stage.Failed) return true;
            if (live.Run.Current == UltimatumRun.Stage.Claimed)
                return !(Descendancies.Find("Trialmaster") is { } chaos && CanUseBloodlineAltar(p, chaos.Index));
            if (live.Run.Current == UltimatumRun.Stage.Waiting)
            {
                if (p.PlayerLife > 0) await Offer(p, live, views.GetValue(p, _ => new()));
            }
            else if (Active(p, live))
            {
                views.GetValue(p, _ => new()).Window = -1; // Speaking to the Trialmaster opens a closed choice again.
                await Present(p, live);
            }
            return true;
        }
        finally { live.Gate.Release(); }
    }

    /// <summary>Shows the first round's choices to the map's owner, with nothing committed: the trial still waits, the world
    /// runs on, and a player who walks off, dies or leaves has lost nothing.</summary>
    async Task Offer(Player p, Live live, View view)
    {
        await Greet(p, view);
        if (!Owner(p, live)) return;
        view.Offered = true;
        // The client names what it asks for only under the pointer, and has no picture of it (0x140695815).
        if (live.Trial is { } trial && Sacrifice(p, trial.Data, null).Why is { } wanted)
            await PlayerOf(p).Send(InstanceChat.ChatLine(wanted), "Inscribed Ultimatum sacrifice");
        await Present(p, live);
    }

    /// <summary>The owner's first pick: a choice only marked is shown back, a confirmed one opens the trial for the living
    /// players near its altar.</summary>
    async Task<bool> Begin(Player p, Live live, View view, InstanceUltimatum.Choice choice)
    {
        if (!view.Offered || !Owner(p, live) || choice.Index >= FirstOffers(p, live).Count) return false;
        if (!choice.Confirmed) return false; // The client marks its own pick.
        foreach (var peer in Clients(p).Prepend(p).Distinct().Where(peer => peer.PlayerLife > 0
            && (ReferenceEquals(peer, p)
                || Distance(peer.Walk.Position(AreaTime(peer)), (live.X, live.Y)) <= Radius(p, live))).Take(6))
            if (FirstReward(peer, live) is { } preview)
                live.Party.Join(CharacterName(peer), CharacterSaves.ToSaved(preview));
        if (!Active(p, live)) return false;
        live.Run.Open(live.Encounter, FaridunModifiers(p));
        BeginDecision(live);
        return true;
    }

    static IReadOnlyList<ushort> FirstOffers(Player p, Live live) =>
        UltimatumTables.Offers(live.Run.Active, live.Run.Seed, 0, live.Encounter, FaridunModifiers(p));

    static Item? FirstReward(Player p, Live live) => Reward(p, live.Level, 1,
        new Random(RewardSeed(live.Run.Seed, CharacterName(p), 1)), Owner(p, live));

    async Task<bool> Choose(Player p, byte[] message)
    {
        if (!InstanceUltimatum.TryReadChoice(message, out var choice)) return true;
        Console.WriteLine($"[ultimatum] choice {choice.Index} confirmed {choice.Confirmed} by {CharacterName(p)} in {Of(p)?.Run.Current}, round {Of(p)?.Run.Completed}");
        return await Decide(p, choice);
    }

    async Task<bool> Withdraw(Player p, byte[] message) => !InstanceUltimatum.IsWithdraw(message)
        || await Decide(p, new(255, true));

    async Task<bool> Decide(Player p, InstanceUltimatum.Choice choice)
    {
        if (Of(p) is not { } live) return true;
        await live.Gate.WaitAsync();
        try
        {
            var view = views.GetValue(p, _ => new());
            if (view.Npc == 0) lock (p.Npcs) view.Npc = p.Npcs.FirstOrDefault(e => e.Value.Npc.Id == UltimatumTables.Trialmaster).Key;
            if (stopped || p.PlayerLife == 0 || view.Npc == 0) return true;
            if (live.Trial is not null && live.Run.Current == UltimatumRun.Stage.Waiting)
            {
                if (view.Offered) await BeginInscribed(p, live, choice);
                return true;
            }
            if (live.Run.Current == UltimatumRun.Stage.Waiting && !await Begin(p, live, view, choice)) return true;
            if (!Active(p, live)) return true;
            if (choice.Index == 255 && choice.Confirmed)
            {
                bool early = live.Run.Current == UltimatumRun.Stage.Choosing && live.Run.Completed > 0;
                if (live.Run.Current is not (UltimatumRun.Stage.Choosing or UltimatumRun.Stage.Complete)
                    || live.Party.Withdraw(CharacterName(p)) is not { } rewards) return true;
                if (live.Trial is { } trial) rewards = Owner(p, live) ? trial.Payout ?? [] : [];
                bool over = !live.Party.Any;
                if (over) live.Run.Claim();
                // The claim is committed before any network await; a replay cannot create another reward.
                var created = new List<(uint Id, WorldItemObject Ground)>();
                foreach (var saved in rewards)
                {
                    var ground = new WorldItemObject(live.X, live.Y, CharacterSaves.FromSaved(saved, ItemsFor(p)));
                    created.Add((p.Instance.Ground.Add(ground, p, shared: false), ground));
                }
                Keep(p, live);
                if (early) TrialmasterHistory.Withdraw(CharacterName(p), live.Run.Completed);
                await Pause(p, live);
                if (over) await RemoveFighters(p, live);
                foreach (var (id, ground) in created)
                    await SendGroundItem(p, id, ground, "Ultimatum earned reward", justDropped: true);
                if (early) await SayTrialmaster(p, UltimatumTables.WithdrawalAudio, "reward taken");
                await StartVotedRound(p, live);
                await Publish(p, live);
                return true;
            }
            if (live.Run.Current != UltimatumRun.Stage.Choosing
                || !live.Party.Vote(CharacterName(p), choice.Index, choice.Confirmed, live.Run.Offered.Count)) return true;
            Keep(p, live);
            if (!choice.Confirmed && live.Party.Active.Count() == 1) return true; // The client marks its own pick.
            await StartVotedRound(p, live);
            await Pause(p, live); // A party's first pick leaves the others choosing.
            await Publish(p, live);
            return true;
        }
        finally { live.Gate.Release(); }
    }

    static void BeginDecision(Live live)
    {
        live.Decision.Reset(); live.ChoiceTick = System.Diagnostics.Stopwatch.GetTimestamp();
        live.PublishedChoiceSecond = -1;
    }

    async Task TickDecision(Player p, Live live)
    {
        long at = System.Diagnostics.Stopwatch.GetTimestamp();
        double seconds = System.Diagnostics.Stopwatch.GetElapsedTime(live.ChoiceTick, at).TotalSeconds;
        live.ChoiceTick = at;
        var active = live.Party.Active.ToArray();
        bool present = active.Length > 1 && active.All(m => Clients(p).Any(peer =>
            CharacterName(peer) == m.Name && peer.PlayerLife > 0 && !peer.LeavingArea && peer.Connection.PlayerSent));
        live.Decision.Advance(seconds, present);
        if (present && live.Decision.Expired) await StartVotedRound(p, live, expired: true);
        int remaining = (int)Math.Ceiling(live.Decision.Remaining);
        if (remaining != live.PublishedChoiceSecond || live.Run.Current != UltimatumRun.Stage.Choosing)
        {
            live.PublishedChoiceSecond = remaining;
            Keep(p, live); await Publish(p, live);
        }
    }

    async Task StartVotedRound(Player p, Live live, bool expired = false)
    {
        if (live.Run.Current != UltimatumRun.Stage.Choosing
            || Challengers(p, live).Where(peer => peer.PlayerLife > 0).MinBy(peer => peer.Id) is not { } driver
            || live.Party.Resolve(live.Run.Seed ^ live.Run.Completed, live.Run.Offered.Count, expired) is not byte index
            || live.Run.Accept(index, true) is null) return;
        p = driver;
        foreach (ushort hash in live.Run.Active) live.EffectsAt.TryAdd(hash, AreaTime(p));
        live.Party.ClearVotes();
        Keep(p, live);
        foreach (var peer in Challengers(p, live)) await PlayerEffects(peer, live);
        await Pause(p, live);
        await ResetObjectives(p, live);
        if (live.Arena is null && DepartForArena(p, live)) return;
        await StartRound(p, live);
    }

    async Task StartRound(Player p, Live live)
    {
        await BuildWave(p, live);
        if (live.Run.Current == UltimatumRun.Stage.Fighting)
        {
            var line = UltimatumTables.RoundStartAudio(ObjectiveKind(live));
            foreach (var peer in Clients(p)) await SayTrialmaster(peer, line, $"round {live.Run.Completed + 1} start");
            try { await BuildHazards(p, live); }
            catch (Exception e) when (e is InvalidDataException or InvalidOperationException)
            {
                Console.WriteLine($"[Ultimatum] hazard generation failed: {e.Message}");
                await EndFight(p, live);
            }
        }
    }

    async Task BuildWave(Player p, Live live, bool replenish = false)
    {
        var rng = new Random(unchecked(live.Run.Seed ^ (live.Run.Completed + 1) * 7919 ^ live.Batches++ * 2017));
        var spawned = new List<uint>();
        var mods = WaveModifiers(p, live);
        // Server population calibration; the original server's kill quota is not exported in client tables.
        var kind = ObjectiveKind(live);
        int count = live.Run.BossRound ? 1 : 24;
        // The last round's survivors count towards the wave.
        if (live.Run.BossRound) { }
        else if (kind == UltimatumObjective.Kind.Exterminate)
            count = Math.Min(ExterminateWave, replenish ? live.Run.Objective!.Unsent(live.Run.Living.Count)
                : Math.Max(1, KillTarget(p, live) - live.Run.Living.Count));
        else if (kind == UltimatumObjective.Kind.Defense) count = Math.Min(DefenseWave, Math.Max(replenish ? 0 : 1, DefenseAlive - live.Run.Living.Count));
        else if (replenish) count = Math.Max(0, 24 - live.Run.Living.Count);
        else count = Math.Max(12, count - live.Run.Living.Count);
        // Anywhere in the ring that can be walked to.
        List<(int, int)> places = live.Run.BossRound ? [] : [.. CircleSpots(p, live, 3).Where(s => s.Open >= .9).Select(s => (s.X, s.Y))];
        for (int i = 0; i < count && !stopped; i++)
        {
            var pool = UltimatumTables.Wave(live.Encounter);
            var variety = live.Run.BossRound ? Monsters.Find(UltimatumTables.Boss) : pool.Count > 0 ? pool[rng.Next(pool.Count)] : null;
            if (variety is not { Supported: true }) break;
            var at = live.Run.BossRound || places.Count == 0 ? p.Layout.Near((live.X + rng.Next(-30, 31), live.Y + rng.Next(-30, 31)))
                : places[rng.Next(places.Count)];
            if (Distance(at, (live.X, live.Y)) > Radius(p, live) || !p.Layout.WalkableFor(at.Item1, at.Item2, Math.Clamp(variety.ObjectSize - 1, 0, 4))) continue;
            var rarity = live.Run.BossRound ? MonsterRarity.Unique : i % 8 == 0 ? MonsterRarity.Rare : MonsterRarity.Normal;
            var rareMods = rarity == MonsterRarity.Rare
                && live.Run.Active.Any(h => UltimatumTables.Find(h)?.Id == "MonsterExtraRareModifiers")
                ? LethalRareModifiers(variety, live.Level, rng.Next(), S(p, "map_rare_monster_num_additional_modifiers")) : null;
            var controlledKit = live.Run.BossRound ? TrialmasterKit(p, variety, live.Level)
                : kind == UltimatumObjective.Kind.Defense ? BossKits.KitFromEffects(p, variety, live.Level, variety.GrantedEffects ?? []) : null;
            uint id = await SpawnMonster(p, variety, live.Level, rarity,
                at.Item1, at.Item2, mods: rareMods, extraMods: mods, instanceOwned: true,
                scripted: live.Run.BossRound || kind == UltimatumObjective.Kind.Defense, extraKit: controlledKit,
                owned: (_, body) => { body.EntranceGrace = true; });
            if (id != 0)
            {
                spawned.Add(id); live.Members.TryAdd(id, 0);
                live.Births[id] = AreaTime(p);
                if (live.Run.BossRound) live.Boss = new(id, Next: AreaTime(p) + 1, Casts: [], Zones: []);
                Keep(p, live);
            }
        }
        if ((!replenish && spawned.Count == 0) || stopped)
        {
            await EndFight(p, live);
            Keep(p, live);
            return;
        }
        if (replenish) live.Run.Replenished(spawned);
        else
        {
            live.Total = spawned.Count;
            live.Run.Spawned(spawned, MakeObjective(p, live, kind, live.Run.BossRound ? spawned.Count : KillTarget(p, live)));
            live.LastTick = AreaTime(p); live.NextRefill = live.LastTick + WaveSeconds(kind);
            await ShowAllObjectives(p, live);
        }
        Keep(p, live);
        if (live.Run.BossRound)
            foreach (uint id in spawned)
                if (p.Area.Monsters.TryGetValue(id, out var monster)) monster.EntranceGrace = false;
        await RestoreTrialmaster(p, live.Fight);
    }

    /// <summary>Lethal Rare Monsters' client description adds two modifiers; the ordinary pool owns weights and caps.</summary>
    public static MonsterModSet LethalRareModifiers(MonsterCatalog.Variety variety, byte level, int seed, int mapExtra = 0)
    {
        var rng = new Random(seed);
        int count = MonsterModCatalog.AffixCount(MonsterRarity.Rare, level, rng) + 2 + Math.Max(0, mapExtra);
        return MonsterModRolls.Roll(variety, level, MonsterRarity.Rare, rng, alone: true, count: count);
    }

    static MonsterModSet WaveModifiers(Player p, Live live)
    {
        var rng = new Random(unchecked(live.Run.Seed ^ live.Run.Completed * 2017));
        var rows = live.Run.Active.Where(h => UltimatumTables.Find(h)?.Id != "MonsterBuffAcceleratingSpeed")
            .SelectMany(h => UltimatumTables.Find(h)?.Mods ?? [])
            .Concat(UltimatumTables.WaveMods(live.Run.Completed + 1));
        var mods = new List<ItemMod>();
        var stats = new Dictionary<uint, int>();
        foreach (int row in rows)
        {
            if (ItemsFor(p).Mods.Row(row) is not { } mod) continue;
            var rolled = mod.Roll(ModSection.Explicit, rng);
            mods.Add(rolled);
            for (int i = 0; i < mod.Stats.Count && i < rolled.Values.Count; i++)
            {
                uint stat = mod.Stats[i].Id;
                stats[stat] = stats.GetValueOrDefault(stat) + rolled.Values[i];
                if (stat == Stat.Of("resist_all_%"))
                    stats[Stat.BaseResistAllElementsPct] = stats.GetValueOrDefault(Stat.BaseResistAllElementsPct) + rolled.Values[i];
            }
        }
        if (!live.Run.BossRound)
        {
            stats[Stat.AttackSpeedPlusPct] = stats.GetValueOrDefault(Stat.AttackSpeedPlusPct) + WaveActionSpeed;
            stats[Stat.BaseCastSpeedPlusPct] = stats.GetValueOrDefault(Stat.BaseCastSpeedPlusPct) + WaveActionSpeed;
            stats[Stat.BaseMovementVelocityPlusPct] = stats.GetValueOrDefault(Stat.BaseMovementVelocityPlusPct) + WaveWalkSpeed;
        }
        stats[Stat.MonsterSlainExperiencePlusPct] = S(p, "map_ultimatum_monster_experience_+%");
        return new(mods, [], new(stats));
    }

    static int Radius(Player p, Live live) => live.Trial is not null ? InscribedRadius : Math.Clamp(70 + S(p, "map_ultimatum_encounter_radius_+%_per_round") * live.Run.Completed * 70 / 100, 20, 150);

    static double Distance((int X, int Y) a, (int X, int Y) b) => Math.Sqrt((double)(a.X - b.X) * (a.X - b.X) + (double)(a.Y - b.Y) * (a.Y - b.Y));

    async Task Tick(Player p)
    {
        if (Of(p) is not { } live) return;
        await SweepCorpses(p, live);
        await TickLoot(p, live);
        await TickStage(p, live);
    }

    Task TickStage(Player p, Live live) => live.Run.Current switch
        {
            UltimatumRun.Stage.Waiting when views.GetValue(p, _ => new()) is { Offered: false } view => TickApproach(p, live, view),
            UltimatumRun.Stage.Choosing or UltimatumRun.Stage.Fighting => TickActive(p, live),
            _ when live.Arena is not null => TickArena(p, live),
            UltimatumRun.Stage.Claimed or UltimatumRun.Stage.Failed
                when p.HasClient && views.GetValue(p, _ => new()) is { Window: not OverShown } view => ShowOver(p, live, view),
            UltimatumRun.Stage.Complete when p.HasClient && Active(p, live) => Decide(p, new(255, true)),
            _ => Task.CompletedTask,
        };

    const int OverShown = -2;

    /// <summary>Tells a client that reached this scene after its trial ended that it is over.</summary>
    async Task ShowOver(Player p, Live live, View view)
    {
        if (p.Closed || p.LeavingArea || !await live.Gate.WaitAsync(0)) return;
        try { view.Window = OverShown; await Present(p, live); view.Window = OverShown; }
        finally { live.Gate.Release(); }
    }

    async Task TickApproach(Player p, Live live, View view)
    {
        if (!p.HasClient || p.Closed || p.LeavingArea || p.PlayerLife == 0) return;
        if (Distance(p.Walk.Position(AreaTime(p)), (live.X, live.Y)) > Radius(p, live) + 20) return;
        if (!await live.Gate.WaitAsync(0)) return;
        try
        {
            // A module loaded after this scene's entry finds the trial's keeper standing there.
            if (view.Npc == 0)
                lock (p.Npcs) view.Npc = p.Npcs.FirstOrDefault(e => e.Value.Npc.Id == UltimatumTables.Trialmaster).Key;
            if (live.Run.Current == UltimatumRun.Stage.Waiting && view.Npc != 0) await Offer(p, live, view);
        }
        finally { live.Gate.Release(); }
    }

    async Task TickActive(Player p, Live live)
    {
        if ((Challengers(p, live).MinBy(peer => peer.Id) ?? Clients(p).MinBy(peer => peer.Id)) is not { } driver
            || !ReferenceEquals(driver, p) || !await live.Gate.WaitAsync(0)) return;
        try
        {
            if (!live.Party.Any)
            { await EndFight(p, live); Keep(p, live); await Publish(p, live); return; }
            // A replacement module restores an existing choice before combat resumes; no new scene entry is needed.
            if (live.Run.Current == UltimatumRun.Stage.Choosing)
            {
                // A running clock has nothing to resume: the client takes every resume it is sent.
                if (TimeStopped(live)) await Pause(p, live);
                await TickDecision(p, live);
                return;
            }
            if (live.Run.Current != UltimatumRun.Stage.Fighting) return;
            bool changed = false, killed = false;
            foreach (var member in live.Party.Active.Where(member => member.Ruin >= 7).ToArray())
            {
                live.Party.Fail(member.Name); changed = true;
                await TrialResult(p, member.Name, won: false);
            }
            foreach (uint id in live.Run.Living.ToArray())
                if (p.Area.Monsters.TryGetValue(id, out var monster) && (monster.Dead || monster.Life == 0))
                { live.Run.Killed(id); killed = true; }
            double now = AreaTime(p);
            foreach (var peer in Challengers(p, live).ToArray())
            {
                // BuildWave sets LastTick for a new round. A restored fight must reclaim its player buffs.
                await PlayerEffects(peer, live);
                string name = CharacterName(peer);
                if (live.Arena is not null || live.Trial is not null || Distance(peer.Walk.Position(now), (live.X, live.Y)) <= Radius(p, live))
                {
                    if (live.Outside.Remove(name)) await ReturnToRing(peer, 0);
                }
                else if (!live.Outside.TryGetValue(name, out double since))
                {
                    live.Outside[name] = now;
                    await ReturnToRing(peer, RingSeconds);
                }
                else if (now - since >= RingSeconds && live.Party.Fail(name))
                {
                    live.Outside.Remove(name);
                    await ReturnToRing(peer, 0);
                    changed = true;
                    Keep(p, live);
                    await TrialResult(p, name, won: false);
                }
            }
            if (!live.Party.Any) { await EndFight(p, live); changed = true; }
            if (live.Run.Current == UltimatumRun.Stage.Fighting)
            {
                double seconds = live.LastTick < 0 ? 0 : Math.Max(0, now - live.LastTick);
                live.LastTick = now;
                int activeBefore = live.Party.Active.Count();
                Emerge(p, live, now);
                EnemyAuras(p, live, now);
                EscalateMonsters(p, live, now);
                await TickTrialmaster(p, live.Fight, now);
                if (p.Paused) { Keep(p, live); return; }
                live.Run.Objective?.Advance(seconds, Challengers(p, live).Select(peer => peer.Walk.Position(now)));
                if (live.Run.Objective?.State.Kind == UltimatumObjective.Kind.Defense) await Defend(p, live, now);
                await TickHazards(p, live, now);
                if (live.Party.Active.Count() != activeBefore) changed = true;
                if (!live.Party.Any) { await EndFight(p, live); changed = true; }
                else if (live.Run.Objective?.Destroyed == true) { await EndFight(p, live, objectiveLost: true); changed = true; }
                else if (live.Run.Ready) { await Finish(p, live); changed = true; }
                else if (WaveDue(live, now))
                {
                    var kind = live.Run.Objective!.State.Kind;
                    live.NextRefill = now + WaveSeconds(kind);
                    if (kind is UltimatumObjective.Kind.Defense or UltimatumObjective.Kind.Exterminate
                        || live.Run.Living.Count <= 12) await BuildWave(p, live, replenish: true);
                }
                if (!changed && (killed || now >= live.NextProgress))
                {
                    live.NextProgress = now + .25;
                    Keep(p, live); await PublishProgress(p, live);
                }
            }
            if (changed) { Keep(p, live); await Publish(p, live); }
        }
        finally { live.Gate.Release(); }
    }

    async Task Killed(MonsterKill kill)
    {
        if (Of(kill.Player) is not { } live) return;
        await live.Gate.WaitAsync();
        try
        {
            if (live.Run.Current != UltimatumRun.Stage.Fighting || !live.Run.Living.Contains(kill.Monster.ObjectId)) return;
            bool finished = live.Run.Killed(kill.Monster.ObjectId);
            if (!finished) await RaiseGraveyard(kill, live);
            if (finished) await Finish(kill.Player, live);
            Keep(kill.Player, live);
            if (finished) await Publish(kill.Player, live);
            else await PublishProgress(kill.Player, live);
        }
        finally { live.Gate.Release(); }
    }

    async Task Finish(Player p, Live live)
    {
        if (!live.Run.Ready) return;
        bool defeatedTrialmaster = live.Run.BossRound;
        await RemoveFighters(p, live, keep: live.Run.KeepsFighters);
        if (!live.Run.Finish(live.Preview, live.Encounter, FaridunModifiers(p))) return;
        if (defeatedTrialmaster)
        {
            var eligible = p.Frames.Players()
                .Where(peer => !peer.Closed && !peer.LeavingArea && ReferenceEquals(peer.Instance, p.Instance))
                .Concat(Challengers(p, live))
                .Prepend(p)
                .Distinct()
                .ToArray();
            if (Descendancies.Find("Trialmaster") is { } chaos)
                RecordBloodlineDefeat(p, chaos.Index, eligible);
            foreach (var peer in eligible)
                await SetQuestFlags(peer, ["TrialmasterDefeatedInCombat"]);
        }
        live.Party.Bank(name => new Random(RewardSeed(live.Run.Seed, name, live.Run.Completed)).Next(100)
            < Math.Clamp(S(p, "map_ultimatum_reward_duplicated_chance_%"), 0, 100));
        BeginDecision(live);
        foreach (var peer in Challengers(p, live))
        {
            var rng = new Random(RewardSeed(live.Run.Seed, CharacterName(peer), live.Run.Completed + 1));
            if (Reward(peer, live.Level, live.Run.Completed + 1, rng, Owner(peer, live)) is { } next)
                live.Party.Preview(CharacterName(peer), CharacterSaves.ToSaved(next));
        }
        Keep(p, live);
        if (live.Run.Current == UltimatumRun.Stage.Complete)
            await Task.WhenAll(live.Party.Active.Select(member => TrialResult(p, member.Name, won: true)));
        await Pause(p, live);
        await ShowAllObjectives(p, live);
    }

    async Task RemoveFighters(Player p, Live live, bool keep = false)
    {
        foreach (var peer in Clients(p).ToArray())
            if (live.Outside.Remove(CharacterName(peer))) await ReturnToRing(peer, 0);
        ClearEnemyAuras(p, live);
        ClearMonsterEffects(p, live);
        ClearTotemEffects(p, live);
        ClearDaemonEffects(p);
        await ClearTrialmaster(p, live.Fight);
        foreach (var blood in live.BladeBlood) await SendWorldRemoval(p, blood.Art, "Ultimatum blood ground ended");
        live.BladeBlood.Clear(); live.DaemonCasts.Clear();
        var removed = new List<uint>();
        foreach (uint id in live.Members.Keys)
        {
            var body = p.Area.Monsters.GetValueOrDefault(id) ?? p.Area.DormantMonsters.GetValueOrDefault(id);
            if (body is null || body.Dead || body.Life == 0 || keep && live.Run.Living.Contains(id)) continue;
            await SetMonsterStateAsync(p, id, body, "disintegrated", 1);
            body.NoRewards = true; body.Dead = true; body.Life = 0; body.ActionGeneration++;
            p.Area.Monsters.Remove(id); p.Area.DormantMonsters.Remove(id);
            p.Instance.World.MonsterOrigins.TryRemove(id, out _);
            removed.Add(id);
        }
        live.Contacts.Clear();
        live.Hazards.Clear();
        live.Totems.Clear(); live.TotemEffects.Clear();
        live.Daemons.Clear(); live.DaemonNext.Clear();
        if (!keep) { live.Raised.Clear(); live.Births.Clear(); }
        if (removed.Count > 0) p.Area.MonstersVersion++;
        foreach (uint id in removed) await SendWorldRemoval(p, id, "Ultimatum ended");
    }

    async Task EndFight(Player p, Live live, bool objectiveLost = false)
    {
        // Disconnect can reject output; the forfeiture is authoritative before any cleanup packet is awaited.
        live.Run.Fail();
        var active = live.Party.Active.ToArray();
        foreach (var member in active) live.Party.Fail(member.Name);
        Keep(p, live);
        if (objectiveLost)
            await Task.WhenAll(active.Select(member => TrialResult(p, member.Name, won: false)));
        await Pause(p, live);
        await RemoveFighters(p, live);
        await ShowAllObjectives(p, live);
    }

    async Task Fail(Player p, bool deferIfBusy = false)
    {
        // A departure holds Gate while it moves the party, which leaves this area without forfeiting.
        if (Of(p) is not { } live || live.Run.Current == UltimatumRun.Stage.Away || live.Returning || !Active(p, live)) return;
        if (deferIfBusy && !await live.Gate.WaitAsync(0))
        {
            // A hazard can report death while the trial tick owns Gate. Its area frame commits the forfeiture;
            // the tick then cleans up without clearing a hazard collection during its own enumeration.
            if (live.Run.Current is UltimatumRun.Stage.Choosing or UltimatumRun.Stage.Building or UltimatumRun.Stage.Fighting
                && live.Party.Fail(CharacterName(p)))
            { ClearPlayerEffects(p); Keep(p, live); _ = TrialResult(p, CharacterName(p), won: false); }
            return;
        }
        if (!deferIfBusy) await live.Gate.WaitAsync();
        try
        {
            if (live.Run.Current is not (UltimatumRun.Stage.Choosing or UltimatumRun.Stage.Building or UltimatumRun.Stage.Fighting)) return;
            string name = CharacterName(p);
            if (!live.Party.Fail(name)) return;
            Keep(p, live);
            if (live.Run.Current == UltimatumRun.Stage.Fighting || live.Run.Completed > 0)
                await TrialResult(p, name, won: false);
            if (!live.Party.Any) await EndFight(p, live);
            else await StartVotedRound(p, live);
            await Publish(p, live);
        }
        finally { live.Gate.Release(); }
    }

    static int RewardSeed(int seed, string name, int round)
    {
        uint hash = unchecked((uint)(seed ^ round * 3571));
        foreach (char c in name) hash = unchecked((hash ^ c) * 16777619);
        return unchecked((int)hash);
    }

    static Item? Reward(Player p, byte level, int round, Random rng, bool mapOwner = true) => RollReward(p, level, round, rng, mapOwner);

    // 12 by 10 fills the window (its area is 6:5); the retail size and row are not known, so both are estimates.
    static readonly InstanceInventories.Slot RewardGrid = new(83, 0x0f, 12, 10);

    // Display only: a reward with no room left is not shown, but is still paid.
    static List<InventoryItem> ArrangeRewards(IEnumerable<Item> rewards, ItemCatalog catalog)
    {
        var used = new bool[RewardGrid.Width, RewardGrid.Height];
        var placed = new List<InventoryItem>();
        foreach (var item in rewards)
        {
            if (catalog.ByHash(item.TypeHash) is not { } type) continue;
            var cell = (from y in Enumerable.Range(0, Math.Max(0, RewardGrid.Height - type.Height + 1))
                        from x in Enumerable.Range(0, Math.Max(0, RewardGrid.Width - type.Width + 1))
                        where !Cells(x, y).Any(c => used[c.X, c.Y])
                        select ((int X, int Y)?)(x, y)).FirstOrDefault();
            if (cell is not { } at) continue;
            foreach (var c in Cells(at.X, at.Y)) used[c.X, c.Y] = true;
            placed.Add(new((uint)placed.Count + 1, (byte)at.X, (byte)at.Y, item));

            IEnumerable<(int X, int Y)> Cells(int x, int y) =>
                from dy in Enumerable.Range(0, type.Height) from dx in Enumerable.Range(0, type.Width) select (x + dx, y + dy);
        }
        return placed;
    }

    async Task Present(Player p, Live live)
    {
        await PlayerEffects(p, live);
        var channel = PlayerOf(p);
        await ShowObjectives(p, live);
        await channel.Send(InstanceUltimatum.Encounter(live.Run.BossRound ? UltimatumTables.BossEncounter : live.Encounter));
        var view = views.GetValue(p, _ => new());
        uint old = view.Preview ? view.Earned : p.Instance.ContentState.GetValueOrDefault(PreviewKey(p)) switch
        {
            "2" => EarnedInventory, "3" => OtherEarnedInventory, _ => 0,
        };
        // The window reads an inventory again only under another id.
        view.Earned = old == EarnedInventory ? OtherEarnedInventory : EarnedInventory;
        if (view.Preview || p.Instance.ContentState.ContainsKey(PreviewKey(p)))
        {
            await channel.Send(InstanceUltimatum.Progress(NoInventory, NoInventory));
            await channel.Send(InstanceInventories.RemoveInventory(PreviewInventory, manager: 1));
            // The client stops at the removal of an inventory it does not have.
            if (old != 0) await channel.Send(InstanceInventories.RemoveInventory(old, manager: 1));
        }
        var member = live.Party.Find(CharacterName(p));
        bool offer = live.Run.Current == UltimatumRun.Stage.Waiting && view.Offered;
        bool active = offer || member?.Status == UltimatumParty.Status.Active;
        var reward = offer && FirstReward(p, live) is { } first ? first
            : CharacterSaves.FromSaved(member?.Preview ?? live.Preview, ItemsFor(p));
        bool rewarded = active && live.Run.Current is not (UltimatumRun.Stage.Claimed or UltimatumRun.Stage.Failed);
        if (live.Trial is null)
        {
        await channel.Send(InstanceInventories.AddInventory(PreviewInventory, new(66, 44, 2, 4), manager: 1,
            items: rewarded && live.Run.Current != UltimatumRun.Stage.Complete ? [new(1, 0, 0, reward)] : []));
        // The window shows the first of them, which a retail recording has as the latest.
        // Row 66 is a single item box, which the Rewards window stretches over its whole area, so the list takes a row with cells.
        var earned = rewarded ? member?.Rewards ?? [] : [];
        await channel.Send(InstanceInventories.AddInventory(view.Earned, RewardGrid, manager: 1,
            items: ArrangeRewards(earned.Reverse().Select(saved => CharacterSaves.FromSaved(saved, ItemsFor(p))), ItemsFor(p))));
        view.Preview = true;
        p.Instance.ContentState[PreviewKey(p)] = view.Earned == EarnedInventory ? "2" : "3";
        await channel.Send(InstanceUltimatum.RewardInventory(PreviewInventory));
        if (rewarded) await channel.Send(InstanceUltimatum.Progress(PreviewInventory, view.Earned));
        }
        await WakeAltar(p, live);
        uint stage = live.Run.Current switch
        {
            UltimatumRun.Stage.Waiting => 0, UltimatumRun.Stage.Choosing when live.Run.Completed == 0 => 0,
            UltimatumRun.Stage.Choosing => 2,
            // No window after the last round: there is nothing left to choose, and the trial pays by itself.
            UltimatumRun.Stage.Building or UltimatumRun.Stage.Fighting or UltimatumRun.Stage.Complete => 1, _ => 0,
        };
        // 4: over, which hides the offer above the altar as well as the window (0x14068db80).
        bool over = live.Run.Current is UltimatumRun.Stage.Claimed or UltimatumRun.Stage.Failed
            || member is { Status: not UltimatumParty.Status.Active };
        if (over) stage = 4;
        else if (!active) stage = 0;
        float remaining = live.Run.Current == UltimatumRun.Stage.Choosing && live.Party.Active.Count() > 1
            ? (float)live.Decision.Remaining : Remaining(live);
        await channel.Send(InstanceUltimatum.Choices(stage, remaining, Voters(live), Finished(live), Rounds(live),
            // Not a pause: the window then names "Defeat the Trialmaster" (0x140694568).
            live.Run.BossRound, NoPick,
            UltimatumTables.WireRows(ShownModifiers(live)),
            active && live.Trial is null ? UltimatumTables.WireRows(offer ? FirstOffers(p, live) : live.Run.Offered) : []));
        await channel.Send(InstanceUltimatum.Votes([.. Challengers(p, live).Select(peer =>
            (peer.Id, live.Party.Find(CharacterName(peer))?.Vote ?? (byte)255))]));
        await Progress(p, live);
        if (!active || stage != 2) view.Window = -1;
        else if (view.Window != live.Run.Completed)
        {
            view.Window = live.Run.Completed;
            await channel.Send(InstanceWaypoints.OpenUi(ChoiceUi), "Ultimatum choice window");
        }
    }

    static byte Voters(Live live) => (byte)Math.Max(1, live.Party.Active.Count());
    static byte Rounds(Live live) => (byte)live.Run.Limit;
    static byte Finished(Live live) => (byte)Math.Min(live.Run.Completed, Math.Max(0, live.Run.Limit - 1));

    async Task WakeAltar(Player p, Live live)
    {
        // The client reads this event ahead of its world, and the object it names must already stand there.
        if (!views.GetValue(p, _ => new()).Settled) return;
        uint target = live.Altar;
        if (target == 0)
            lock (p.Npcs) target = p.Npcs.FirstOrDefault(e => e.Value.Npc.Id == UltimatumTables.Trialmaster).Key;
        if (target != 0) await PlayerOf(p).Send(InstanceRulesets.Event("altar_wake", target));
    }

    /// <summary>The client's first words from a new scene: its world runs, so the altar event can name an object.</summary>
    const ushort SceneEnteredId = 0x015a;

    Task<bool> SceneEntered(Player p, byte[] message)
    {
        if (Of(p) is { } live && !views.GetValue(p, _ => new()).Settled) _ = SettleScene(p, live);
        return Task.FromResult(false);
    }

    async Task SettleScene(Player p, Live live)
    {
        // What the world runs of its backlog comes in with its next updates.
        await Task.Delay(1000);
        if (stopped || p.Closed || p.LeavingArea || !ReferenceEquals(Of(p), live)) return;
        await p.Frames.Run(async () =>
        {
            views.GetValue(p, _ => new()).Settled = true;
            if (live.Arena is not null && live.Run.Current == UltimatumRun.Stage.Building) live.ArenaStart = AreaTime(p);
            var view = views.GetValue(p, _ => new());
            if (live.Run.Current is UltimatumRun.Stage.Choosing or UltimatumRun.Stage.Building
                or UltimatumRun.Stage.Fighting or UltimatumRun.Stage.Complete
                || live.Run.Current == UltimatumRun.Stage.Waiting && view.Offered) await WakeAltar(p, live);
            // A window opened while the scene still loaded is not there yet.
            if (view.Window >= 0)
                await PlayerOf(p).Send(InstanceWaypoints.OpenUi(ChoiceUi), "Ultimatum choice window");
        });
    }

    async Task Publish(Player p, Live live)
    {
        foreach (var peer in Clients(p)) await Present(peer, live);
    }

    void Describe(Player p, JsonObject state)
    {
        if (Of(p) is not { } live) return;
        var saved = live.Snapshot;
        state["ultimatum"] = JsonSerializer.SerializeToNode(new
        {
            owner = saved.Owner, x = saved.X, y = saved.Y, stage = saved.Run.Stage.ToString(),
            completed = saved.Run.Completed, limit = saved.Run.Limit, boss = saved.Run.Boss,
            living = saved.Run.Living, active = saved.Run.Active, offered = saved.Run.Offered,
            rewards = saved.Party?.FirstOrDefault(m => m.Name == CharacterName(p))?.Rewards.Length ?? saved.Run.Rewards.Length,
            party = saved.Party, hazards = saved.Hazards, paused = !p.Instance.World.Clock.IsRunning, npc = views.TryGetValue(p, out var view) ? view.Npc : 0,
            encounter = saved.Encounter, objective = saved.Run.Objective, altar = saved.Altar, runes = saved.Runes,
            choiceSeconds = saved.ChoiceSeconds, effectsAt = saved.EffectsAt,
            totems = saved.Totems, totemEffects = saved.TotemEffects,
            daemons = saved.Daemons, daemonNext = saved.DaemonNext,
            daemonCasts = saved.DaemonCasts, bladeBlood = saved.BladeBlood,
            bossState = saved.Boss,
        });
    }
}
