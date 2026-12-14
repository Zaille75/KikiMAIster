using System.Globalization;
using Godot;
using KikiMAIster.Core;

namespace KikiMAIster.UI;

/// End-of-run summary (spec 02-ui §3): the run's trophies (best player per category), with the all-time record and
/// each winner's personal best. Opens by itself when the run ends; the "Trophies" button of the combat summary opens
/// it at any time (the run so far, records unchanged until the run ends).
public static class RunSummary
{
    private static PanelContainer? _panel;
    private static VBoxContainer? _content;
    private static bool _showPending;
    private static bool _dragging;
    /// What the open window shows: the finished run (true) or the run in progress.
    private static bool _shownEnded;

    /// The finished run (its run-scope stats), its result and what it changed in the record book.
    private static IReadOnlyDictionary<ulong, PlayerStats>? _endedRun;
    private static bool _victory;
    private static RecordBook.Update? _update;

    public static void Attach(CanvasLayer layer)
    {
        _panel = new PanelContainer { Visible = false, MouseDefaultCursorShape = Control.CursorShape.Move };
        _panel.AddThemeStyleboxOverride("panel", Overlay.WindowStyle(0.94f));
        _panel.GuiInput += OnDrag;
        _content = new VBoxContainer();
        _content.AddThemeConstantOverride("separation", 4);
        _panel.AddChild(_content);
        layer.AddChild(_panel);
    }

    /// Victory or defeat: records are updated once per run, the window opens on the next timer tick.
    public static void OnRunEnded(bool victory)
    {
        var run = Capture.Engine.Get(Scope.Run);
        if (ReferenceEquals(run, _endedRun) || run.Count == 0) return;
        _endedRun = run;
        _victory = victory;
        var names = Capture.Engine.Players.ToDictionary(kv => kv.Key, kv => kv.Value.Name);
        var characters = Capture.Engine.Players.ToDictionary(kv => kv.Key, kv => kv.Value.Character);
        _update = RecordStore.Add(run, names, characters, victory, Patches.CombatFlowPatches.Ascension);
        CompositionStore.Add(characters, Patches.CombatFlowPatches.Ascension, victory, GameModes.Current);
        _showPending = true;
    }

    public static void Tick()
    {
        if (_panel == null) return;
        if (_showPending)
        {
            _showPending = false;
            Show(ended: true);
        }
        KeepClear();
    }

    /// Rebuilds the open window (language changed).
    public static void Refresh()
    {
        if (_panel is { Visible: true }) Rebuild(_shownEnded);
    }

    /// The window's rectangle on screen when it is open.
    internal static Rect2? PanelRect => _panel is { Visible: true } p && GodotObject.IsInstanceValid(p) ? new Rect2(p.Position, p.Size) : null;

    /// Keeps out of the way of the panel and of the summary window: moves next to them (right, left, below, above),
    /// wherever it fits on screen. Not saved.
    private static void KeepClear()
    {
        if (_panel is not { Visible: true } || _dragging) return;
        var others = new[] { Overlay.PanelRect, CombatSummary.PanelRect }.OfType<Rect2>().ToList();
        var size = _panel.Size;
        var rect = new Rect2(_panel.Position, size);
        if (!others.Any(o => o.Intersects(rect))) return;
        var screen = _panel.GetViewportRect().Size;
        var candidates = others.SelectMany(o => new[]
        {
            new Vector2(o.End.X + 10, rect.Position.Y), new Vector2(o.Position.X - 10 - size.X, rect.Position.Y),
            new Vector2(rect.Position.X, o.End.Y + 10), new Vector2(rect.Position.X, o.Position.Y - 10 - size.Y),
            new Vector2(o.End.X + 10, 0), new Vector2(o.Position.X - 10 - size.X, 0),
        }).Select(p => new Vector2(Math.Clamp(p.X, 0, Math.Max(0, screen.X - size.X)), Math.Clamp(p.Y, 0, Math.Max(0, screen.Y - size.Y))));
        foreach (var p in candidates)
        {
            if (others.Any(o => o.Intersects(new Rect2(p, size)))) continue;
            _panel.Position = p;
            return;
        }
    }

    public static void Hide()
    {
        if (_panel != null && _panel.Visible) _panel.Visible = false;
    }

    public static void Toggle()
    {
        if (_panel == null) return;
        if (_panel.Visible) _panel.Visible = false;
        else Show(ended: ReferenceEquals(Capture.Engine.Get(Scope.Run), _endedRun));
    }

