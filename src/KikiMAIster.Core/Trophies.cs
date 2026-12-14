using System.Globalization;

namespace KikiMAIster.Core;

/// End-of-run trophies (spec 02-ui §3): who was the best of the run in each category, plus all-time records and
/// personal bests. The category list is a proposal, to be discussed with Zaille75.
public static class Trophies
{
    /// LowerIsBetter: the smallest value wins (only counted for a victory, else an early defeat would win).
    /// CoopOnly: needs allies. Fun: a "shame" trophy (most wasted…), shown after the others.
    /// VictoryOnly: only counted (and shown) for a victory, like every LowerIsBetter category.
    /// Eligible: who can win it (null = everyone).
    /// Participation (v0.17.45): won by every player who won no main trophy of the run (v0.18.9: fun ones left out); never a record.
    /// Gold (1.2.0): a gold trophy, not awarded nor recorded in Blitz (gold is useless there, Zaille75).
    public sealed record Category(string Key, Func<PlayerStats, double> Value, bool LowerIsBetter = false, bool CoopOnly = false,
        bool Fun = false, bool VictoryOnly = false, Func<PlayerStats, bool>? Eligible = null, bool Participation = false, bool Gold = false)
    {
        public bool CanWin(PlayerStats s) => Eligible?.Invoke(s) ?? true;
        public bool NeedsVictory => LowerIsBetter || VictoryOnly;
        /// Awarded in the current run (not a gold trophy in Blitz).
        public bool Active => !(Gold && NoGold);
    }

    /// The run being played is a Blitz run (1.2.0): gold trophies are left out. Set by the mod at run start.
    public static bool NoGold { get; set; }

    public static readonly Category[] All =
    {
        new("trophy.damage", s => s.DamageDealt),
        new("trophy.biggestHit", s => s.BiggestHit),
        new("trophy.bestCard", s => s.BestCardPlay),
        new("trophy.combo", s => s.MostCardsInTurn),
        new("trophy.kills", s => s.Kills),
        new("trophy.debuffs", s => s.DebuffsApplied.Values.Sum(t => t.Stacks)),
        new("trophy.prevented", s => s.PreventedSelf),
        new("trophy.saved", s => s.SavedForAllies, CoopOnly: true),
        new("trophy.enabled", s => s.DamageEnabledAllies, CoopOnly: true),
        new("trophy.taken", s => s.TakenForAllies, CoopOnly: true),
        new("trophy.energy", s => s.EnergyGiven, CoopOnly: true),
        new("trophy.cards", s => s.CardsGiven, CoopOnly: true),
        new("trophy.untouched", s => s.HpLost, LowerIsBetter: true),
        new("trophy.maxHpGained", s => s.MaxHpGained),
        // Mirror of the Bricklayer (v0.17.28): the least useless block (victory only).
        new("trophy.efficientBlock", s => s.UnusedBlock, LowerIsBetter: true),
        new("trophy.useless", s => s.UnusedBlock, Fun: true),
        // Overkill (v0.17.42, Zaille75): the least (victory only) and the most damage beyond the enemies' HP.
        new("trophy.efficientDamage", s => s.Overkill, LowerIsBetter: true),
        new("trophy.overkill", s => s.Overkill, Fun: true),
        new("trophy.energySurplus", s => s.EnergySurplus + s.EnergyUseless, Fun: true),
        new("trophy.missed", s => s.MissedTotal, Fun: true),
        new("trophy.friendly", s => s.FriendlyDamage + s.MissedByKind.GetValueOrDefault("allyBlockKept"), CoopOnly: true, Fun: true),
        new("trophy.deaths", s => s.Deaths, CoopOnly: true, Fun: true),
        new("trophy.maxHpLost", s => s.MaxHpLost, Fun: true, VictoryOnly: true),
        // Gold and curses (v0.17.36).
        new("trophy.goldGained", s => s.GoldGained, Gold: true),
        new("trophy.goldSpent", s => s.GoldSpent, Fun: true, Gold: true),
        new("trophy.goldLeft", s => s.GoldNow, Fun: true, Gold: true),
        // Relics held at the end of the run (1.2.0, Zaille75).
        new("trophy.relics", s => s.Relics),
        new("trophy.curses", s => s.CursesGained, Fun: true),
        // Chifumi (v0.17.45): the most fights won, the most lost.
        new("trophy.chifumiWon", s => s.ChifumiWon, CoopOnly: true),
        new("trophy.chifumiLost", s => s.ChifumiLost, CoopOnly: true, Fun: true),
        // Zaille75's fun trophies (v0.17.45).
        new("trophy.rests", s => s.RestSiteChoices.GetValueOrDefault("HEAL"), Fun: true),
        new("trophy.turnsDead", s => s.TurnsDead, CoopOnly: true, Fun: true),
        new("trophy.alone", s => s.TurnsAlone, CoopOnly: true, Fun: true),
        new("trophy.oneHp", s => s.TurnsAtOneHp, Fun: true),
        new("trophy.waited", s => Math.Round(s.WaitedSeconds), CoopOnly: true, Fun: true),
        new("trophy.participation", _ => 1, CoopOnly: true, Fun: true, Participation: true),
    };

