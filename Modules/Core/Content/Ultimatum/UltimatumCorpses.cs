using GameServer.Core.Protocol.Instance;
using GameServer.Core.World;

namespace GameServer.Modules.Ultimatum;

public sealed partial class UltimatumModule
{
    // Survival and Conquer refill their waves, hundreds of kills a minute. Left lying, the bodies alone drove the client
    // to 96 ms a frame (live 2026-12-10). The seconds are the Breach defences'; the count leaves corpse skills some.
    const double CorpseSeconds = 4, CorpseSweepSeconds = .5;
    const int CorpsesKept = 20, CorpsesPerSweep = 40;

    async Task SweepCorpses(Player p, Live live)
    {
        if (p.Closed || p.LeavingArea || !ReferenceEquals(Clients(p).MinBy(peer => peer.Id), p)) return;
        double now = AreaTime(p);
        if (now < live.NextCorpses) return;
        live.NextCorpses = now + CorpseSweepSeconds;
        foreach (uint id in live.Members.Keys)
            if (p.Area.Monsters.TryGetValue(id, out var m))
            {
                if (m.Dead && m.Rarity != MonsterRarity.Unique) live.Fallen.TryAdd(id, now);
            }
            else if (!p.Area.DormantMonsters.ContainsKey(id) && !live.Run.Living.Contains(id))
            {
                live.Members.TryRemove(id, out _);
                live.Fallen.Remove(id);
            }
        var old = live.Fallen.OrderByDescending(f => f.Value).Skip(CorpsesKept)
            .Where(f => now - f.Value >= CorpseSeconds && !live.Run.Living.Contains(f.Key))
            .Select(f => f.Key).Take(CorpsesPerSweep).ToArray();
        foreach (uint id in old)
        {
            live.Fallen.Remove(id);
            live.Members.TryRemove(id, out _);
            bool removed = false;
            using (ProjectileMutation(p))
                if (p.Area.Monsters.TryGetValue(id, out var m) && m.Dead && !m.CorpseConsumed)
                {
                    m.CorpseConsumed = true;
                    p.Area.Monsters.Remove(id);
                    foreach (var peer in p.Frames.Players()) peer.ReleaseCorpseBody(id, m);
                    removed = true;
                }
            if (!removed) continue;
            p.Instance.World.MonsterOrigins.TryRemove(id, out _);
            await SendWorldRemoval(p, id, "Ultimatum corpse taken away");
        }
    }
}