    private static void Show(bool ended)
    {
        if (_panel == null || _content == null) return;
        _shownEnded = ended;
        Rebuild(ended);
        _panel.Visible = true;
        _panel.MoveToFront();
        _panel.CallDeferred(Control.MethodName.ResetSize);
        var screen = _panel.GetViewportRect().Size;
        _panel.Position = new Vector2(Math.Max(0, (screen.X - 560) / 2), 90);
    }

    private static void OnDrag(InputEvent e)
    {
        if (_panel == null) return;
        switch (e)
        {
            case InputEventMouseButton { ButtonIndex: MouseButton.Left } mb: _dragging = mb.Pressed; break;
            case InputEventMouseMotion mm when _dragging: _panel.Position += mm.Relative; break;
        }
    }

    /// Chifumi records (v0.17.45, their own foldable section): every pair of this run's players across all runs, what each
    /// one threw over all fights, and the longest fight. This run's figures are in the panel (Chifumi section).
    private static void AddChifumi(IReadOnlyDictionary<ulong, PlayerStats> run, StatsEngine engine)
    {
        string Name(ulong id) => engine.Players.GetValueOrDefault(id)?.Name ?? ChifumiStore.Book.NameOf(id);
        var open = ModConfig.Current.ChifumiRecordsOpen;
        var header = Overlay.MakeButton($"{(open ? "▾" : "▸")} {Loc.T("run.chifumi")}");
        header.Alignment = HorizontalAlignment.Left;
        header.AddThemeColorOverride("font_color", Overlay.Accent);
        header.Pressed += () => Capture.Safe("RunSummary.ChifumiFold", () =>
        {
            ModConfig.Current.ChifumiRecordsOpen = !ModConfig.Current.ChifumiRecordsOpen;
            ModConfig.Current.Save();
            Refresh();
        });
        _content!.AddChild(header);
        if (!open) return;
        var book = ChifumiStore.Book;
        var ids = run.Keys.OrderBy(id => id).ToList();
        if (ids.All(id => run[id].ChifumiPlayed <= 0 && book.MovesOf(id).Count == 0))
        {
            _content.AddChild(Overlay.MakeLabel("  " + Loc.T("run.chifumiNone"), Overlay.Text));
            return;
        }
        // v0.18.9 (Zaille75): a table, this run then every run; moves "this run / every run".
        var grid = new GridContainer { Columns = 6, MouseFilter = Control.MouseFilterEnum.Pass };
        grid.AddThemeConstantOverride("h_separation", 14);
        grid.AddThemeConstantOverride("v_separation", 1);
        foreach (var h in new[] { "run.chifumiPlayer", "run.chifumiThisRun", "run.chifumiAllRuns", "col.rock", "col.paper", "col.scissors" })
            grid.AddChild(Overlay.MakeLabel(Loc.T(h), Overlay.Muted));
        foreach (var id in ids)
        {
            var s = run[id];
            grid.AddChild(Overlay.MakeLabel("  " + Name(id), Overlay.PlayerColor(id)));
            grid.AddChild(Overlay.MakeLabel($"{Overlay.N(s.ChifumiWon)}/{Overlay.N(s.ChifumiPlayed)}", Overlay.Text, HorizontalAlignment.Right));
            var (won, lost) = ids.Where(o => o != id).Select(o => book.Against(id, o)).Aggregate((0, 0), (a, b) => (a.Item1 + b.Won, a.Item2 + b.Lost));
            var rate = won + lost == 0 ? "" : $" ({((double)won / (won + lost)).ToString("P0", CultureInfo.InvariantCulture)})";
            grid.AddChild(Overlay.MakeLabel(won + lost == 0 ? "-" : $"{won} – {lost}{rate}", Overlay.Text, HorizontalAlignment.Right));
            var all = book.MovesOf(id);
            foreach (var move in new[] { "Rock", "Paper", "Scissors" })
                grid.AddChild(Overlay.MakeLabel($"{Overlay.N(s.ChifumiMoves.GetValueOrDefault(move))} / {all.GetValueOrDefault(move)}", Overlay.Text,
                    HorizontalAlignment.Right));
        }
        _content.AddChild(grid);

        // Longest chifumi: this run, the record between each pair of this run's players, the overall record; ★ when this run holds it.
        var runLongest = ids.Select(id => run[id].ChifumiLongest).DefaultIfEmpty(0).Max();
        var longest = new GridContainer { Columns = 4, MouseFilter = Control.MouseFilterEnum.Pass };
        longest.AddThemeConstantOverride("h_separation", 14);
        longest.AddThemeConstantOverride("v_separation", 1);
        foreach (var h in new[] { "run.chifumiLongestTitle", "run.chifumiRounds", "run.chifumiWinner", "run.chifumiDate" })
            longest.AddChild(Overlay.MakeLabel(Loc.T(h), Overlay.Muted));
        void Row(string label, int rounds, ulong? winner, string date)
        {
            var record = runLongest > 0 && rounds == runLongest && label != Loc.T("run.chifumiThisRun");
            longest.AddChild(Overlay.MakeLabel("  " + label, Overlay.Text));
            longest.AddChild(Overlay.MakeLabel(rounds <= 0 ? "-" : $"{(record ? "★ " : "")}{rounds}", record ? Overlay.Accent : Overlay.Text,
                HorizontalAlignment.Right));
            longest.AddChild(winner is { } w && rounds > 0 ? Overlay.MakeLabel(Name(w), Overlay.PlayerColor(w)) : Overlay.MakeLabel("-", Overlay.Muted));
            longest.AddChild(Overlay.MakeLabel(rounds > 0 && date != "" ? ModConfig.Current.ShowDate(date) : "-", Overlay.Muted));
        }
        Row(Loc.T("run.chifumiThisRun"), (int)runLongest, null, "");
        for (var i = 0; i < ids.Count; i++)
            for (var j = i + 1; j < ids.Count; j++)
            {
                var pair = book.LongestBetween(ids[i], ids[j]);
                Row(string.Format(Loc.T("run.chifumiPairRecord"), Name(ids[i]), Name(ids[j])), pair.Rounds, pair.Winner, pair.Date);
            }
        Row(Loc.T("run.recordAbsolute"), book.Longest.Rounds, book.Longest.Winner, book.Longest.Date);
        _content.AddChild(longest);
    }