    /// Every winner of a category (ties included, v0.17.45), best first; empty when nobody scored.
    /// Victory false: the trophies only a victory gives are not awarded (Participation does not count them).
    public static List<(ulong Id, double Value)> Winners(Category c, IReadOnlyDictionary<ulong, PlayerStats> run, bool victory = true)
    {
        if (run.Count == 0 || (c.CoopOnly && run.Count < 2)) return new();
        if (c.Participation)
        {
            // v0.18.9 (Zaille75): only the main trophies count, not the fun ones.
            var won = All.Where(o => !o.Participation && !o.Fun && o.Active && !(o.CoopOnly && run.Count < 2) && (victory || !o.NeedsVictory))
                .SelectMany(o => Winners(o, run)).Select(w => w.Id).ToHashSet();
            return run.Keys.Where(id => !won.Contains(id)).OrderBy(id => id).Select(id => (id, 1.0)).ToList();
        }
        var ranked = run.Where(kv => c.CanWin(kv.Value)).Select(kv => (Id: kv.Key, Value: c.Value(kv.Value))).ToList();
        if (ranked.Count == 0) return new();
        var best = c.LowerIsBetter ? ranked.Min(x => x.Value) : ranked.Max(x => x.Value);
        if (!c.LowerIsBetter && best <= 0) return new();
        return ranked.Where(x => Math.Abs(x.Value - best) < 1e-9).OrderBy(x => x.Id).ToList();
    }

    /// The winner of a category (null when nobody scored, or for a tie at 0).
    public static (ulong Id, double Value)? Winner(Category c, IReadOnlyDictionary<ulong, PlayerStats> run) =>
        Winners(c, run) is { Count: > 0 } w ? w[0] : null;
}

/// All-time records, personal bests and records per character, per category; one run = one value per player.
/// Saved as "key=value|name|date" lines: "<category>.all" for the all-time record, "<category>.<playerId>" for
/// each player's personal best, "<category>.char.<CHARACTER>" for the best of each character (any player).
/// Solo and co-op runs keep separate records: co-op keys start with "coop." (v0.15.2).
public sealed class RecordBook
{
    public sealed record Entry(double Value, string Name, string Date);

    private readonly Dictionary<string, Entry> _entries = new();
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    /// Key prefix: solo or co-op, then the ascension level ("coop.A10."); no level = every level together (v0.17.24).
    private static string Mode(bool coop, int? ascension = null) =>
        (coop ? "coop." : "") + (ascension is { } a ? $"A{a.ToString(Inv)}." : "");

    public Entry? Best(string category, bool coop = false, int? ascension = null) =>
        _entries.GetValueOrDefault($"{Mode(coop, ascension)}{category}.all");
    public Entry? Personal(string category, ulong playerId, bool coop = false, int? ascension = null) =>
        _entries.GetValueOrDefault($"{Mode(coop, ascension)}{category}.{playerId}");
    public Entry? OfCharacter(string category, string character, bool coop = false, int? ascension = null) =>
        _entries.GetValueOrDefault($"{Mode(coop, ascension)}{category}.char.{character}");

    /// Every character's record in a category ("IRONCLAD" → entry).
    public IEnumerable<(string Character, Entry Entry)> Characters(string category, bool coop = false, int? ascension = null)
    {
        var prefix = $"{Mode(coop, ascension)}{category}.char.";
        return _entries.Where(kv => kv.Key.StartsWith(prefix, StringComparison.Ordinal))
            .Select(kv => (kv.Key[prefix.Length..], kv.Value)).OrderBy(x => x.Item1, StringComparer.Ordinal);
    }

