using GameServer.Core;
using GameServer.Core.Protocol.Instance;
using System.Runtime.CompilerServices;

namespace GameServer.Modules.Ultimatum;

public sealed partial class UltimatumModule
{
    static readonly string[] RewardCategories = ["currency_items", "divination_cards", "unique_items", "gem", "jewellery", "maps",
        "abyss", "breach", "essence", "fragments", "fossils", "legion", "blight", "delirium", "heist", "corrupted_rares", "scarabs", "catalyst",
        "inscribed_ultimatums", "ultimatum_uniques"];

    static readonly ConditionalWeakTable<ItemCatalog, GemRewards> GemPools = new();

    // Scarabs retired in 3.29 (Rusted/Polished/Gilded/Winged) are not in the client Scarabs table; no table (synthetic tests) means no filter.
    static HashSet<int>? liveScarabs;

    static void LoadScarabs() =>
        liveScarabs = ClientTables.Has("Scarabs") ? ClientTables.Table("Scarabs").SelectMany(r => r.Ints("Items")).ToHashSet() : null;

    sealed class GemRewards
    {
        (long Items, long Sources) revision = (-1, -1);
        ItemCatalog.BaseType[] gems = [];

        public ItemCatalog.BaseType[] AtLevel(ItemCatalog items, byte level)
        {
            lock (this)
            {
                var current = (items.Revision, GemSources.Revision);
                if (revision != current)
                {
                    var rows = GemSources.DropPool(items);
                    gems = [.. items.All.Where(t => t.Supported && t.Id != "Metadata/Items/Gems/SkillGemVaalPortal"
                        && (rows.Contains(t.Row) || t.Id.StartsWith("Metadata/Items/Gems/SkillGemVaal", StringComparison.Ordinal))
                        && items.Gem(t) is { Variants: [{ Creatable: true }, ..] })];
                    revision = current;
                }
                return [.. gems.Where(t => t.DropLevel <= level)];
            }
        }
    }

    static ItemCatalog.BaseType[] RewardPool(Player p, byte level, string category)
    {
        var items = ItemsFor(p);
        if (category == "gem") return GemPools.GetOrCreateValue(items).AtLevel(items, level);
        var live = liveScarabs;
        IEnumerable<ItemCatalog.BaseType> candidates = category switch
        {
            "currency_items" => ItemDrops.Currency.Select(c => items.Find(c.Id)).OfType<ItemCatalog.BaseType>(),
            "catalyst" => CatalystGroups.SelectMany(g => g.Names).Select(items.Find).OfType<ItemCatalog.BaseType>(),
            "scarabs" => DropsFor(p).ActiveScarabs,
            _ => items.All.Where(t => !(live is not null && t.Id.StartsWith("Metadata/Items/Scarabs/", StringComparison.Ordinal)
                    && !live.Contains(t.Row))
                && !t.Id.Contains("/ScoutingReports/", StringComparison.Ordinal)
                && !t.Id.StartsWith("Metadata/Items/Currency/CurrencyAfflictionOrb", StringComparison.Ordinal)
                && category switch
            {
                "divination_cards" => t.Class == "DivinationCard",
                "jewellery" => t.Class is "Ring" or "Amulet" or "Belt" && ItemDrops.Droppable(t),
                "maps" => t.Id.StartsWith("Metadata/Items/Maps/MapKeyTier", StringComparison.Ordinal),
                "abyss" => t.Class == "AbyssJewel" && ItemDrops.Droppable(t),
                "breach" => t.Id.Contains("Breach", StringComparison.Ordinal) && t.Class is "StackableCurrency" or "MapFragment",
                "essence" => t.Id.StartsWith("Metadata/Items/Currency/CurrencyEssence", StringComparison.Ordinal),
                // Unrelenting Timeless Emblems (...Uber) were removed in 3.29.0.
                "fragments" => t.Class == "MapFragment" && t.Id.StartsWith("Metadata/Items/MapFragments/", StringComparison.Ordinal)
                    && !(t.Id.Contains("CurrencyLegionFragment", StringComparison.Ordinal) && t.Id.EndsWith("Uber", StringComparison.Ordinal)),
                "fossils" => t.Id.Contains("DelveCrafting", StringComparison.Ordinal) || t.Id.Contains("DelveFossil", StringComparison.Ordinal),
                // 3.29.0: Timeless Splinters (Legion encounters only), Unrelenting emblems (removed) and Enshrouding Crystals
                // (Generals in maps only) do not drop here.
                "legion" => t.Id.Contains("Legion", StringComparison.Ordinal) && t.Class is "StackableCurrency" or "MapFragment"
                    && !t.Id.StartsWith("Metadata/Items/Currency/CurrencyLegion", StringComparison.Ordinal)
                    && !t.Id.Contains("LegionCocoon", StringComparison.Ordinal)
                    && !t.Id.EndsWith("Uber", StringComparison.Ordinal),
                "blight" => t.Id.StartsWith("Metadata/Items/Currency/Mushrune", StringComparison.Ordinal),
                "delirium" => t.Id.Contains("Delirium", StringComparison.Ordinal) && t.Class is "StackableCurrency" or "MapFragment",
                "heist" => t.Id == "Metadata/Items/Heist/HeistCoin"
                    || t.Class == "HeistContract" && !t.Id.Contains("/QuestContracts/", StringComparison.Ordinal),
                "corrupted_rares" => ItemDrops.EquipmentClasses.Contains(t.Class) && ItemDrops.Droppable(t),
                "inscribed_ultimatums" => t.Id == UltimatumTables.ItemisedTrial,
                _ => false,
            }),
        };
        return [.. candidates.Where(t => t.Supported && t.DropLevel <= level && (category != "maps" || level >= 68))];
    }

