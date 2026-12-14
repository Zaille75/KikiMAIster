namespace KikiMAIster.Core;

/// Turns StatEvents into per-player stats for the turn, combat and run scopes.
/// Pure logic: no game types, single-threaded (the game runs combat on its main thread).
public sealed class StatsEngine
{
    private readonly Dictionary<Scope, Dictionary<ulong, PlayerStats>> _stats = new()
    {
        [Scope.Turn] = new(), [Scope.PreviousTurn] = new(), [Scope.Combat] = new(), [Scope.Run] = new()
    };
    private readonly Dictionary<ulong, PlayerInfo> _players = new();
    private readonly Dictionary<ulong, BlockLedger> _block = new();
    private readonly Dictionary<(int CreatureId, string PowerId), DotLedger> _dots = new();
    private readonly Dictionary<(int CreatureId, string PowerId), FifoLedger> _fifo = new();
    /// Strength each player got from others' debuffs (Dominate), per player it was borrowed from.
    private readonly Dictionary<ulong, Dictionary<ulong, double>> _borrowed = new();
    private readonly Dictionary<int, bool> _hadAlternative = new();
    /// Block cards kept in hand at the end of the player turn, and the HP lost to enemies since.
    private readonly Dictionary<ulong, (string Card, int Block, double Lost)> _blockKept = new();
    /// La grande manœuvre kept this round, and the HP lost since: v0.18.9 (Zaille75), a miss only when the player died with it
    /// in hand (its drawback is real otherwise).
    private readonly Dictionary<ulong, (string Card, int Block, double Lost)> _riskyKept = new();
    private readonly HashSet<ulong> _riskyDied = new();
    /// Enemies that hit a player or pet since the end of the player turn (v0.18.9): one killed by a player's reaction before
    /// its attack ended (Titos's Maîtrise nécrotique) made the block card kept a fair choice.
    private readonly HashSet<int> _enemyAttackers = new();
    /// Powers an enemy lost all at once (v0.18.9, a new form): their ledgers are dropped at the next debuff news on that enemy
    /// or the next round.
    private readonly HashSet<(int CreatureId, string PowerId)> _cleared = new();

    private void ApplyCleared(int? creatureId = null)
    {
        if (_cleared.Count == 0) return;
        foreach (var (id, power) in _cleared.Where(c => creatureId == null || c.CreatureId == creatureId).ToList())
        {
            _cleared.Remove((id, power));
            _fifo.Remove((id, power));
            foreach (var key in _dots.Keys.Where(k => k.CreatureId == id && k.PowerId.StartsWith(power, StringComparison.Ordinal)).ToList())
                _dots.Remove(key);
        }
    }
    /// Block cards for allies kept in hand at the end of the turn, and the HP each ally lost to enemies since.
    private readonly Dictionary<ulong, (string Card, int Block, bool All, Dictionary<ulong, double> Lost)> _allyBlockKept = new();
    /// Each pet's HP by who gave them (Legion of Bone gives pets to allies): pet → giver → HP. Pets are keyed by owner and
    /// creature (1.2.0: a Tisse-Mort can have Titos and Wuppy at once); Actor.Pet(owner, 0) = a pet not identified yet
    /// (adopted by the owner's pet hit next, see PetKey).
    private readonly Dictionary<Actor, Dictionary<ulong, double>> _petHp = new();
    private readonly Dictionary<int, (int Round, BlockChoice Choice)> _choices = new();
    /// Card plays in progress per player (a card can play other cards), and the damage of the outermost play so far.
    private readonly Dictionary<ulong, int> _playDepth = new();
    private readonly Dictionary<ulong, double> _playDamage = new();
    /// Damage avoided by debuffs (Weak…) on the hit about to land, per player hit: resolved by that hit (v0.17.3).
    private readonly Dictionary<ulong, List<DebuffEffect>> _pendingDefense = new();
    /// HP of a player's pet saved by debuffs (v0.17.4): only real once the pet died and its owner then loses HP in the
    /// same fight. Owner → saved effects not yet credited; owners whose pet died since.
    private readonly Dictionary<Actor, List<PetSave>> _petSaved = new();
    private readonly HashSet<Actor> _petDied = new();
    /// Damage an enemy's Strength added to the hit about to land on a player, from a player's relic (Soufre…, v0.17.45): who
    /// owns the relic, which relic, and how much; resolved by that hit.
    private readonly Dictionary<ulong, List<(ulong Owner, string Relic, double Amount)>> _pendingHarm = new();
    /// Enemies already killed in this fight (a kill counts once per enemy, v0.17.38).
    private readonly HashSet<int> _killed = new();
    /// Doom on each enemy, per player who applied it, and the Doom-only cards played on it (v0.18.6).
    private readonly Dictionary<int, Dictionary<ulong, double>> _doom = new();
    private readonly Dictionary<int, List<DoomPlay>> _doomPlays = new();

    /// A Doom-only card: useful as soon as one of its enemies dies of Doom, useless once all of them went another way.
    private sealed class DoomPlay
    {
        public required ulong Player { get; init; }
        public required double Energy { get; init; }
        public HashSet<int> Waiting { get; } = new();
    }
    /// Players who started this round at 1 HP and were not healed since ("Ce n'est qu'une égratinure", v0.18.6).
    private readonly HashSet<ulong> _atOneHp = new();
    /// The same saved pet HP, for the pet's current life only (attacks that grow with the pet's HP: Déchaînement).
    private readonly Dictionary<Actor, List<PetSave>> _petSavedAlive = new();

    /// The key of a pet (1.2.0). A pet actor with its creature: that pet, which also adopts what was recorded for the owner's
    /// unidentified pet. Otherwise (the owner only): the unidentified pet, or the owner's only known pet.
    private Actor PetKey(Actor pet, ulong owner)
    {
        var unknown = Actor.Pet(owner, 0);
        if (pet.Kind == ActorKind.Pet && pet.CreatureId != 0)
        {
            var key = Actor.Pet(owner, pet.CreatureId);
            Adopt(_petHp, unknown, key);
            Adopt(_petSaved, unknown, key);
            Adopt(_petSavedAlive, unknown, key);
            if (_petDied.Remove(unknown)) _petDied.Add(key);
            return key;
        }
        var known = _petHp.Keys.Concat(_petSaved.Keys).Concat(_petSavedAlive.Keys).Where(k => k.PlayerId == owner && k.CreatureId != 0)
            .Distinct().ToList();
        return known.Count == 1 && !_petHp.ContainsKey(unknown) ? known[0] : unknown;
    }

    private static void Adopt<T>(Dictionary<Actor, T> map, Actor from, Actor to)
    {
        if (map.Remove(from, out var value) && !map.ContainsKey(to)) map[to] = value;
    }

    /// Pet HP saved by a debuff (Debuff: who was responsible, resolved at the hit) or by block (v0.17.8: Giver = who gave
    /// that block, the owner included).
    private sealed record PetSave(ulong Giver, double Amount, DebuffEffect? Debuff = null, string Source = "")
    {
        public PetSave Part(double amount) => this with { Amount = amount, Debuff = Debuff == null ? null : Debuff with { Amount = amount } };
    }

    private void AddPetSaves(Actor pet, IEnumerable<PetSave> saves)
    {
        var list = saves.ToList();
        if (!_petSaved.TryGetValue(pet, out var kept)) _petSaved[pet] = kept = new();
        kept.AddRange(list);
        if (!_petSavedAlive.TryGetValue(pet, out var alive)) _petSavedAlive[pet] = alive = new();
        alive.AddRange(list);
    }

    /// A pet save turned real: the debuff's applier gets it as HP prevented, the block's giver as block protection.
    private void CreditPetSave(ulong owner, PetSave save)
    {
        if (save.Debuff != null)
        {
            CreditResolved(save.Debuff);
            return;
        }
        Each(save.Giver, s =>
        {
            PlayerStats.Add(s.BlockStoppedBySource, save.Source, save.Amount);
            if (save.Giver == owner) s.PreventedOwnBlock += save.Amount;
            else
            {
                s.PreventedForAllies += save.Amount;
                PlayerStats.Add(s.SavedPerAlly, AllyKey(owner), save.Amount);
            }
        });
    }
    /// Rock-paper-scissors fights already counted in this run.
    private readonly HashSet<string> _chifumiFights = new();

    public int Round { get; private set; }

    private readonly List<RoundPoint> _timeline = new();
    private readonly List<CombatRecord> _combats = new();
    private int _combatNumber;
    private string _combatName = "";

    /// Finished combats of this run, oldest first.
    public IReadOnlyList<CombatRecord> Combats => _combats;

    /// The last finished combat (null before the first one ends).
    public CombatRecord? LastCombat => _combats.Count > 0 ? _combats[^1] : null;