    private static string NameOf(StatsEngine engine, ulong id) =>
        engine.Players.GetValueOrDefault(id)?.Name ?? id.ToString(CultureInfo.InvariantCulture);

    /// A grid of trophies with its column headers. Solo (v0.18.2): no winner nor personal best (always the one player),
    /// and the character record is headed with the character played ("Record Régent").
    private static GridContainer NewGrid(string? soloCharacter)
    {
        var solo = soloCharacter != null;
        // Solo (v0.18.5, Zaille75): the character's record, then the overall record ("Record absolu").
        var heads = solo ? new[] { "run.trophy", "run.value", "run.character", "run.recordAbsolute" }
            : new[] { "run.trophy", "run.winner", "run.value", "run.record", "run.personal", "run.character" };
        var grid = new GridContainer { Columns = heads.Length, MouseFilter = Control.MouseFilterEnum.Pass };
        grid.AddThemeConstantOverride("h_separation", 14);
        grid.AddThemeConstantOverride("v_separation", 1);
        foreach (var h in heads)
        {
            var text = solo && h == "run.character" && soloCharacter != "" ? string.Format(Loc.T("run.characterSolo"), GameNames.Of($"Character:{soloCharacter}")) : Loc.T(h);
            var l = Overlay.MakeLabel(text, Overlay.Muted);
            if (Loc.Has($"{h}.tip") && !(solo && h == "run.character")) HoverTip.Set(l, Loc.T($"{h}.tip"));
            grid.AddChild(l);
        }
        return grid;
    }