    // Relative frequency within a group is calibration; the groups and their order are poewiki's "Ultimatum Rewards".
    // Sinistral and Dextral come only from a Mirage's trial, Tainted only from the Trialmaster.
    static readonly (int Weight, string[] Names)[] CatalystGroups =
    [
        (6, ["Intrinsic Catalyst"]),
        (3, ["Noxious Catalyst", "Imbued Catalyst", "Abrasive Catalyst", "Turbulent Catalyst"]),
        (1, ["Accelerating Catalyst", "Unstable Catalyst", "Fertile Catalyst", "Tempering Catalyst", "Prismatic Catalyst"]),
    ];
    static readonly string[] MirageCatalysts = ["Sinistral Catalyst", "Dextral Catalyst"];
    static readonly string[] UltimatumUniques = ["Temptation Step", "Gamblesprint", "Relic of the Pact"];
    static readonly HashSet<string> LowCurrency = ["Orb of Alteration", "Orb of Alchemy", "Chromatic Orb", "Orb of Chance",
        "Orb of Fusing", "Glassblower's Bauble", "Jeweller's Orb"];
    static readonly HashSet<string> MidCurrency = ["Blessed Orb", "Orb of Binding", "Chaos Orb", "Cartographer's Chisel",
        "Enkindling Orb", "Gemcutter's Prism", "Orb of Horizons", "Instilling Orb", "Orb of Regret", "Regal Orb",
        "Orb of Scouring", "Orb of Unmaking", "Vaal Orb"];
    // Exalted and Divine equally often, both more than Annulment, that more than Sacred; the numbers are calibration.
    static readonly (string Name, int Weight)[] HighCurrency =
        [("Exalted Orb", 10), ("Divine Orb", 10), ("Orb of Annulment", 6), ("Sacred Orb", 1)];

    /// <summary>The reward table a round pays from (poewiki "Ultimatum Rewards", 3.29): the colour of the map and the round
    /// it counts as. Every round past the tenth pays as the tenth.</summary>
    public sealed record RewardStep(bool Campaign, int Colour, int Round)
    {
        public const int MaxRound = 10;
        public static RewardStep Of(bool campaign, int mapTier, int round, int extraRounds) =>
            new(campaign, mapTier <= 5 ? 0 : mapTier <= 10 ? 1 : 2, Math.Clamp(round + Math.Max(0, extraRounds), 1, MaxRound));

        public bool Early => Campaign ? Round <= 4 : Round <= 3;
        public bool Late => !Campaign && Round >= 9;
        public bool CatalystRound => Campaign ? Round == 5 : Round is 4 or 8;