    /// The combat being played, with a live point for the current round (null outside combat).
    public CombatRecord? CurrentCombat => InCombat
        ? new CombatRecord(_combatNumber, _combatName, null,
            _timeline.Where(p => p.Round < Round).Append(Point(Round)).ToList(), _stats[Scope.Combat])
        : null;
    public bool InCombat { get; private set; }

    /// Block absorbed or removed that no recorded layer covered (should stay 0; non-zero = capture gap).
    public double UnattributedBlock { get; private set; }

    public IReadOnlyDictionary<ulong, PlayerInfo> Players => _players;

    public IReadOnlyDictionary<ulong, PlayerStats> Get(Scope scope) => _stats[scope];

    public PlayerStats Get(Scope scope, ulong playerId) => Stats(scope, playerId);

    public void Handle(StatEvent e)
    {
        switch (e)
        {
            case RunStarted: OnRunStarted(); break;
            case CombatStarted c: OnCombatStarted(c); break;
            case RoundStarted r:
                ApplyCleared();
                OnRoundStarted(r);
                break;
            case CombatEnded c: OnCombatEnded(c); break;
            case DamageDealt d: OnDamage(d); break;
            case BlockGained b: OnBlockGained(b); break;
            case BlockCleared b: OnBlockCleared(b); break;
            case BlockRemoved b: OnBlockRemoved(b); break;
            case BlockObserved b: OnBlockObserved(b); break;
            case PowerChanged p:
                ApplyCleared(p.Target.CreatureId);
                OnPowerChanged(p);
                break;
            case Healed h: OnHealed(h); break;
            case HpLossPrevented h: OnHpLossPrevented(h); break;
            case PetHpGiven p when p.Giver.IsPlayerSide && p.Giver.PlayerId != 0 && p.Amount > 0:
            {
                Each(p.Giver.PlayerId, s => s.PetHpGiven += p.Amount);
                var owner = p.Owner.IsPlayerSide && p.Owner.PlayerId != 0 ? p.Owner.PlayerId : p.Giver.PlayerId;
                var pet = PetKey(p.Pet, owner);
                if (!_petHp.TryGetValue(pet, out var by)) _petHp[pet] = by = new();
                by[p.Giver.PlayerId] = by.GetValueOrDefault(p.Giver.PlayerId) + p.Amount;
                break;
            }
            case DebuffEffect x:
                ApplyCleared(x.Holder.CreatureId);
                OnDebuffEffect(x);
                break;
            case PetHpAttack a when a.Pet.IsPlayerSide && a.Pet.PlayerId != 0: OnPetHpAttack(a); break;
            case PetHpBlock b when b.Receiver.Kind == ActorKind.Player: OnPetHpBlock(b.Receiver.PlayerId, b.Pet); break;
            case StrengthBorrowed b: OnStrengthBorrowed(b); break;
            case StrengthUsed u: OnStrengthUsed(u); break;
            case DamageModifier m when m.Dealer.IsPlayerSide && m.Dealer.PlayerId != 0 && m.Amount > 0: OnDamageModifier(m); break;
            case EnemyStrengthHit h when h.Target.Kind == ActorKind.Player && h.Damage > 0: OnEnemyStrengthHit(h); break;
            case DamageCapped c when c.Dealer.IsPlayerSide && c.Dealer.PlayerId != 0 && c.Amount > 0:
                Each(c.Dealer.PlayerId, s =>
                {
                    s.Overkill += c.Amount;
                    s.DamageCapped += c.Amount;
                });
                break;
            // Cleared lazily: a dying enemy loses its powers before its killing hit is reported (a poison kill keeps its credit).
            case PowersCleared pc:
                foreach (var id in pc.PowerIds) _cleared.Add((pc.Creature.CreatureId, id));
                break;
            case PlayersSeen seen:
                foreach (var p in seen.Players.Where(p => p.Name != "")) _players[p.PlayerId] = p;
                break;
            case PlayerRoundState r when r.Player.Kind == ActorKind.Player && r.Player.PlayerId != 0:
                // v0.18.6 (Zaille75): a turn at 1 HP counts once it ends at 1 HP, without a death or a heal in between.
                if (_atOneHp.Remove(r.Player.PlayerId) && r.Alive && r.Hp == 1) Each(r.Player.PlayerId, s => s.TurnsAtOneHp++);
                if (r.Alive && r.Hp == 1) _atOneHp.Add(r.Player.PlayerId);
                Each(r.Player.PlayerId, s =>
                {
                    if (!r.Alive) s.TurnsDead++;
                    else if (r.Alone) s.TurnsAlone++;
                });
                break;
            case DoomPlayed dp when dp.Player.IsPlayerSide && dp.Player.PlayerId != 0 && dp.Energy > 0:
            {
                var play = new DoomPlay { Player = dp.Player.PlayerId, Energy = dp.Energy };
                foreach (var t in dp.Targets.Where(t => t.IsEnemy))
                {
                    if (!play.Waiting.Add(t.CreatureId)) continue;
                    if (!_doomPlays.TryGetValue(t.CreatureId, out var plays)) _doomPlays[t.CreatureId] = plays = new();
                    plays.Add(play);
                }
                break;
            }
            case WaitedFor w when w.Player.Kind == ActorKind.Player && w.Seconds > 0: Each(w.Player.PlayerId, s => s.WaitedSeconds += w.Seconds); break;
            case StrengthGiven g when g.Amount > 0 && g.Player.Kind == ActorKind.Player && g.Giver.IsPlayerSide:
            {
                if (!_borrowed.TryGetValue(g.Player.PlayerId, out var from)) _borrowed[g.Player.PlayerId] = from = new();
                from[g.Giver.PlayerId] = from.GetValueOrDefault(g.Giver.PlayerId) + g.Amount;
                break;
            }
            case MissedLethal m when m.Player.IsPlayerSide:
                Each(m.Player.PlayerId, s =>
                {
                    s.MissedLethals++;
                    s.MissedLethalTurns.Add(new MissedLethalTurn(Round, m.Cards, m.EnemiesHp, _combatNumber));
                });
                break;
            case WeakAttack w when w.Player.IsPlayerSide:
                Each(w.Player.PlayerId, s =>
                {
                    s.WeakAttacks++;
                    s.WeakAttackPlays.Add(new WeakAttackPlay(Round, w.Played, w.PlayedDamage, w.Better, w.BetterDamage, _combatNumber));
                });
                break;
            case MissedChance m when m.Player.IsPlayerSide && m.Amount > 0: AddMissed(m.Player.PlayerId, m.Kind, m.Args, m.Amount); break;
            case BlockCardKept { Risky: true } k when k.Player.IsPlayerSide && k.Block > 0: _riskyKept[k.Player.PlayerId] = (k.Card, k.Block, 0); break;
            case BlockCardKept k when k.Player.IsPlayerSide && k.Block > 0: _blockKept[k.Player.PlayerId] = (k.Card, k.Block, 0); break;
            case AllyBlockCardKept k when k.Player.IsPlayerSide && k.Block > 0:
                _allyBlockKept[k.Player.PlayerId] = (k.Card, k.Block, k.AllAllies, new());
                break;
            case CardEvent c when c.Player.IsPlayerSide:
                Each(c.Player.PlayerId, s =>
                {
                    switch (c.Action)
                    {
                        case CardAction.Drawn: s.CardsDrawn++; break;
                        case CardAction.Played when !c.Repeat: s.CardsPlayed++; break;
                        case CardAction.Exhausted: s.CardsExhausted++; break;
                        case CardAction.Discarded: s.CardsDiscarded++; break;
                    }
                });
                if (c.Action == CardAction.Played)
                {
                    // Best card play: a new count starts with each card the player chose (not with the cards it plays).
                    // A card played again by Déflagration, Duplication… (v0.17.38) stays the same play and the same card.
                    var depth = _playDepth.GetValueOrDefault(c.Player.PlayerId);
                    if (depth == 0 && !c.Repeat) _playDamage[c.Player.PlayerId] = 0;
                    _playDepth[c.Player.PlayerId] = depth + 1;
                    if (c.Repeat) break;
                    // Most cards in one turn: the turn scope counts this turn's plays.
                    var thisTurn = Stats(Scope.Turn, c.Player.PlayerId).CardsPlayed;
                    Each(c.Player.PlayerId, s => s.MostCardsInTurn = Math.Max(s.MostCardsInTurn, thisTurn));
                }
                break;
            case CardPlayFinished f when f.Player.IsPlayerSide:
                _playDepth[f.Player.PlayerId] = Math.Max(0, _playDepth.GetValueOrDefault(f.Player.PlayerId) - 1);
                break;
            case HelpGiven h when h.Giver.IsPlayerSide && h.Giver.PlayerId != 0 && h.Amount > 0:
                Each(h.Giver.PlayerId, s =>
                {
                    switch (h.Kind)
                    {
                        case "energy": s.EnergyGiven += h.Amount; break;
                        case "cards": s.CardsGiven += h.Amount; break;
                        case "orbs": s.OrbsGiven += h.Amount; break;
                        case "taken": s.TakenForAllies += h.Amount; break;
                        case "energySurplus": s.EnergySurplus += h.Amount; break;
                        case "energyUseless": s.EnergyUseless += h.Amount; break;
                    }
                });
                break;
            case PotionUsed p when p.Player.IsPlayerSide: Each(p.Player.PlayerId, s => s.PotionsUsed++); break;
            case EnergyGained g when g.Player.IsPlayerSide && g.Player.PlayerId != 0 && g.Amount > 0:
                Each(g.Player.PlayerId, s =>
                {
                    s.EnergyGained += g.Amount;
                    PlayerStats.Add(s.EnergyGainedBySource, g.Source, g.Amount);
                });
                break;
            case PlayerDied p when p.Player.Kind == ActorKind.Player: Each(p.Player.PlayerId, s => s.Deaths++); break;
            case ChifumiFought f when f.Winner.IsPlayerSide && _chifumiFights.Add(f.FightId):
                foreach (var p in f.Players.Where(p => p.IsPlayerSide).Select(p => p.PlayerId).Distinct())
                {
                    var s = Stats(Scope.Run, p);
                    s.ChifumiPlayed++;
                    if (p == f.Winner.PlayerId) s.ChifumiWon++;
                    s.ChifumiLongest = Math.Max(s.ChifumiLongest, f.Rounds);
                    foreach (var move in f.Moves?.GetValueOrDefault(p) ?? Array.Empty<string>()) PlayerStats.Add(s.ChifumiMoves, move, 1);
                }
                break;
            case RunHistoryRead h when h.Player.IsPlayerSide && h.Player.PlayerId != 0:
            {
                // Run scope only: the game's history covers the whole run (campfires and events happen outside combat).
                var s = Stats(Scope.Run, h.Player.PlayerId);
                s.MaxHpGained = h.MaxHpGained;
                s.MaxHpLost = h.MaxHpLost;
                s.HpLostOutsideBy.Clear();
                foreach (var (k, v) in h.HpLostOutside ?? new Dictionary<string, double>()) s.HpLostOutsideBy[k] = v;
                s.HpLostOutside = s.HpLostOutsideBy.Values.Sum();
                s.HealedOutsideBy.Clear();
                foreach (var (k, v) in h.HealedOutside ?? new Dictionary<string, double>()) s.HealedOutsideBy[k] = v;
                AddPreFight(s);
                if (h.Economy is { } eco)
                {
                    s.GoldGained = eco.GoldGained;
                    s.GoldSpent = eco.GoldSpent;
                    s.GoldLost = eco.GoldLost;
                    s.GoldStolen = eco.GoldStolen;
                    s.GoldPeak = eco.GoldPeak;
                    s.GoldNow = eco.GoldNow;
                    s.CursesGained = eco.CursesGained;
                    s.CursesRemoved = eco.CursesRemoved;
                    s.Purchases = eco.Purchases;
                    s.Relics = eco.Relics;
                }
                s.RestSiteChoices.Clear();
                foreach (var (k, v) in h.RestSiteChoices) s.RestSiteChoices[k] = v;
                if (h.CardPicks != null)
                {
                    s.CardPicks.Clear();
                    foreach (var (k, v) in h.CardPicks) s.CardPicks[k] = v;
                }
                break;
            }
            case PreFightEvent p when p.Player.IsPlayerSide && p.Player.PlayerId != 0:
            {
                var s = Stats(Scope.Run, p.Player.PlayerId);
                if (!s.PreFightFloors.TryAdd(p.Key, 1)) break;
                s.PreFightHpLost += p.Lost;
                s.PreFightHealed += p.Healed;
                if (p.Lost > 0) PlayerStats.Add(s.HpLostOutsideBy, "event", p.Lost);
                if (p.Healed > 0) PlayerStats.Add(s.HealedOutsideBy, "event", p.Healed);
                s.HpLostOutside += p.Lost;
                s.HealedOutside += p.Healed;
                break;
            }
            case DamagePart part when part.Dealer.IsPlayerSide && part.Dealer.PlayerId != 0 && part.Amount > 0:
                Each(part.Dealer.PlayerId, s => PlayerStats.Add(s.DamageByEnchantment, part.Key, part.Amount));
                break;
            case AfterFightHealed a when a.Player.Kind == ActorKind.Player && a.Amount > 0:
            {
                var s = Stats(Scope.Run, a.Player.PlayerId);
                s.AfterFightHealed += a.Amount;
                PlayerStats.Add(s.HealedOutsideBy, "afterFight", a.Amount);
                s.HealedOutside += a.Amount;
                break;
            }
            case BlockEnabled b when b.Receiver.Kind == ActorKind.Player && b.Enabler.Kind == ActorKind.Player && b.Amount > 0 &&
                                     b.Enabler.PlayerId != b.Receiver.PlayerId:
                OnBlockEnabled(b.Receiver.PlayerId, b.Enabler.PlayerId, b.Amount);
                break;
            case BlockPlayResolved r:
                _hadAlternative[r.PlayId] = r.HadAlternative;
                if (r.Choice != null) _choices[r.PlayId] = (Round, r.Choice);
                break;
        }
    }