    /// One trophy: its winners (every tied player, v0.17.45), the value, the records.
    private static void AddTrophy(GridContainer grid, Trophies.Category c, IReadOnlyDictionary<ulong, PlayerStats> run, StatsEngine engine,
        RecordBook.Update? update, bool ended)
    {
        var level = Patches.CombatFlowPatches.Ascension;
        var book = RecordStore.Book;
        var coop = run.Count > 1;
        var solo = !coop;
        var winners = Trophies.Winners(c, run, victory: !ended || _victory);
        var name = Overlay.MakeLabel(Loc.T(c.Key), c.Fun ? Overlay.Muted : Overlay.Text);
        HoverTip.Set(name, Loc.T($"{c.Key}.tip"));
        grid.AddChild(name);
        (ulong Id, double Value)? winner = winners.Count > 0 ? winners[0] : null;
        // Records at this run's ascension level (v0.17.24); the best of the winner's character (in solo: the character played).
        var best = book.Best(c.Key, coop, level);
        var newRecord = update?.NewRecords.Contains(c.Key) == true;
        var character = winner is { } cw ? engine.Players.GetValueOrDefault(cw.Id)?.Character ?? "" : "";
        var ofCharacter = character == "" ? null : book.OfCharacter(c.Key, character, coop, level);
        var newCharacter = update?.NewCharacter.Contains((c.Key, character)) == true;
        if (winner is not { } w)
        {
            if (!solo) grid.AddChild(Overlay.MakeLabel("-", Overlay.Muted));
            grid.AddChild(Overlay.MakeLabel(solo ? "-" : "", Overlay.Muted));
        }
        else
        {
            var names = new HBoxContainer { MouseFilter = Control.MouseFilterEnum.Pass };
            names.AddThemeConstantOverride("separation", 0);
            for (var i = 0; i < winners.Count; i++)
                names.AddChild(Overlay.MakeLabel((i > 0 ? ", " : "") + NameOf(engine, winners[i].Id), Overlay.PlayerColor(winners[i].Id)));
            if (!solo) grid.AddChild(names);
            if (c.Participation) grid.AddChild(Overlay.MakeLabel("", Overlay.Muted));
            else
            {
                // A value that beats a record is highlighted like the record (v0.18.5, Zaille75): the run's new records once it
                // ended, the records it beats while it goes on.
                var isRecord = ended ? newRecord || newCharacter : Beats(c, w.Value, best) || Beats(c, w.Value, ofCharacter);
                // Hovering the winning value shows every player's score (v0.17.0).
                var value = Overlay.MakeLabel(Overlay.N(w.Value), isRecord ? Overlay.Accent : Overlay.Text, HorizontalAlignment.Right);
                HoverTip.Set(value, Loc.T("run.others") + ":\n" + string.Join('\n', run.Where(kv => c.CanWin(kv.Value))
                    .Select(kv => (Id: kv.Key, Value: c.Value(kv.Value)))
                    .OrderBy(x => c.LowerIsBetter ? x.Value : -x.Value).ThenBy(x => x.Id)
                    .Select(x => $"{NameOf(engine, x.Id)}: {Overlay.N(x.Value)}")));
                grid.AddChild(value);
            }
        }
        if (c.Participation)
        {
            for (var i = 0; i < (solo ? 2 : 3); i++) grid.AddChild(Overlay.MakeLabel("", Overlay.Muted));
            return;
        }
        string Date(RecordBook.Entry e) => ModConfig.Current.ShowDate(e.Date);
        // Record (solo: "Record absolu", v0.18.5): the holder on the line in solo, then the date (v0.18.6); hovering shows every level.
        var recordCell = Overlay.MakeLabel(best == null ? "-"
                : $"{(newRecord ? "★ " : "")}{Overlay.N(best.Value)} " + (solo ? $"{best.Name} ({Date(best)})" : $"({best.Name}, {Date(best)})"),
            newRecord ? Overlay.Accent : Overlay.Muted);
        if (book.Best(c.Key, coop) is { } anyLevel)
            HoverTip.Set(recordCell, $"{Loc.T("run.allLevels")}: {Overlay.N(anyLevel.Value)} ({anyLevel.Name}, {Date(anyLevel)})");
        var personal = winner is { } pw ? book.Personal(c.Key, pw.Id, coop, level) : null;
        var newPersonal = winner is { } nw && update?.NewPersonal.Contains((c.Key, nw.Id)) == true;
        // Solo: the header names the character, so the cell keeps only the date, and no tooltip (v0.18.5).
        var cell = Overlay.MakeLabel(ofCharacter == null ? "-"
                : $"{(newCharacter ? "★ " : "")}{Overlay.N(ofCharacter.Value)} ({(solo ? "" : ofCharacter.Name + ", ")}{Date(ofCharacter)})",
            newCharacter ? Overlay.Accent : Overlay.Muted);
        if (!solo && book.Characters(c.Key, coop, level).ToList() is { Count: > 0 } all)
            HoverTip.Set(cell, string.Join('\n', all.Select(x =>
                $"{GameNames.Of($"Character:{x.Character}")}: {Overlay.N(x.Entry.Value)} ({x.Entry.Name}, {Date(x.Entry)})")));
        if (solo)
        {
            // Solo (v0.18.5, Zaille75): the character's record first, then the overall record.
            grid.AddChild(cell);
            grid.AddChild(recordCell);
            return;
        }
        grid.AddChild(recordCell);
        grid.AddChild(Overlay.MakeLabel(personal == null ? "-" : $"{(newPersonal ? "★ " : "")}{Overlay.N(personal.Value)}",
            newPersonal ? Overlay.Accent : Overlay.Muted));
        grid.AddChild(cell);
    }