        public (int Min, int Max) Catalysts => Campaign ? (1, 1) : Round < 8 ? (1, Colour == 2 ? 2 : 1)
            : Round == 8 ? (2, Colour == 2 ? 3 : 2) : Colour switch { 0 => (2, 3), 1 => (3, 3), _ => (4, 4) };

        public (int Min, int Max)? Low => Campaign ? Early ? (2, 2) : (2, 3) : Early ? (4 + Colour, 5 + Colour)
            : Late ? null : Colour switch { 0 => (9, 11), 1 => (10, 14), _ => (12, 16) };

        public (int Min, int Max)? Mid => Campaign ? Early ? null : (1, 1) : Early ? (Colour == 0 ? (1, 1) : (2, 2))
            : Late ? Colour switch { 0 => (4, 5), 1 => (5, 6), _ => (6, 8) } : Colour switch { 0 => (2, 3), 1 => (3, 3), _ => (3, 4) };

        public (int Min, int Max)? High => Late ? (1, Colour + 1) : null;

        /// <summary>Corrupted implicits a rare comes with; 0 when the round gives no rares.</summary>
        public int RareImplicits => Early ? 1 : Campaign ? 2 : Round is 5 or 6 ? 2 : 0;

        /// <summary>The least rare card a round still offers; the commoner ones have left its pool.</summary>
        public string? CommonestCard => Campaign || Early ? null : Late ? "The Insatiable" : "The Inoculated";

        /// <summary>In red maps a one-implicit unique is of this tier or rarer from round 5.</summary>
        public int CommonestUniqueTier => Campaign || Early || Colour < 2 ? int.MaxValue : Late ? 3 : 4;

        public bool Offers(string category) => category switch
        {
            "currency_items" => true,
            "divination_cards" or "essence" => !Campaign || !Early,
            "gem" => !Campaign || Early,
            "jewellery" or "corrupted_rares" => RareImplicits > 0,
            "catalyst" or "inscribed_ultimatums" or "ultimatum_uniques" => Late,
            "scarabs" => !Campaign && !Early,
            _ => !Campaign,
        };
    }

    static RewardStep StepOf(Player p, byte level, int round) => RewardStep.Of(!MapDevices.IsMapArea(p.Layout.Hash),
        MapRunOf(p)?.Area.Tier is int tier and > 0 ? tier : Math.Clamp(level - 67, 1, 16), round, S(p, "map_ultimatum_reward_tiers_+"));

    static int Between((int Min, int Max) range, Random rng) => rng.Next(range.Min, range.Max + 1);

    static Item? RollReward(Player p, byte level, int round, Random rng, bool mapOwner)
    {
        var step = StepOf(p, level, round);
        if (step.CatalystRound || S(p, "map_ultimatum_rewards_are_catalysts") > 0) return CatalystReward(p, level, step, rng, mapOwner);
        // Category weights are server calibration; native area stats multiply the corresponding category.
        var pools = RewardCategories.Where(step.Offers).Select(category =>
            (Category: category, Pool: category is "unique_items" or "ultimatum_uniques" ? [] : RewardPool(p, level, category),
            Weight: Math.Max(0L, (category switch { "ultimatum_uniques" => 3, "unique_items" or "inscribed_ultimatums" => 10, _ => 100 })
                * (100L + S(p, $"map_ultimatum_reward_{(category == "ultimatum_uniques" ? "unique_items" : category)}_chance_+%")))))
            .Where(c => c.Pool.Length > 0 || c.Category is "unique_items" or "ultimatum_uniques").ToList();
        // A category can come up empty (no unique of the tier, no card so rare): the round then pays from the others.
        while (pools.Sum(c => c.Weight) is > 0 and var total)
        {
            long pick = rng.NextInt64(total);
            var chosen = pools[^1];
            foreach (var candidate in pools) if ((pick -= candidate.Weight) < 0) { chosen = candidate; break; }
            if (RollCategory(p, level, step, chosen.Category, chosen.Pool, rng, mapOwner) is { } item) return item;
            pools.Remove(chosen);
        }
        return null;
    }