    /// The history skips floors with a fight: what an event did just before its fight is added on top (v0.17.36).
    /// Heals right after a won fight (Sang ardent…, v0.17.38) are not in that part of the history either.
    private static void AddPreFight(PlayerStats s)
    {
        if (s.PreFightHpLost > 0) PlayerStats.Add(s.HpLostOutsideBy, "event", s.PreFightHpLost);
        if (s.PreFightHealed > 0) PlayerStats.Add(s.HealedOutsideBy, "event", s.PreFightHealed);
        if (s.AfterFightHealed > 0) PlayerStats.Add(s.HealedOutsideBy, "afterFight", s.AfterFightHealed);
        s.HpLostOutside = s.HpLostOutsideBy.Values.Sum();
        s.HealedOutside = s.HealedOutsideBy.Values.Sum();
    }

    private void OnRunStarted()
    {
        foreach (var scope in _stats.Keys.ToList()) _stats[scope] = new();
        _players.Clear();
        _combats.Clear();
        _combatNumber = 0;
        _chifumiFights.Clear();
        ResetCombatState();
    }

    /// Puts back the run totals and finished combats saved before a Save & Quit (see RunSnapshot). Call right after RunStarted.
    public void RestoreRun(IEnumerable<PlayerInfo> players, IReadOnlyDictionary<ulong, PlayerStats> runStats,
        IEnumerable<CombatRecord>? combats = null)
    {
        foreach (var p in players) _players[p.PlayerId] = p;
        foreach (var (id, s) in runStats) _stats[Scope.Run][id] = s;
        _combats.Clear();
        _combats.AddRange((combats ?? Array.Empty<CombatRecord>()).OrderBy(c => c.Number));
        _combatNumber = _combats.Count > 0 ? _combats[^1].Number : 0;
    }

    private void OnCombatStarted(CombatStarted c)
    {
        // New dictionaries: the finished combat keeps its stats in its CombatRecord.
        _stats[Scope.Turn] = new();
        _stats[Scope.PreviousTurn] = new();
        _stats[Scope.Combat] = new();
        ResetCombatState();
        InCombat = true;
        foreach (var p in c.Players)
        {
            _players[p.PlayerId] = p;
            // Make every player visible in all scopes, even with zero stats.
            foreach (var scope in _stats.Keys) Stats(scope, p.PlayerId);
        }
        _timeline.Clear();
        _combatNumber++;
        _combatName = c.Name;
        AddRoundPoint(0);
    }

    private void OnRoundStarted(RoundStarted r)
    {
        FlushDefense();
        ResolveBlockKept();
        _playDepth.Clear();
        _playDamage.Clear();
        // A new round closes the previous one on the chart.
        if (InCombat && r.Round > 1 && _timeline[^1].Round < r.Round - 1) AddRoundPoint(r.Round - 1);
        Round = r.Round;
        FreezeTurn();
    }

    /// The round that just ended becomes "previous turn"; a fresh "turn" starts.
    private void FreezeTurn()
    {
        var finished = _stats[Scope.Turn];
        _stats[Scope.Turn] = new Dictionary<ulong, PlayerStats>();
        if (finished.Count == 0) return;
        _stats[Scope.PreviousTurn] = finished;
        foreach (var id in finished.Keys) Stats(Scope.Turn, id);
    }

    private void AddRoundPoint(int round) => _timeline.Add(Point(round));

    private RoundPoint Point(int round) =>
        new(round, _stats[Scope.Combat].ToDictionary(kv => kv.Key, kv => RoundTotals.Of(kv.Value)));