    /// The value beats this record (no record yet: any non-zero value of a "more is better" trophy).
    private static bool Beats(Trophies.Category c, double value, RecordBook.Entry? record) =>
        record == null ? !c.LowerIsBetter && Math.Round(value) > 0
        : c.LowerIsBetter ? Math.Round(value) < Math.Round(record.Value) : Math.Round(value) > Math.Round(record.Value);

    private static void Rebuild(bool ended)
    {
        foreach (var child in _content!.GetChildren())
        {
            _content.RemoveChild(child);
            child.QueueFree();
        }
        var engine = Capture.Engine;
        var run = ended && _endedRun != null ? _endedRun : engine.Get(Scope.Run);
        var update = ended ? _update : null;

        var header = new HBoxContainer();
        var title = Overlay.MakeLabel(Loc.T("run.title") +
            (GameModes.Separate(GameModes.Current) ? " " + GameModes.Name(GameModes.Current) : "") + " · " +
            (ended ? Loc.T(_victory ? "summary.victory" : "summary.defeat") : Loc.T("summary.inProgress")) +
            // 1.2.1 (Zaille75): the ascension the records are for, in the title.
            $" · A{Patches.CombatFlowPatches.Ascension.ToString(CultureInfo.InvariantCulture)}", Overlay.Accent);
        title.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
        header.AddChild(title);
        // The fun trophies have their own section, shown or not (v0.17.45).
        var fun = Overlay.MakeButton(Loc.T(ModConfig.Current.FunTrophiesShown ? "run.funHide" : "run.funShow"));
        fun.Pressed += () => Capture.Safe("RunSummary.Fun", () =>
        {
            ModConfig.Current.FunTrophiesShown = !ModConfig.Current.FunTrophiesShown;
            ModConfig.Current.Save();
            Refresh();
        });
        header.AddChild(fun);
        var compos = Overlay.MakeButton(Loc.T("compo.button"));
        compos.TooltipText = Loc.T("compo.buttonTip");
        compos.Pressed += () => Capture.Safe("RunSummary.Compositions", CompositionWindow.Toggle);
        header.AddChild(compos);
        var close = Overlay.MakeButton("✕");
        close.Pressed += () => Capture.Safe("RunSummary.Close", () => _panel!.Visible = false);
        header.AddChild(close);
        _content.AddChild(header);

        var level = Patches.CombatFlowPatches.Ascension;
        var coop = run.Count > 1;
        bool Shown(Trophies.Category c) => c.Active && !(c.CoopOnly && run.Count < 2) && !(ended && c.NeedsVictory && !_victory);
        string? soloCharacter = coop ? null : run.Keys.Select(id => engine.Players.GetValueOrDefault(id)?.Character).FirstOrDefault() ?? "";
        var grid = NewGrid(soloCharacter);
        foreach (var c in Trophies.All.Where(c => !c.Fun && Shown(c))) AddTrophy(grid, c, run, engine, update, ended);
        _content.AddChild(grid);
        if (ModConfig.Current.FunTrophiesShown)
        {
            _content.AddChild(Overlay.MakeLabel(Loc.T("run.funTitle"), Overlay.Accent));
            var funGrid = NewGrid(soloCharacter);
            foreach (var c in Trophies.All.Where(c => c.Fun && Shown(c))) AddTrophy(funGrid, c, run, engine, update, ended);
            _content.AddChild(funGrid);
        }
        if (coop) AddChifumi(run, engine);
        _content.AddChild(Overlay.MakeLabel(Loc.T(coop ? "run.coopRecords" : "run.soloRecords") + $" A{level.ToString(CultureInfo.InvariantCulture)} · " +
            Loc.T(ended ? "run.recordsNote" : "run.inProgressNote"), Overlay.Muted));
        _panel!.CallDeferred(Control.MethodName.ResetSize);
    }
}

/// Rock-paper-scissors results across runs, saved in the data folder (DataDir; spec 01-metrics §C4).
public static class ChifumiStore
{
    private static Chifumi? _book;

    private static string? FilePath
    {
        get
        {
            return DataDir.File("KikiMAIster.chifumi.cfg");
        }
    }

    public static Chifumi Book
    {
        get
        {
            if (_book != null) return _book;
            _book = new Chifumi();
            Capture.Safe("ChifumiStore.Load", () =>
            {
                if (FilePath != null && File.Exists(FilePath)) _book = Chifumi.Read(File.ReadAllText(FilePath));
            });
            return _book;
        }
    }