    static Item? RollCategory(Player p, byte level, RewardStep step, string category, ItemCatalog.BaseType[] pool, Random rng, bool mapOwner)
    {
        switch (category)
        {
            case "catalyst": return CatalystReward(p, level, step, rng, mapOwner);
            case "inscribed_ultimatums": return CreateInscribedReward(p, level, rng);
            case "unique_items": return UniqueReward(p, level, step, rng);
            case "ultimatum_uniques": return UniquesFor(p).Create(UltimatumUniques[rng.Next(UltimatumUniques.Length)], rng) is { } own
                ? own with { ItemLevel = level } : null;
            case "currency_items": return CurrencyReward(p, level, step, rng);
            case "divination_cards": return CardReward(p, level, step, rng);
            case "scarabs": return DropsFor(p).Scarab(rng, level)?.Item;
            case "maps": return MapReward(p, level, step, rng);
            case "jewellery" or "corrupted_rares": return RareReward(p, level, step, pool, rng);
            case "gem": return GemReward(p, pool, step, rng) is { } gem ? gem with { ItemLevel = level } : null;
        }
        var type = pool[rng.Next(pool.Length)];
        // Stack growth of the other leagues' rewards is server calibration.
        var item = ItemCatalog.Create(type) with { ItemLevel = level,
            StackSize = (ushort)Math.Clamp(step.Round, 1, Math.Max(1, (int)type.MaxStack)) };
        return category == "abyss" ? RollsFor(p).Alchemy(item, rng) : item;
    }

    /// <summary>The only reward area quantity scales: rounded down, at most a stack of ten.</summary>
    static Item? CatalystReward(Player p, byte level, RewardStep step, Random rng, bool mapOwner)
    {
        if (S(p, "map_ultimatum_catalysts_to_inscribed") > 0) return CreateInscribedReward(p, level, rng);
        var items = ItemsFor(p);
        string name;
        if (mapOwner && rng.Next(100) < Math.Clamp(S(p, "map_ultimatum_faridun_%_chance_catalyst_rewards_converted_to_new_type"), 0, 100))
            name = MirageCatalysts[rng.Next(MirageCatalysts.Length)];
        else
        {
            int pick = rng.Next(CatalystGroups.Sum(g => g.Weight));
            var group = CatalystGroups[^1];
            foreach (var candidate in CatalystGroups) if ((pick -= candidate.Weight) < 0) { group = candidate; break; }
            name = group.Names[rng.Next(group.Names.Length)];
        }
        if (items.Find(name) is not { Supported: true } type) return null;
        int quantity = AreaQuantityRarityPct(MapModsOf(p), p.Instance).Iiq;
        return ItemCatalog.Create(type) with { ItemLevel = level, StackSize = CatalystStack(Between(step.Catalysts, rng), quantity) };
    }

    public static ushort CatalystStack(int count, int areaQuantity) =>
        (ushort)Math.Clamp(count * (100L + Math.Max(0, areaQuantity)) / 100, 1, 10);

    static Item? CurrencyReward(Player p, byte level, RewardStep step, Random rng)
    {
        (int Min, int Max)?[] tiers = [step.Low, step.Mid, step.High];
        int[] offered = [.. Enumerable.Range(0, tiers.Length).Where(i => tiers[i] is not null)];
        int tier = offered[rng.Next(offered.Length)];
        ItemDrops.Drop? drop = null;
        if (tier == 2)
        {
            int pick = rng.Next(HighCurrency.Sum(c => c.Weight));
            string name = HighCurrency[^1].Name;
            foreach (var candidate in HighCurrency) if ((pick -= candidate.Weight) < 0) { name = candidate.Name; break; }
            if (ItemsFor(p).Find(name) is { Supported: true } type) drop = new(ItemCatalog.Create(type), type);
        }
        else drop = DropsFor(p).CurrencyDrop(level, rng, excludeScrolls: true, accepts: t => (tier == 0 ? LowCurrency : MidCurrency).Contains(t.Name));
        return drop is null ? null : drop.Item with { ItemLevel = level,
            StackSize = (ushort)Math.Clamp(Between(tiers[tier]!.Value, rng), 1, Math.Max(1, (int)drop.Type.MaxStack)) };
    }