    private void OnCombatEnded(CombatEnded c)
    {
        // Fight length (v0.17.39): rounds played and real time, per fight and in total over the run.
        if (InCombat)
            foreach (var id in _stats[Scope.Combat].Keys)
            {
                var s = Stats(Scope.Combat, id);
                s.FightTurns = Round;
                s.FightSeconds = c.Seconds;
                var r = Stats(Scope.Run, id);
                r.FightTurns += Round;
                r.FightSeconds += c.Seconds;
                r.FightsTimed++;
            }
        FlushDefense();
        ResolveBlockKept(combatEnded: true);
        // Turn at 1 HP: a won fight ends it; Doom still on enemies did nothing.
        if (c.Victory) foreach (var id in _atOneHp) Each(id, s => s.TurnsAtOneHp++);
        _atOneHp.Clear();
        foreach (var enemy in _doom.Keys.Concat(_doomPlays.Keys).Distinct().ToList()) DoomUseless(enemy);
        // Block left at the end of combat counts as wasted / useless help (spec §F, decision F2).
        foreach (var (owner, ledger) in _block)
            foreach (var layer in ledger.Clear())
                CreditUnused(owner, layer, layer.Amount);
        if (InCombat)
        {
            FreezeTurn();
            if (_timeline.Count == 0 || _timeline[^1].Round < Round) AddRoundPoint(Round);
            else _timeline[^1] = Point(_timeline[^1].Round);
            _combats.Add(new CombatRecord(_combatNumber, _combatName, c.Victory, _timeline.ToList(), _stats[Scope.Combat]));
        }
        InCombat = false;
    }

    private void ResetCombatState()
    {
        Round = 0;
        _block.Clear();
        _dots.Clear();
        _fifo.Clear();
        _borrowed.Clear();
        _hadAlternative.Clear();
        _choices.Clear();
        _blockKept.Clear();
        _allyBlockKept.Clear();
        _riskyKept.Clear();
        _riskyDied.Clear();
        _enemyAttackers.Clear();
        _cleared.Clear();
        _petHp.Clear();
        _playDepth.Clear();
        _playDamage.Clear();
        _pendingDefense.Clear();
        _petSaved.Clear();
        _petDied.Clear();
        _petSavedAlive.Clear();
        _killed.Clear();
        _pendingHarm.Clear();
        _doom.Clear();
        _doomPlays.Clear();
        _atOneHp.Clear();
    }

    // ---------- Damage ----------

    private void OnDamage(DamageDealt d)
    {
        if (d.Dealer.IsEnemy && d.Target.IsPlayerSide) _enemyAttackers.Add(d.Dealer.CreatureId);
        // An enemy that attacked killed by a player's reaction before its attack ended (v0.18.9, Zaille75): the block card that
        // player kept may have been what let it die (Titos's damage given back).
        if (d.Target.IsEnemy && d.Killed && d.Dealer.IsPlayerSide && _enemyAttackers.Contains(d.Target.CreatureId))
            _blockKept.Remove(d.Dealer.PlayerId);
        if (d.Target.IsEnemy) OnDamageToEnemy(d);
        else if (d.Target.IsPlayerSide) OnDamageToPlayerSide(d);
    }

    private void OnDamageToEnemy(DamageDealt d)
    {
        if (d.Killed)
        {
            // Died of Doom: the Doom on it (and the Doom-only cards played on it) did their job; any other death wasted them.
            if (d.Source.ToString() == "DamageOverTime:DOOM_POWER") DoomUseful(d.Target.CreatureId);
            else DoomUseless(d.Target.CreatureId);
        }
        if (d.Source.Kind == SourceKind.DamageOverTime && d.Dealer.IsPlayerSide)
        {
            // A damage-over-time debuff kept per applier (Strangle): the capture already knows whose it is.
            CreditEnemyDamage(d.Dealer.PlayerId, d, 1, d.Source.ToString(), isDot: true);
            if (d.Killed) CreditKill(d.Dealer.PlayerId, d.Target);
            return;
        }
        if (d.Source.Kind == SourceKind.DamageOverTime)
        {
            if (!_dots.TryGetValue((d.Target.CreatureId, d.Source.Id), out var dot)) return;
            var shares = dot.Shares().Where(s => s.ApplierId != 0).ToList();
            // Stacks from a potion (Powdered Demise…) count as potion damage.
            foreach (var (applier, origin, share) in shares)
                CreditEnemyDamage(applier, d, share, origin != "" ? origin : d.Source.ToString(), isDot: origin == "");
            // Stacks applied thanks to an ally's buff (Concoct): the damage stays the applier's, the ally enabled it.
            foreach (var (key, share) in dot.Detailed().Where(x => x.Key.Applier != 0 && x.Key.Enabler != 0))
                Each(key.Enabler, s =>
                {
                    s.DamageEnabledAllies += d.Hp * share;
                    PlayerStats.Add(s.EnabledPerAlly, AllyKey(key.Applier), d.Hp * share);
                    PlayerStats.Add(s.DebuffEffectBySource, key.EnablerSource, d.Hp * share);
                });
            if (d.Killed && shares.Count > 0)
                CreditKill(shares.MaxBy(s => s.Share).ApplierId, d.Target);
            return;
        }
        if (!d.Dealer.IsPlayerSide) return;
        if (d.Dealer.Kind == ActorKind.Pet) CreditEnemyDamage(d.Dealer.PlayerId, d, 1, "Pet", isDot: false);
        else if (d.Source.Kind == SourceKind.Power && _dots.TryGetValue((d.Dealer.CreatureId, d.Source.Id), out var stacks))
        {
            // A power the player got from a potion (Thorns from Liquid Bronze…): that share counts as potion damage.
            var byOrigin = stacks.Shares().GroupBy(s => s.Origin).Select(g => (Origin: g.Key, Share: g.Sum(s => s.Share))).ToList();
            if (byOrigin.Count == 0) byOrigin.Add(("", 1));
            foreach (var (origin, share) in byOrigin)
                CreditEnemyDamage(d.Dealer.PlayerId, d, share, origin != "" ? origin : d.Source.ToString(), isDot: false);
        }
        else CreditEnemyDamage(d.Dealer.PlayerId, d, 1, d.Source.ToString(), isDot: false);
        if (d.Killed) CreditKill(d.Dealer.PlayerId, d.Target);
        // Best card play: the card's hits (its pet's too), until the player chooses another card (late reports included).
        if (d.Source.Kind == SourceKind.Card && _playDamage.TryGetValue(d.Dealer.PlayerId, out var sum))
        {
            sum += d.Hp + d.Blocked + d.Overkill;
            _playDamage[d.Dealer.PlayerId] = sum;
            Each(d.Dealer.PlayerId, s => s.BestCardPlay = Math.Max(s.BestCardPlay, sum));
        }
    }

    /// One kill per enemy and fight (v0.17.38): an enemy that comes back (Reconnexion, Adaptable…) is killed once.
    private void CreditKill(ulong playerId, Actor enemy)
    {
        if (_killed.Add(enemy.CreatureId)) Each(playerId, s => s.Kills++);
    }

    private void CreditEnemyDamage(ulong playerId, DamageDealt d, double share, string sourceKey, bool isDot)
    {
        Each(playerId, s =>
        {
            s.DamageDealt += d.Hp * share;
            s.DamageIntoBlock += d.Blocked * share;
            s.Overkill += d.Overkill * share;
            if (d.OverkillAvoidable) s.OverkillAvoidable += d.Overkill * share;
            s.BiggestHit = Math.Max(s.BiggestHit, (d.Hp + d.Blocked + d.Overkill) * share);
            PlayerStats.Add(s.DamageBySource, sourceKey, d.Hp * share);
            if (isDot) s.DotDamage += d.Hp * share;
        });
    }