    /// What a finished run changed: new records, new personal bests and new character records (at the run's ascension
    /// level when it is given, else every level together).
    public sealed record Update(HashSet<string> NewRecords, HashSet<(string Category, ulong Player)> NewPersonal,
        HashSet<(string Category, string Character)> NewCharacter);

    /// Adds a finished run (co-op when it has 2+ players). Lower-is-better and victory-only categories only count a victory. Zero values never make a record.
    /// Characters: each player's character ("IRONCLAD"…); players without one get no character record.
    /// Ascension: the run's level; its records are kept both for that level and for every level together (v0.17.24).
    public Update Add(IReadOnlyDictionary<ulong, PlayerStats> run, IReadOnlyDictionary<ulong, string> names, bool victory, string date,
        IReadOnlyDictionary<ulong, string>? characters = null, int? ascension = null)
    {
        var coop = run.Count > 1;
        Update? result = null;
        foreach (var level in ascension == null ? new int?[] { null } : new int?[] { null, ascension })
        {
            var update = new Update(new(), new(), new());
            var mode = Mode(coop, level);
            foreach (var c in Trophies.All)
            {
                if (c.Participation || !c.Active || (c.NeedsVictory && !victory)) continue;
                if (c.CoopOnly && run.Count < 2) continue;
                foreach (var (id, s) in run)
                {
                    if (!c.CanWin(s)) continue;
                    var v = c.Value(s);
                    if (!c.LowerIsBetter && v <= 0) continue;
                    var entry = new Entry(v, names.GetValueOrDefault(id, id.ToString(Inv)), date);
                    if (Beats(c, v, Personal(c.Key, id, coop, level)))
                    {
                        _entries[$"{mode}{c.Key}.{id}"] = entry;
                        update.NewPersonal.Add((c.Key, id));
                    }
                    var character = characters?.GetValueOrDefault(id) ?? "";
                    if (character != "" && Beats(c, v, OfCharacter(c.Key, character, coop, level)))
                    {
                        _entries[$"{mode}{c.Key}.char.{character}"] = entry;
                        update.NewCharacter.Add((c.Key, character));
                    }
                    if (Beats(c, v, Best(c.Key, coop, level)))
                    {
                        _entries[$"{mode}{c.Key}.all"] = entry;
                        update.NewRecords.Add(c.Key);
                    }
                }
            }
            result = update;
        }
        return result!;
    }

    /// Clears a category's records (all-time, personal, per character), solo and co-op, every level: a value found to be wrong.
    /// The records of a category that match (1.2.7: set since a given date, "yyyy-MM-dd").
    public void Clear(string category, Func<Entry, bool> which)
    {
        var pattern = new System.Text.RegularExpressions.Regex($@"^(coop\.)?(A\d+\.)?{System.Text.RegularExpressions.Regex.Escape(category)}\.");
        foreach (var key in _entries.Where(kv => pattern.IsMatch(kv.Key) && which(kv.Value)).Select(kv => kv.Key).ToList()) _entries.Remove(key);
    }

    public void Clear(string category)
    {
        var pattern = new System.Text.RegularExpressions.Regex($@"^(coop\.)?(A\d+\.)?{System.Text.RegularExpressions.Regex.Escape(category)}\.");
        foreach (var key in _entries.Keys.Where(k => pattern.IsMatch(k)).ToList()) _entries.Remove(key);
    }

    private static bool Beats(Trophies.Category c, double v, Entry? old) =>
        old == null || (c.LowerIsBetter ? v < old.Value : v > old.Value);

    public string Write() =>
        string.Join('\n', _entries.OrderBy(kv => kv.Key, StringComparer.Ordinal)
            .Select(kv => $"{kv.Key}={kv.Value.Value.ToString("R", Inv)}|{Clean(kv.Value.Name)}|{kv.Value.Date}")) + "\n";

    public static RecordBook Read(string text)
    {
        var book = new RecordBook();
        foreach (var line in text.Split('\n'))
        {
            var eq = line.IndexOf('=');
            if (eq <= 0) continue;
            var parts = line[(eq + 1)..].TrimEnd('\r').Split('|');
            if (parts.Length < 3 || !double.TryParse(parts[0], NumberStyles.Float, Inv, out var v)) continue;
            book._entries[line[..eq]] = new Entry(v, parts[1], parts[2]);
        }
        return book;
    }

    private static string Clean(string s) => s.Replace('|', '/').Replace('\n', ' ').Replace('\r', ' ');
}