    static Item? CardReward(Player p, byte level, RewardStep step, Random rng)
    {
        double limit = step.CommonestCard is { } name && ItemsFor(p).Find(name) is { } marker
            ? DropsFor(p).PublishedCategoryWeight("card", marker.Id) : 0;
        for (int attempt = 0; attempt < 200; attempt++)
            if (DropsFor(p).Card(rng, level) is { } card
                && (limit <= 0 || DropsFor(p).PublishedCategoryWeight("card", card.Type.Id) <= limit))
                return card.Item with { ItemLevel = level, StackSize = 1 };
        return null;
    }

    static Item? RareReward(Player p, byte level, RewardStep step, ItemCatalog.BaseType[] pool, Random rng)
    {
        for (int attempt = 0; attempt < 20; attempt++)
        {
            var type = pool[rng.Next(pool.Length)];
            if (RollsFor(p).Alchemy(ItemCatalog.Create(type) with { ItemLevel = level }, rng) is { } rare
                && Corrupt(p, rare, step.RareImplicits, rng) is { } corrupted) return corrupted;
        }
        return null;
    }

    static Item? Corrupt(Player p, Item item, int implicits, Random rng) => implicits > 1
        ? VaalCorruption.CorruptTwice(ItemsFor(p), RollsFor(p), item, rng)
        : VaalCorruption.CorruptImplicit(ItemsFor(p), RollsFor(p), item, rng);

    static Item? UniqueReward(Player p, byte level, RewardStep step, Random rng)
    {
        // Early rounds corrupt one implicit, later ones one or two; which of the two is an even split (calibration).
        int implicits = step.Early ? 1 : rng.Next(1, 3);
        var tiers = DropDataProvider.Default.Current.UniqueDropLevelsOrEmpty;
        bool Rare(string name) => implicits > 1 || step.CommonestUniqueTier == int.MaxValue
            || !tiers.TryGetValue(name, out var row) || row.Tier is not ['T', var digit] || digit - '0' <= step.CommonestUniqueTier;
        var uniques = UniquesFor(p).All.Where(u => !u.EncounterOnly && !UltimatumUniques.Contains(u.Name) && Rare(u.Name)
            && DropsFor(p).IsDropEligibleUnique(u, level)
            && ItemsFor(p).Find(u.BaseTypeId) is { Supported: true, Class: not ("Map" or "MapKey") }).ToArray();
        for (int attempt = 0; attempt < 20; attempt++)
        {
            if (DropsFor(p).PickUnique(uniques, rng) is not { } selected || UniquesFor(p).Create(selected, rng) is not { } unique) continue;
            unique = unique with { ItemLevel = level };
            if (unique.Components.Contains("Flask")) return unique with { Corrupted = true };
            if (Corrupt(p, unique, implicits, rng) is { } corrupted) return corrupted;
        }
        return null;
    }

    static Item? MapReward(Player p, byte level, RewardStep step, Random rng)
    {
        int tier = MapRunOf(p)?.Area.Tier is int own and > 0 ? Math.Min(own, 16) : Math.Clamp(level - 67, 1, 16);
        // A map with one layer of Delirium is a reward too; no server path makes such an item yet, so it is not offered.
        string[] kinds = step.Early ? ["corrupted"] : step.Late ? ["unique", "eight", "guardian"] : ["corrupted", "unique", "eight"];
        switch (kinds[rng.Next(kinds.Length)])
        {
            case "unique" when DropsFor(p).UniqueMapDrop(level, rng, level) is { } unique: return unique.Item;
            case "guardian" when ItemsFor(p).Find("Metadata/Items/Maps/MapKeyShaperGuardian") is { Supported: true } guardian:
                return ItemCatalog.Create(guardian) with { ItemLevel = level };
            case "corrupted" when DropsFor(p).MapAtTier(tier, level, MonsterRarity.Normal, rng, 0, corruptEightMods: false, fromCampaign: true) is { } map:
                return (RollsFor(p).Alchemy(map.Item, rng) ?? map.Item) with { ItemLevel = level, Corrupted = true };
            default: return DropsFor(p).MapAtTier(tier, level, MonsterRarity.Normal, rng, 0, corruptEightMods: true)?.Item;
        }
    }