    private void OnDamageToPlayerSide(DamageDealt d)
    {
        var owner = d.Target.PlayerId;
        var isPet = d.Target.Kind == ActorKind.Pet;
        var pet = isPet ? PetKey(d.Target, owner) : default;
        // The owner killing their own pet (Sacrifice, v0.17.38): its HP stopped nothing. Only a pet death; what it had saved
        // (debuffs, block) is thrown away with it.
        if (isPet && d.Dealer.Kind == ActorKind.Player && d.Dealer.PlayerId == owner)
        {
            if (d.Killed)
            {
                Each(owner, s => s.PetDeaths++);
                _petHp.Remove(pet);
                _petSaved.Remove(pet);
                _petSavedAlive.Remove(pet);
            }
            return;
        }
        ResolveDefense(owner, d.Blocked, d.Hp, isPet ? pet : null);
        if (isPet && d.Killed)
        {
            _petDied.Add(pet);
            _petSavedAlive.Remove(pet);
        }
        else if (d.Target.Kind == ActorKind.Player && d.Dealer.IsEnemy && d.Hp > 0 && _petDied.Any(k => k.PlayerId == owner)) ReleasePetSaved(owner, d.Hp);

        // Pets use their owner's block (the game blocks pet damage with the owner's block).
        if (d.Blocked > 0)
        {
            ConsumeBlock(owner, d.Blocked, (layer, taken) =>
            {
                layer.Absorbed += taken;
                // Block an ally enabled (Sacrifice from pet HP they gave): what it stopped is HP they saved.
                foreach (var (ally, share) in layer.Enablers ?? new Dictionary<ulong, double>())
                    Each(ally, s =>
                    {
                        s.SavedByEnabledBlock += taken * share;
                        PlayerStats.Add(s.SavedPerAlly, AllyKey(owner), taken * share);
                    });
                // Block on a hit aimed at the pet saved the pet's HP: it counts like a debuff's saving (v0.17.8), once the
                // pet died and its owner loses HP, and for attacks that grow with the pet's HP.
                if (isPet)
                {
                    AddPetSaves(pet, new[] { new PetSave(layer.GiverId, taken, Source: layer.Source) });
                    return;
                }
                Each(layer.GiverId, s =>
                {
                    PlayerStats.Add(s.BlockStoppedBySource, layer.Source, taken);
                    if (layer.GiverId == owner) s.PreventedOwnBlock += taken;
                    else
                    {
                        s.PreventedForAllies += taken;
                        PlayerStats.Add(s.SavedPerAlly, AllyKey(owner), taken);
                    }
                });
            });
            Each(owner, s => s.DamageBlocked += d.Blocked);
            // A pet killed by this hit: its life's savings (just added) are gone for its HP-based attacks.
            if (isPet && d.Killed) _petSavedAlive.Remove(pet);
        }

        if (d.Target.Kind == ActorKind.Pet)
        {
            // Damage a pet takes instead of its owner is protection, not damage taken (Q5). The part from HP an ally
            // gave the pet is that ally's help (spec §D2).
            var by = _petHp.GetValueOrDefault(pet);
            var total = by?.Values.Sum() ?? 0;
            double own = d.Hp;
            if (by != null && total > 0)
                foreach (var (giver, hp) in by.Where(kv => kv.Key != owner))
                {
                    var part = d.Hp * hp / total;
                    own -= part;
                    Each(giver, s =>
                    {
                        s.PetAbsorbedForAllies += part;
                        PlayerStats.Add(s.SavedPerAlly, AllyKey(owner), part);
                    });
                }
            Each(owner, s =>
            {
                s.AbsorbedByPet += own;
                if (d.Killed) s.PetDeaths++;
            });
            if (d.Killed) _petHp.Remove(pet);
            return;
        }

        if (d.Hp > 0)
        {
            var kind = d.Kind != "" ? d.Kind
                : d.Dealer.IsPlayerSide && d.Dealer.PlayerId == owner ? "self"
                : d.Dealer.IsPlayerSide ? "ally"
                : d.Dealer.IsEnemy ? "attack" : "other";
            Each(owner, s => PlayerStats.Add(s.HpLostByKind, kind, d.Hp));
        }
        if (d.Dealer.IsEnemy)
        {
            Each(owner, s => s.HpLostFromEnemies += d.Hp);
            ResolveHarm(owner, d.Hp);
            if (_blockKept.TryGetValue(owner, out var kept)) _blockKept[owner] = kept with { Lost = kept.Lost + d.Hp };
            if (_riskyKept.TryGetValue(owner, out var risky))
            {
                _riskyKept[owner] = risky with { Lost = risky.Lost + d.Hp };
                if (d.Killed) _riskyDied.Add(owner);
            }
            foreach (var (giver, allyKept) in _allyBlockKept)
                if (giver != owner) allyKept.Lost[owner] = allyKept.Lost.GetValueOrDefault(owner) + d.Hp;
        }
        else if (d.Dealer.IsPlayerSide && d.Dealer.PlayerId == owner)
        {
            Each(owner, s =>
            {
                s.HpLostFromSelf += d.Hp;
                s.SelfDamage += d.Hp;
                PlayerStats.Add(s.SelfDamageBySource, d.Source.ToString(), d.Hp);
            });
        }
        else if (d.Dealer.IsPlayerSide)
        {
            Each(owner, s =>
            {
                s.HpLostFromAllies += d.Hp;
                PlayerStats.Add(s.HpLostPerAlly, AllyKey(d.Dealer.PlayerId), d.Hp);
            });
            Each(d.Dealer.PlayerId, s => s.FriendlyDamage += d.Hp);
        }
        else
        {
            Each(owner, s => s.HpLostOther += d.Hp);
        }
    }

    // ---------- Block ----------

    private void OnBlockGained(BlockGained b)
    {
        if (!b.Receiver.IsPlayerSide || b.Amount <= 0) return;
        var owner = b.Receiver.PlayerId;
        var giver = b.Giver.IsPlayerSide ? b.Giver.PlayerId : owner;
        // Plating gives its block at the end of the turn, known in advance: it counts as already there, so it absorbs
        // first and a block card the Plating made unnecessary can be gâché (spec 01-metrics §F, v0.17.0).
        // A relic's or potion's share (Dexterity it gave, Placage from Gorgerette…) is its own layer (v0.17.45).
        foreach (var (source, amount) in BlockParts(b))
            Ledger(owner).Add(giver, amount, Round, b.PlayId, first: b.Source == Source.Power(PlatingPowerId), source: source);
        Each(giver, s =>
        {
            if (giver == owner) s.BlockGainedSelf += b.Amount;
            else s.BlockGivenToAllies += b.Amount;
        });
    }

    internal const string PlatingPowerId = "PLATING_POWER";
    internal const string DexterityPowerId = "DEXTERITY_POWER";
    internal const string StrengthPowerId = "STRENGTH_POWER";
    internal const string FocusPowerId = "FOCUS_POWER";

    /// The block gained split by where it came from (v0.17.45): the Dexterity part and a power's block go to the relics or
    /// potions that gave those stacks, in proportion; the rest stays with the block's source.
    private List<(string Source, double Amount)> BlockParts(BlockGained b)
    {
        var main = b.Source.ToString();
        var parts = new List<(string, double)>();
        double moved = 0;
        void Split(string powerId, double amount)
        {
            if (amount <= 0) return;
            foreach (var (origin, share) in GivenShares(b.Receiver.CreatureId, powerId))
            {
                parts.Add((origin, amount * share));
                moved += amount * share;
            }
        }
        Split(b.Source.Kind == SourceKind.Orb ? FocusPowerId : DexterityPowerId, Math.Min(b.Dexterity, b.Amount));
        if (b.Source.Kind == SourceKind.Power) Split(b.Source.Id, b.Amount - moved);
        parts.Insert(0, (main, b.Amount - moved));
        return parts;
    }

    /// The shares of a power's stacks on a creature that a relic or a potion gave (v0.17.45), by "Relic:…" / "Potion:…".
    private IEnumerable<(string Origin, double Share)> GivenShares(int creatureId, string powerId) =>
        !_dots.TryGetValue((creatureId, powerId), out var ledger) ? Enumerable.Empty<(string, double)>()
            : ledger.Shares().Where(x => x.Origin != "").GroupBy(x => x.Origin).Select(g => (g.Key, g.Sum(x => x.Share)));

    /// Part of a hit moves from the card (or pet) that dealt it to the relic or potion it is due to (v0.17.45): the total
    /// damage stays the same.
    private void MoveDamage(ulong playerId, string from, string to, double amount)
    {
        if (amount <= 0 || from == "" || from == to) return;
        Each(playerId, s =>
        {
            PlayerStats.Add(s.DamageBySource, from, -amount);
            PlayerStats.Add(s.DamageBySource, to, amount);
        });
    }

    /// A modifier of a player's hit: a relic's own part moves to it; a power's part moves to the relics / potions that gave
    /// its stacks.
    private void OnDamageModifier(DamageModifier m)
    {
        if (m.Modifier.StartsWith("Relic:", StringComparison.Ordinal))
        {
            MoveDamage(m.Dealer.PlayerId, m.HitSource, m.Modifier, m.Amount);
            return;
        }
        var powerId = m.Modifier.StartsWith("Power:", StringComparison.Ordinal) ? m.Modifier[6..] : m.Modifier;
        var given = 0.0;
        foreach (var (origin, share) in GivenShares(m.Dealer.CreatureId, powerId))
        {
            MoveDamage(m.Dealer.PlayerId, m.HitSource, origin, m.Amount * share);
            given += share;
        }
        // Powers adding damage to some cards (v0.18.9, Zaille75: Précision on the Surins): the rest of their part is power damage.
        if (CardDamagePowers.Contains(powerId) && given < 1)
            MoveDamage(m.Dealer.PlayerId, m.HitSource, $"Power:{powerId}", m.Amount * (1 - given));
    }

    private static readonly HashSet<string> CardDamagePowers = new() { "ACCURACY_POWER", "PHANTOM_BLADES_POWER" };