    public static void Record(string fightId, ulong winner, IEnumerable<ulong> players, IReadOnlyDictionary<ulong, string> names,
        IReadOnlyDictionary<ulong, IReadOnlyList<string>>? moves = null, int rounds = 0) =>
        Capture.Safe("ChifumiStore.Save", () =>
        {
            if (Book.Record(fightId, winner, players, names, moves, rounds, DateTime.Now.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)) &&
                FilePath != null) File.WriteAllText(FilePath, Book.Write());
        });
}

/// The record book, saved in the data folder (DataDir; not a .json file, as before v1.0.1 it sat in mods/, where every .json is read as a manifest).
public static class RecordStore
{
    /// One book per stats mode (1.2.0): standard, blitz, dread.
    private static readonly Dictionary<string, RecordBook> Books = new();

    private static string? FilePath => DataDir.File($"KikiMAIster.records{GameModes.Suffix(GameModes.Current)}.cfg");

    /// The records of the current run's mode.
    public static RecordBook Book
    {
        get
        {
            var mode = GameModes.StatsOf(GameModes.Current);
            if (Books.TryGetValue(mode, out var loaded)) return loaded;
            var book = new RecordBook();
            Capture.Safe("RecordStore.Load", () =>
            {
                if (FilePath != null && File.Exists(FilePath)) book = RecordBook.Read(File.ReadAllText(FilePath));
                // Once (v0.18.9, Zaille75): the misplay rules changed, so the "Distrait" records start over.
                if (!ModConfig.Current.MissedRecordsCleared)
                {
                    book.Clear("trophy.missed");
                    if (FilePath != null && File.Exists(FilePath)) File.WriteAllText(FilePath, book.Write());
                    ModConfig.Current.MissedRecordsCleared = true;
                    ModConfig.Current.Save();
                    ModLog.Info("Distrait records cleared (misplay rules changed)");
                }
                // Once per game mode (1.2.5): Erreurs now count one per card left unplayed, so "Distrait" starts over.
                if (ModConfig.Current.MissedRecordsCleared125.Add(mode))
                {
                    book.Clear("trophy.missed");
                    if (FilePath != null && File.Exists(FilePath)) File.WriteAllText(FilePath, book.Write());
                    ModConfig.Current.Save();
                    ModLog.Info($"Distrait records cleared for mode {mode} (1.2.5: one Erreur per card left unplayed)");
                }
                // Once per game mode (1.2.7, Zaille75): Antipathie (the Fool, beta v0.113.0 of 2026-11-12) counted its 50 / 75 % as stacks
                // in "Maître des malus": the records set since then start over (older ones could not have it).
                if (ModConfig.Current.DebuffRecordsCleared127.Add(mode))
                {
                    book.Clear("trophy.debuffs", e => string.CompareOrdinal(e.Date, "2026-11-12") >= 0);
                    if (FilePath != null && File.Exists(FilePath)) File.WriteAllText(FilePath, book.Write());
                    ModConfig.Current.Save();
                    ModLog.Info($"Maître des malus records since 2026-11-12 cleared for mode {mode} (1.2.7: Antipathie counted as 1 per application)");
                }
                // Once (v0.17.1): "Maître des malus" counted À l'attaque !, which is no debuff: its records start over.
                if (ModConfig.Current.DebuffRecordsCleared) return;
                book.Clear("trophy.debuffs");
                if (FilePath != null && File.Exists(FilePath)) File.WriteAllText(FilePath, book.Write());
                ModConfig.Current.DebuffRecordsCleared = true;
                ModConfig.Current.Save();
                ModLog.Info("Maître des malus records cleared (À l'attaque ! is no longer a debuff)");
            });
            Books[mode] = book;
            return book;
        }
    }

    public static RecordBook.Update? Add(IReadOnlyDictionary<ulong, PlayerStats> run, IReadOnlyDictionary<ulong, string> names,
        IReadOnlyDictionary<ulong, string> characters, bool victory, int ascension)
    {
        RecordBook.Update? update = null;
        Capture.Safe("RecordStore.Save", () =>
        {
            update = Book.Add(run, names, victory, DateTime.Now.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), characters, ascension);
            if (FilePath != null) File.WriteAllText(FilePath, Book.Write());
            ModLog.Info($"records updated: {update.NewRecords.Count} new records, {update.NewPersonal.Count} personal bests");
        });
        return update;
    }
}