    /// <summary>Gem rewards: 23% quality, level 21, 21/20, 20/23, level 20 or level 1 with a random quality. Round seven offers no
    /// random-quality gem. A gem past its ordinary maximum is corrupted.</summary>
    static Item? GemReward(Player p, ItemCatalog.BaseType[] pool, RewardStep step, Random rng)
    {
        var type = pool[rng.Next(pool.Length)];
        if (ItemsFor(p).Gem(type) is not { } gem) return null;
        bool vaal = type.Id.Contains("/SkillGemVaal", StringComparison.Ordinal);
        bool random = step.Campaign || step.Round != 7;
        (int Level, int Quality)[] kinds = step.Campaign ? [(1, rng.Next(1, 21))]
            : random ? [(1, 23), (21, 0), (21, 20), (20, 23), (20, rng.Next(1, 21)), (1, rng.Next(1, 21))] : [(1, 23), (21, 0), (21, 20), (20, 23)];
        var (gemLevel, quality) = kinds[rng.Next(kinds.Length)];
        return ItemCatalog.Create(type) with { GemExperience = gem.ExperienceFor(gemLevel), Quality = (byte)quality,
            Corrupted = vaal || gemLevel > 20 || quality > 20 };
    }

    // How often an Inscribed Ultimatum is of each tier, from no more monster life (T4) to 200% (T0). UNVERIFIED: the client and
    // the wiki give no weights; T0 is one in 5000 by choice.
    static readonly int[] InscribedTierWeights = [2525, 1515, 707, 252, 1];

    // The prizes rolled before the tier, out of 150000 Inscribed Ultimatums: a mirrored copy (1 in 50000), a unique as rare as
    // Headhunter (1 in 15000), four or eight Divine Orbs (1 in 500). Server calibration too.
    const int PrizeRolls = 150000, MirrorPrizes = 3, ChasePrizes = 10, DivinePrizes = 300;

    /// <summary>The modifiers an Inscribed Ultimatum rolls, in the client table's order as retail's tooltip lists them: eight in the
    /// highest areas, each with tiers at a tier of its own. The count and the tiers' odds are estimates from one retail item
    /// (eight modifiers, with a Choking Miasma III and a Raging Dead IV).</summary>
    static ushort[] InscribedModifiers(byte level, byte encounter, Random rng)
    {
        var choices = UltimatumTables.EligibleChoices(encounter, faridun: true).ToArray();
        var chosen = new List<UltimatumTables.Modifier>();
        foreach (var first in choices.Where(m => m.Previous is null).OrderBy(_ => rng.Next()))
        {
            if (chosen.Count >= Math.Clamp(level / 10, 1, 8)) break;
            string family = Family(first);
            if (chosen.Any(c => Family(c) == family || c.FilteredTypes.Any(first.Types.Contains) || first.FilteredTypes.Any(c.Types.Contains))) continue;
            var tiers = new List<UltimatumTables.Modifier> { first };
            while (choices.FirstOrDefault(m => m.Previous == tiers[^1].Row) is { } next) tiers.Add(next);
            chosen.Add(tiers[rng.Next(tiers.Count)]);
        }
        return [.. chosen.OrderBy(m => m.Row).Select(m => m.Hash)];

        static string Family(UltimatumTables.Modifier m) => m.Id.Replace("Trial", "", StringComparison.Ordinal).TrimEnd('1', '2', '3', '4');
    }