    /// An enemy's Strength made its hit bigger: the share a player's relic gave it waits for the hit (v0.17.45).
    private void OnEnemyStrengthHit(EnemyStrengthHit h)
    {
        if (!_dots.TryGetValue((h.Enemy.CreatureId, StrengthPowerId), out var ledger)) return;
        var parts = ledger.Shares().Where(x => x.ApplierId != 0 && x.Origin.StartsWith("Relic:", StringComparison.Ordinal))
            .Select(x => (x.ApplierId, x.Origin, h.Damage * x.Share)).ToList();
        if (parts.Count == 0) return;
        if (!_pendingHarm.TryGetValue(h.Target.PlayerId, out var list)) _pendingHarm[h.Target.PlayerId] = list = new();
        list.AddRange(parts);
    }

    /// The hit landed: the HP the relic's Strength added (at most the HP lost) are charged to the relic's owner, as damage
    /// they did to themself or to that ally, instead of the enemy's (v0.17.45).
    private void ResolveHarm(ulong target, double hpLost)
    {
        if (!_pendingHarm.Remove(target, out var parts) || hpLost <= 0) return;
        var total = parts.Sum(x => x.Amount);
        if (total <= 0) return;
        var scale = Math.Min(1, hpLost / total);
        foreach (var (owner, relic, amount) in parts)
        {
            var x = amount * scale;
            Each(target, s =>
            {
                s.HpLostFromEnemies -= x;
                PlayerStats.Add(s.HpLostByKind, "attack", -x);
                if (owner == target)
                {
                    s.HpLostFromSelf += x;
                    s.SelfDamage += x;
                    PlayerStats.Add(s.HpLostByKind, "self", x);
                }
                else
                {
                    s.HpLostFromAllies += x;
                    PlayerStats.Add(s.HpLostByKind, "ally", x);
                }
            });
            if (owner != target) Each(owner, s => s.FriendlyDamage += x);
            Each(owner, s => PlayerStats.Add(s.HarmByRelic, relic, x));
        }
    }

    private void OnBlockCleared(BlockCleared b)
    {
        if (!b.Creature.IsPlayerSide) return;
        var owner = b.Creature.PlayerId;
        foreach (var layer in Ledger(owner).Clear()) CreditUnused(owner, layer, layer.Amount);
    }

    private void OnBlockObserved(BlockObserved b)
    {
        if (!b.Creature.IsPlayerSide) return;
        var owner = b.Creature.PlayerId;
        var excess = Ledger(owner).Total - b.ActualBlock;
        if (excess <= 0) return;
        foreach (var (layer, taken) in Ledger(owner).Consume(excess)) CreditUnused(owner, layer, taken);
    }

    private void OnBlockRemoved(BlockRemoved b)
    {
        if (!b.Creature.IsPlayerSide || b.Amount <= 0) return;
        var owner = b.Creature.PlayerId;
        ConsumeBlock(owner, b.Amount, (layer, taken) =>
        {
            if (b.SpentByCard) Each(layer.GiverId, s => s.BlockSpent += taken);
            else CreditUnused(owner, layer, taken);
        });
    }

    private void ConsumeBlock(ulong owner, double amount, Action<BlockLedger.Layer, double> onTaken)
    {
        // Block from a play that had an alternative absorbs last: orbs, relics, powers and the block cards that had no
        // alternative are used first, so the replaceable card is the one left unused (Givre orbs, spec F3, v0.17.32).
        var taken = Ledger(owner).Consume(amount, l => _hadAlternative.GetValueOrDefault(l.PlayId));
        foreach (var (layer, t) in taken) onTaken(layer, t);
        UnattributedBlock += amount - taken.Sum(x => x.Taken);
    }

    /// Block that never absorbed anything: wasted (own) or useless help (given by an ally).
    /// The turn scope only gets it if the block was created this round.
    private void CreditUnused(ulong owner, BlockLedger.Layer layer, double amount)
    {
        if (amount <= 0) return;
        // Wasted only when the play was resolved with a real alternative and its block stopped nothing; anything else
        // is useless (block that absorbed part of the damage was needed: its leftover is overshoot, spec F3).
        var wasted = _hadAlternative.GetValueOrDefault(layer.PlayId) && layer.Absorbed <= 0;
        var toAlly = layer.GiverId != owner;
        var hasChoice = _choices.TryGetValue(layer.PlayId, out var choice);
        Action<PlayerStats> credit = s =>
        {
            if (wasted) s.WastedBlock += amount;
            else s.UselessBlock += amount;
            if (!wasted && (layer.Absorbed > 0 || layer.PlayId == 0)) s.UnavoidableBlock += amount;
            PlayerStats.Add(s.BlockUnusedBySource, layer.Source, amount);
            if (toAlly) s.UnusedGivenToAllies += amount;
            if (wasted && hasChoice && PlayerStats.AddWasted(s.WastedPlays, layer.PlayId, layer.Round, choice.Choice, amount, _combatNumber))
                s.WastedPlayCount++;
        };
        credit(Stats(Scope.Combat, layer.GiverId));
        credit(Stats(Scope.Run, layer.GiverId));
        // Block is found unused when the next round starts: it belongs to the round it was played in.
        if (layer.Round == Round) credit(Stats(Scope.Turn, layer.GiverId));
        else if (layer.Round == Round - 1) credit(Stats(Scope.PreviousTurn, layer.GiverId));
    }

    private void OnHpLossPrevented(HpLossPrevented h)
    {
        if (h.Amount <= 0 || !h.Target.IsPlayerSide || h.Target.PlayerId == 0) return;
        Each(h.Target.PlayerId, s =>
        {
            s.PreventedByEffects += h.Amount;
            PlayerStats.Add(s.PreventedByEffectSource, h.SourceId, h.Amount);
        });
    }

    // ---------- Powers & healing ----------

    private void DoomUseful(int enemy)
    {
        _doom.Remove(enemy);
        if (!_doomPlays.Remove(enemy, out var plays)) return;
        // Its other enemies no longer decide anything for these cards.
        foreach (var play in plays)
            foreach (var other in play.Waiting.Where(e => e != enemy))
                _doomPlays.GetValueOrDefault(other)?.Remove(play);
    }

    /// An enemy died some other way, or the fight ended: its Doom was useless, and so was the energy of the Doom-only cards
    /// played on it (counted in Énergie inutile, v0.18.6).
    private void DoomUseless(int enemy)
    {
        if (_doom.Remove(enemy, out var byPlayer))
            foreach (var (player, stacks) in byPlayer) Each(player, s => s.DoomUseless += stacks);
        if (!_doomPlays.Remove(enemy, out var plays)) return;
        // Cards on several enemies wait until the last of them goes.
        foreach (var play in plays)
            if (play.Waiting.Remove(enemy) && play.Waiting.Count == 0) Each(play.Player, s => s.EnergyUseless += play.Energy);
    }

    /// Debuffs whose amount is a percentage, not stacks (1.2.7): Antipathie (DISLIKE_YOU_POWER, the Fool).
    public static readonly HashSet<string> PercentDebuffs = new() { "DISLIKE_YOU_POWER" };

    private void OnPowerChanged(PowerChanged p)
    {
        if (p.PowerId == "DOOM_POWER" && p.Target.IsEnemy && p.Applier.IsPlayerSide && p.Applier.PlayerId != 0 && p.Amount > 0)
        {
            if (!_doom.TryGetValue(p.Target.CreatureId, out var byPlayer)) _doom[p.Target.CreatureId] = byPlayer = new();
            byPlayer[p.Applier.PlayerId] = byPlayer.GetValueOrDefault(p.Applier.PlayerId) + p.Amount;
            Each(p.Applier.PlayerId, s => s.DoomApplied += p.Amount);
        }
        // Who applied each power's stacks, and from what origin: damage-over-time split, potion powers (Thorns…).
        var applierId = p.Applier.IsPlayerSide ? p.Applier.PlayerId : 0;
        var enabler = p.EnabledBy.IsPlayerSide && p.EnabledBy.PlayerId != applierId ? p.EnabledBy.PlayerId : 0;
        Dot(p.Target.CreatureId, p.PowerId).Apply(applierId, p.Amount, p.Origin, enabler, p.EnabledSource);
        if (p.IsDebuff) Fifo(p.Target.CreatureId, p.PowerId).Apply(applierId, p.Amount, p.Origin);
        if (p.Amount <= 0 || !p.IsDebuff) return;

        // 1.2.7 (Zaille75): a debuff whose amount is a percentage (Antipathie: 50 / 75 %) counts 1 stack per application.
        if (p.Applier.IsPlayerSide && p.Target.IsEnemy)
            Each(p.Applier.PlayerId, s => PlayerStats.AddPower(s.DebuffsApplied, p.PowerId, PercentDebuffs.Contains(p.PowerId) ? 1 : p.Amount));
        else if (p.Applier.IsPlayerSide && p.Target.IsPlayerSide && p.Applier.PlayerId == p.Target.PlayerId)
            Each(p.Applier.PlayerId, s => PlayerStats.AddPower(s.SelfDebuffs, p.PowerId, p.Amount));
        else if (p.Applier.IsPlayerSide && p.Target.IsPlayerSide)
            Each(p.Applier.PlayerId, s => PlayerStats.AddPower(s.FriendlyDebuffs, p.PowerId, p.Amount));
        else if (p.Target.IsPlayerSide && p.Target.Kind == ActorKind.Player)
            Each(p.Target.PlayerId, s => PlayerStats.AddPower(s.DebuffsReceived, p.PowerId, p.Amount));
    }

