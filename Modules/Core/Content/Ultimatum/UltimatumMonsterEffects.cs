using GameServer.Core;

namespace GameServer.Modules.Ultimatum;

public sealed partial class UltimatumModule
{
    void EscalateMonsters(Player p, Live live, double now)
    {
        if (now < live.NextEscalation) return;
        live.NextEscalation = now + .25;
        if (live.Run.Objective?.State.Kind == UltimatumObjective.Kind.Survival) EnrageSurvivors(p, live, now);
        if (!live.Run.Active.Any(h => UltimatumTables.Find(h)?.Id == "MonsterBuffAcceleratingSpeed")) return;
        // UltimatumModifiers describes five percent per second alive, capped at fifty.
        foreach (uint id in live.Run.Living)
        {
            if (!p.Area.Monsters.TryGetValue(id, out var body) || body.Dead || body.Life == 0) continue;
            live.Births.TryAdd(id, now);
            int speed = (int)Math.Clamp(Math.Floor(Math.Max(0, now - live.Births[id])) * 5, 0, 50);
            const string source = "Ultimatum/EscalatingSpeed";
            var area = p.Frames.Area;
            var old = area?.StatBuff(new(id), escalationOwner) ?? body.TemporaryStats.GetValueOrDefault(source);
            if (old?.GetValueOrDefault(Stat.AttackSpeedPlusPct) == speed) continue;
            var stats = new Dictionary<uint, int>
            {
                [Stat.AttackSpeedPlusPct] = speed, [Stat.BaseCastSpeedPlusPct] = speed,
                [Stat.BaseMovementVelocityPlusPct] = speed,
            };
            if (area is not null) area.SetStatBuff(new(id), escalationOwner, stats);
            else body.SetTemporaryStats(source, stats);
        }
    }
    readonly object escalationOwner = new(), enrageOwner = new();

    /// <summary>"Monsters Enrage after a time" (UltimatumEncounters): BuffDefinitions ultimatum_survival_enrage grants speed and
    /// damage. The client has neither its amounts nor the time alive: estimates.</summary>
    const double EnrageAfter = 8;
    const int EnrageSpeed = 25, EnrageDamage = 25;

    void EnrageSurvivors(Player p, Live live, double now)
    {
        if (p.Frames.Area is not { } area) return;
        foreach (uint id in live.Run.Living)
        {
            if (!p.Area.Monsters.TryGetValue(id, out var body) || body.Dead || body.Life == 0) continue;
            live.Births.TryAdd(id, now);
            if (now - live.Births[id] < EnrageAfter || area.StatBuff(new(id), enrageOwner) is not null) continue;
            area.SetStatBuff(new(id), enrageOwner, new Dictionary<uint, int>
            {
                [Stat.AttackSpeedPlusPct] = EnrageSpeed, [Stat.BaseCastSpeedPlusPct] = EnrageSpeed,
                [Stat.BaseMovementVelocityPlusPct] = EnrageSpeed, [Stat.Of("damage_+%")] = EnrageDamage,
            });
        }
    }

    void ClearMonsterEffects(Player p, Live live)
    {
        foreach (uint id in live.Births.Keys)
        {
            p.Frames.Area?.RemoveStatBuff(new(id), escalationOwner);
            p.Frames.Area?.RemoveStatBuff(new(id), enrageOwner);
            if (p.Area.Monsters.TryGetValue(id, out var body)) body.RemoveTemporaryStats("Ultimatum/EscalatingSpeed");
        }
    }
}