    public static Item? CreateInscribedReward(Player p, byte level, Random rng)
    {
        var items = ItemsFor(p);
        if (items.Find(UltimatumTables.ItemisedTrial) is not { Supported: true } type) return null;
        // The reward's own tier (its first trial mod: no more life, then 30, 70, 120 and 200%) needs an area that high.
        int highest = level >= 83 ? 4 : level >= 80 ? 3 : level >= 77 ? 2 : level >= 73 ? 1 : 0;
        var tiers = ClientTables.Table("UltimatumItemisedRewards").Where(r => !r.Text("Id")!.StartsWith("HardMode", StringComparison.Ordinal)
                && r.Int("RewardType") is >= 1 and <= 4 && r.Ints("TrialMods").Length > 0)
            .GroupBy(r => r.Ints("TrialMods")[0]).OrderBy(g => g.Key).Take(highest + 1).ToArray();
        if (tiers.Length == 0 || UltimatumTables.PickEncounter(rng, _ => 0) is not { } encounter) return null;
        static bool Divines(ClientRow r) => r.Text("Id") is "CurrencyDivine4" or "CurrencyDivine8";
        int prize = rng.Next(PrizeRolls);
        bool chase = prize is >= MirrorPrizes and < MirrorPrizes + ChasePrizes && highest == 4;
        ClientRow[] prizes = prize < MirrorPrizes ? [.. tiers.SelectMany(g => g).Where(r => r.Int("RewardType") == 3)]
            : chase ? [.. tiers[^1].Where(r => r.Int("RewardType") == 4)]
            : prize is >= MirrorPrizes + ChasePrizes and < MirrorPrizes + ChasePrizes + DivinePrizes ? [.. tiers.SelectMany(g => g).Where(Divines)] : [];
        int tier = 0, tierPick = rng.Next(InscribedTierWeights.Take(tiers.Length).Sum());
        while ((tierPick -= InscribedTierWeights[tier]) >= 0) tier++;
        var types = (prizes.Length > 0 ? prizes : tiers[tier].Where(r => r.Int("RewardType") != 3 && !Divines(r))).GroupBy(r => r.Int("RewardType")).Select(g => (Rows: g.ToArray(), Weight: Math.Max(0, 100 + (g.Key switch
        {
            1 => S(p, "map_inscribed_ultimatum_reward_currency_items_chance_+%"),
            2 => S(p, "map_inscribed_ultimatum_reward_divination_cards_chance_+%"),
            4 => S(p, "map_inscribed_ultimatum_reward_unique_items_chance_+%"),
            _ => 0,
        })))).ToArray();
        int typePick = types.Sum(t => t.Weight) is > 0 and var sum ? rng.Next(sum) : 0;
        var rows = types[^1].Rows;
        foreach (var candidate in types) if ((typePick -= candidate.Weight) < 0) { rows = candidate.Rows; break; }
        var row = rows[rng.Next(rows.Length)];
        uint sacrifice = uint.MaxValue, result = uint.MaxValue;
        int rewardType = row.Int("RewardType");
        if (rewardType == 2)
        {
            var cards = RewardPool(p, level, "divination_cards");
            if (cards.Length == 0) return null;
            sacrifice = cards[rng.Next(cards.Length)].Hash;
        }
        else if (rewardType == 4)
        {
            var uniques = UniquesFor(p).All.Where(u => !u.EncounterOnly && UniquesFor(p).NameWord(u) is not null
                && items.Find(u.BaseTypeId) is { Supported: true } baseType && baseType.DropLevel <= level).ToArray();
            double chaseWeight = DropsFor(p).UniqueWeight("Headhunter");
            bool Chase(UniqueCatalog.Definition u) => u.Name is "Mageblood" or "Headhunter"
                || !u.Name.StartsWith("Replica ", StringComparison.Ordinal) && DropsFor(p).UniqueWeight(u.Name) is > 0 and var weight && weight <= chaseWeight;
            var results = uniques.Where(u => Chase(u) == chase).ToArray();
            uniques = [.. uniques.Where(u => !Chase(u))];
            if (uniques.Length < 2 || results.Length == 0) return null;
            sacrifice = UniquesFor(p).NameWord(uniques[rng.Next(uniques.Length)])!.Value;
            result = UniquesFor(p).NameWord(results[rng.Next(results.Length)])!.Value;
        }
        var modifiers = InscribedModifiers(level, encounter.Row, rng);
        return ItemCatalog.Create(type) with { ItemLevel = level, UltimatumTrial = new(level, encounter.Hash,
            (ushort)row.Int("HASH16"), modifiers, (byte)rewardType, sacrifice, result) };
    }
}