    /// Damage avoided by debuffs counts only for the HP it really saved (v0.17.3, spec §B2): what would have gone
    /// through the block without them. It is known when the hit lands: Blocked + Hp is the hit with the debuffs.
    private void ResolveDefense(ulong owner, double blocked, double hp, Actor? pet = null)
    {
        if (!_pendingDefense.Remove(owner, out var effects)) return;
        var avoided = effects.Sum(e => e.Amount);
        if (avoided <= 0) return;
        var blockBefore = Math.Max(blocked, _block.TryGetValue(owner, out var ledger) ? ledger.Total : 0);
        var hpWithout = Math.Max(0, blocked + hp + avoided - blockBefore);
        var saved = Math.Clamp(hpWithout - hp, 0, avoided);
        if (saved <= 0) return;
        var scaled = effects.Select(e => e with { Amount = e.Amount * saved / avoided }).ToList();
        if (pet is { } petKey)
        {
            // The pet's HP: kept until the pet dies and its owner loses HP (ReleasePetSaved), and while the pet lives,
            // for attacks that grow with its HP (OnPetHpAttack). Who was responsible is decided now.
            AddPetSaves(petKey, scaled.SelectMany(Resolved).Select(e => new PetSave(e.Applier.PlayerId, e.Amount, e)));
            return;
        }
        foreach (var e in scaled) CreditDebuffEffect(e);
    }

    /// The pet died earlier in this fight and its owner just lost HP: without the pet HP the debuffs saved, the pet would
    /// have died sooner and the owner would have lost that much more. Credits up to the HP lost, oldest first.
    /// 1.2.0: every dead pet of the owner (Titos and Wuppy), in order of their keys.
    private void ReleasePetSaved(ulong owner, double hpLost)
    {
        foreach (var pet in _petDied.Where(k => k.PlayerId == owner).OrderBy(k => k.CreatureId).ToList())
        {
            if (!_petSaved.TryGetValue(pet, out var kept)) continue;
            while (hpLost > 0 && kept.Count > 0)
            {
                var e = kept[0];
                var part = Math.Min(e.Amount, hpLost);
                CreditPetSave(owner, e.Part(part));
                hpLost -= part;
                if (part >= e.Amount) kept.RemoveAt(0);
                else kept[0] = e.Part(e.Amount - part);
            }
        }
    }

    /// An attack that grows with the pet's HP (Déchaînement: current HP; Protecteur: max HP, v0.17.5): the part of that
    /// damage due to HP an ally gave the pet (summon, heal, max HP: same proportions as the damage the pet absorbs) or
    /// saved on it (debuffs, this life) is damage enabled ("Permis") for that ally.
    private void OnPetHpAttack(PetHpAttack a)
    {
        var owner = a.Pet.PlayerId;
        var pet = PetKey(a.Pet, owner);
        var given = _petHp.GetValueOrDefault(pet);
        var givenTotal = given?.Values.Sum() ?? 0;
        void Enable(ulong id, double amount, string source)
        {
            if (amount <= 0 || id == 0 || id == owner) return;
            Each(id, s =>
            {
                s.DamageEnabledAllies += amount;
                PlayerStats.Add(s.EnabledPerAlly, AllyKey(owner), amount);
                PlayerStats.Add(s.DebuffEffectBySource, source, amount);
            });
        }
        if (a.FromCurrentHp > 0 && a.PetHp > 0)
        {
            var saves = _petSavedAlive.GetValueOrDefault(pet) ?? new List<PetSave>();
            var savedTotal = saves.Sum(e => e.Amount);
            var scale = savedTotal > a.PetHp ? a.PetHp / savedTotal : 1;
            foreach (var e in saves) Enable(e.Giver, a.FromCurrentHp * e.Amount * scale / a.PetHp, e.Debuff?.PowerId ?? "Block");
            var rest = a.FromCurrentHp * (a.PetHp - savedTotal * scale) / a.PetHp;
            if (given != null && givenTotal > 0)
                foreach (var (giver, hp) in given) Enable(giver, rest * hp / givenTotal, "Pet");
        }
        if (a.FromMaxHp > 0 && given != null && givenTotal > 0)
            foreach (var (giver, hp) in given) Enable(giver, a.FromMaxHp * hp / givenTotal, "Pet");
    }

    /// Sacrifice: block = 3 × the pet's max HP. The allies who gave the pet HP enabled their share of it; the pet is gone.
    private void OnPetHpBlock(ulong owner, Actor petActor)
    {
        var pet = PetKey(petActor, owner);
        var given = _petHp.GetValueOrDefault(pet);
        var total = given?.Values.Sum() ?? 0;
        _petHp.Remove(pet);
        if (given == null || total <= 0 || Ledger(owner).Last is not { } layer) return;
        var shares = given.Where(kv => kv.Key != owner && kv.Value > 0).ToDictionary(kv => kv.Key, kv => kv.Value / total);
        if (shares.Count == 0) return;
        layer.Enablers = shares;
        foreach (var (ally, share) in shares) Each(ally, s => s.BlockEnabledForAllies += layer.Amount * share);
    }

    /// Part of the block just gained was added by an ally's Dexterity (Oubli, v0.17.38): that ally enabled it, like
    /// Sacrifice's block from pet HP they gave ("Armure permise", and what it stops is their "PV sauvés").
    private void OnBlockEnabled(ulong owner, ulong ally, double amount)
    {
        if (Ledger(owner).Last is not { } layer || layer.Amount <= 0) return;
        amount = Math.Min(amount, layer.Amount);
        layer.Enablers ??= new Dictionary<ulong, double>();
        layer.Enablers[ally] = Math.Min(1, layer.Enablers.GetValueOrDefault(ally) + amount / layer.Amount);
        Each(ally, s => s.BlockEnabledForAllies += amount);
    }

    /// Avoided damage with no hit after it (the hit was cancelled): only what the block would not have stopped.
    private void FlushDefense()
    {
        foreach (var owner in _pendingDefense.Keys.ToList())
            ResolveDefense(owner, 0, 0, _pendingDefense[owner].FirstOrDefault(e => e.Beneficiary.Kind == ActorKind.Pet) is { } e
                ? PetKey(e.Beneficiary, owner) : null);
    }

    /// Extra damage (Vulnerable) or damage avoided (Weak, Strength down) credited to whoever is responsible for
    /// the debuff: the applier of the current turn (FIFO) or every applier by stacks (spec §B2).
    private void OnDebuffEffect(DebuffEffect x)
    {
        if (x.Amount <= 0 || !x.Beneficiary.IsPlayerSide || x.Beneficiary.PlayerId == 0) return;
        if (!x.Offense)
        {
            // Resolved by the hit that follows (ResolveDefense).
            if (!_pendingDefense.TryGetValue(x.Beneficiary.PlayerId, out var list)) _pendingDefense[x.Beneficiary.PlayerId] = list = new();
            list.Add(x);
            return;
        }
        // Vulnerable a relic applied (Sac de billes, Perceuse): the stacks of this turn are the relic's, their extra damage counts
        // for it (v0.17.45).
        if (x.HitSource != "" && x.Credit == DebuffCredit.CurrentTurn && _fifo.TryGetValue((x.Holder.CreatureId, x.PowerId), out var fifo) &&
            fifo.CurrentOrigin.StartsWith("Relic:", StringComparison.Ordinal))
            MoveDamage(x.Beneficiary.PlayerId, x.HitSource, fifo.CurrentOrigin, x.Amount);
        CreditDebuffEffect(x);
    }

    private void CreditDebuffEffect(DebuffEffect x)
    {
        foreach (var direct in Resolved(x)) CreditResolved(direct);
    }

    /// The effect split between the players responsible for it now (FIFO turn, stacks…), as Direct effects: what is
    /// kept for later (pet HP saved) keeps who was responsible at the time of the hit.
    private List<DebuffEffect> Resolved(DebuffEffect x)
    {
        var shares = new List<(ulong Id, double Share)>();
        _fifo.TryGetValue((x.Holder.CreatureId, x.PowerId), out var fifo);
        switch (x.Credit)
        {
            case DebuffCredit.CurrentTurn:
                if (fifo != null && fifo.Current != 0) shares.Add((fifo.Current, 1));
                break;
            case DebuffCredit.RemainingTurns:
                if (fifo != null) shares.AddRange(fifo.Remaining().Where(r => r.ApplierId != 0));
                break;
            case DebuffCredit.Direct:
                if (x.Applier.IsPlayerSide && x.Applier.PlayerId != 0) shares.Add((x.Applier.PlayerId, 1));
                break;
            default:
            {
                var stacks = _dots.Where(kv => kv.Key.CreatureId == x.Holder.CreatureId && kv.Key.PowerId.StartsWith(x.PowerId))
                    .SelectMany(kv => kv.Value.Shares().Select(s => (s.ApplierId, Stacks: s.Share * kv.Value.Total)))
                    .GroupBy(s => s.ApplierId).Select(g => (Id: g.Key, Stacks: g.Sum(s => s.Stacks))).ToList();
                var total = stacks.Sum(s => s.Stacks);
                if (total > 0) shares.AddRange(stacks.Where(s => s.Id != 0).Select(s => (s.Id, s.Stacks / total)));
                break;
            }
        }
        return shares.Select(sh => x with { Amount = x.Amount * sh.Share, Credit = DebuffCredit.Direct, Applier = Actor.Player(sh.Id, 0) }).ToList();
    }

    private void CreditResolved(DebuffEffect x)
    {
        var beneficiary = x.Beneficiary.PlayerId;
        var id = x.Applier.PlayerId;
        if (!x.Applier.IsPlayerSide || id == 0) return;
        var amount = x.Amount;
        Each(id, s =>
        {
            if (x.Offense && id == beneficiary) s.DamageEnabledSelf += amount;
            else if (x.Offense)
            {
                s.DamageEnabledAllies += amount;
                PlayerStats.Add(s.EnabledPerAlly, AllyKey(beneficiary), amount);
            }
            else if (id == beneficiary) s.PreventedByDebuffsSelf += amount;
            else
            {
                s.PreventedByDebuffsAllies += amount;
                PlayerStats.Add(s.SavedPerAlly, AllyKey(beneficiary), amount);
            }
            PlayerStats.Add(s.DebuffEffectBySource, x.PowerId, amount);
            if (!x.Offense) PlayerStats.Add(s.DebuffAvoidedBySource, x.PowerId, amount);
        });
    }


    private void OnStrengthBorrowed(StrengthBorrowed b)
    {
        if (b.Amount <= 0 || b.Player.Kind != ActorKind.Player) return;
        if (!_fifo.TryGetValue((b.Holder.CreatureId, b.PowerId), out var fifo)) return;
        if (!_borrowed.TryGetValue(b.Player.PlayerId, out var from)) _borrowed[b.Player.PlayerId] = from = new();
        foreach (var (id, share) in fifo.Remaining().Where(r => r.ApplierId != 0))
            from[id] = from.GetValueOrDefault(id) + b.Amount * share;
    }

    /// The borrowed share of the Strength used in a hit is damage enabled for the players it came from (capped at the
    /// Strength the player has now: Strength lost later reduces it).
    private void OnStrengthUsed(StrengthUsed u)
    {
        if (u.Strength <= 0 || u.Damage <= 0 || !u.Player.IsPlayerSide) return;
        // The Strength a relic or a potion gave (Vajra, Soufre, Potion de force…): its share of the damage counts for it
        // (v0.17.45).
        foreach (var (origin, share) in GivenShares(u.Player.CreatureId, StrengthPowerId))
            MoveDamage(u.Player.PlayerId, u.HitSource, origin, u.Damage * share);
        var from = new Dictionary<ulong, double>();
        if (_borrowed.TryGetValue(u.Player.PlayerId, out var lasting))
            foreach (var (id, points) in lasting) from[id] = points;
        foreach (var (giver, points) in u.Temporary ?? Array.Empty<(Actor, double)>())
            if (giver.IsPlayerSide && giver.PlayerId != 0) from[giver.PlayerId] = from.GetValueOrDefault(giver.PlayerId) + points;
        var borrowed = from.Values.Sum();
        if (borrowed <= 0) return;
        var scale = Math.Min(1, u.Strength / borrowed);
        foreach (var (id, amount) in from)
        {
            var extra = u.Damage * amount * scale / u.Strength;
            Each(id, s =>
            {
                if (id == u.Player.PlayerId) s.DamageEnabledSelf += extra;
                else
                {
                    s.DamageEnabledAllies += extra;
                    PlayerStats.Add(s.EnabledPerAlly, AllyKey(u.Player.PlayerId), extra);
                }
                PlayerStats.Add(s.DebuffEffectBySource, "STRENGTH_POWER", extra);
            });
        }
    }

    private void OnHealed(Healed h)
    {
        if (h.Target.Kind != ActorKind.Player || h.Amount <= 0) return;
        var target = h.Target.PlayerId;
        _atOneHp.Remove(target);
        var healer = h.Healer.IsPlayerSide ? h.Healer.PlayerId : target;
        Each(healer, s =>
        {
            PlayerStats.Add(s.HealingBySource, h.Source == "" ? "Unknown" : h.Source, h.Amount);
            if (healer == target) s.HealingSelf += h.Amount;
            else
            {
                s.HealingAllies += h.Amount;
                PlayerStats.Add(s.SavedPerAlly, AllyKey(target), h.Amount);
            }
        });
    }

    // ---------- Missed opportunities ----------

    private void AddMissed(ulong playerId, string kind, IReadOnlyList<string> args, double amount) =>
        Each(playerId, s =>
        {
            PlayerStats.Add(s.MissedByKind, kind, amount);
            // Outside combat (campfire): no fight or round to show.
            s.MissedEntries.Add(InCombat ? new MissedEntry(Round, kind, args, amount, _combatNumber) : new MissedEntry(0, kind, args, amount));
        });

    /// A block card kept in hand while HP was then lost to enemies: the HP it could have saved (spec §E0).
    private void ResolveBlockKept(bool combatEnded = false)
    {
        _enemyAttackers.Clear();
        // La grande manœuvre (v0.18.9, Zaille75): only when the player died with it in hand.
        foreach (var (id, (card, block, lost)) in _riskyKept)
        {
            var saved = Math.Min(block, lost);
            if (saved > 0 && _riskyDied.Contains(id))
                AddMissed(id, "blockKept", new[] { card, block.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    lost.ToString("0", System.Globalization.CultureInfo.InvariantCulture) }, saved);
        }
        _riskyKept.Clear();
        _riskyDied.Clear();
        foreach (var (id, (card, block, lost)) in _blockKept)
        {
            var saved = Math.Min(block, lost);
            if (saved > 0) AddMissed(id, "blockKept", new[] { card, block.ToString(System.Globalization.CultureInfo.InvariantCulture),
                lost.ToString("0", System.Globalization.CultureInfo.InvariantCulture) }, saved);
        }
        _blockKept.Clear();
        foreach (var (id, (card, block, all, lost)) in _allyBlockKept)
        {
            var saved = all ? lost.Values.Sum(l => Math.Min(block, l)) : lost.Values.Select(l => Math.Min(block, l)).DefaultIfEmpty(0).Max();
            if (saved > 0) AddMissed(id, "allyBlockKept", new[] { card, block.ToString(System.Globalization.CultureInfo.InvariantCulture),
                saved.ToString("0", System.Globalization.CultureInfo.InvariantCulture) }, saved);
        }
        _allyBlockKept.Clear();
    }

    // ---------- Helpers ----------

    private static string AllyKey(ulong playerId) => playerId.ToString(System.Globalization.CultureInfo.InvariantCulture);

    private void Each(ulong playerId, Action<PlayerStats> update)
    {
        // Outside combat (campfire, events, map) only the run counts: the combat scope still holds the last finished
        // combat (v0.17.14).
        if (!InCombat)
        {
            update(Stats(Scope.Run, playerId));
            return;
        }
        // Live events never go to the frozen previous turn.
        foreach (var scope in _stats.Keys)
            if (scope != Scope.PreviousTurn) update(Stats(scope, playerId));
    }

    private PlayerStats Stats(Scope scope, ulong playerId)
    {
        var map = _stats[scope];
        if (!map.TryGetValue(playerId, out var s)) map[playerId] = s = new PlayerStats();
        return s;
    }

    private BlockLedger Ledger(ulong owner)
    {
        if (!_block.TryGetValue(owner, out var l)) _block[owner] = l = new BlockLedger();
        return l;
    }

    private FifoLedger Fifo(int creatureId, string powerId)
    {
        if (!_fifo.TryGetValue((creatureId, powerId), out var l)) _fifo[(creatureId, powerId)] = l = new FifoLedger();
        return l;
    }

    private DotLedger Dot(int creatureId, string powerId)
    {
        if (!_dots.TryGetValue((creatureId, powerId), out var l)) _dots[(creatureId, powerId)] = l = new DotLedger();
        return l;
    }
}
