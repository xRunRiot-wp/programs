using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Context;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Modding;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Nodes.CommonUi;
using MegaCrit.Sts2.Core.Runs;

namespace STS2_DamageCharts;

// Standalone in-combat damage analytics overlay. Reads game state directly; no dependency on
// any other mod. Capture is event-driven (Creature.CurrentHpChanged) for amounts, with a single
// synchronous Harmony Prefix on CreatureCmd.Damage to attribute each hit to its source (card name
// or, for powers/relics/orbs, the calling type resolved from the stack) and dealer.
[ModInitializer("Initialize")]
public static partial class DamageChartsMod
{
    private const string ConfigFileName = "STS2_DamageCharts.conf";
    private const string BuildTag = "2026-12-26-v0.3.3";  // stamped at init so logs identify the loaded DLL

    // Per-slot bar colors: each player's character color (like WoW class colors), set at combat start.
    private static Color[] Palette = UiTheme.Players;

    private static bool _initialized;
    private static bool _disabled;            // hard kill-switch: once set, nothing runs again
    private static Callable _tickCallable;     // stored so we can disconnect ProcessFrame on disable
    private static readonly string[] HarmonyIds =
        { "com.sts2damagecharts", "com.sts2damagecharts.suppress", "com.sts2damagecharts.deck", "com.sts2damagecharts.powers", "com.sts2damagecharts.doom", "com.sts2damagecharts.block" };
    private static bool _showBars = true;

    private static readonly DamageTracker _tracker = new();
    private static readonly RunAggregate _run = new();
    private static bool _runActiveLast;
    private static readonly Dictionary<Creature, Action<int, int>> _subs = new();
    private static readonly Dictionary<Creature, Action<int, int>> _blockSubs = new();
    private static readonly Dictionary<Creature, (string Label, Creature? Dealer, string? Icon, DotKind Dot)> _pending = new();
    // When each _pending entry was written (real time). A hit's HP loss lands moments after its Damage call;
    // anything later isn't from that hit. Without this, a stale "Anger" tag once turned a scripted ~1e9-HP
    // despawn into 1,000,000,000 Anger damage. Real time, not frames: 300 frames is 5 s at 60 fps but only
    // about one second on a fast PC.
    private static readonly Dictionary<Creature, ulong> _pendingAt = new();
    private const ulong PendingFreshMs = 5000;
    // Enemies being executed by Doom right now. Kept apart from _pending: the game waits up to 1.5 s (longer
    // with several doomed enemies, one after another) before the HP drops, and another hit may land meanwhile.
    private sealed class DoomTag { public string Label = "Doom"; public string? Icon; public List<(int Slot, double Part)> Shares = new(); public ulong At; }
    private static readonly Dictionary<Creature, DoomTag> _doomTags = new();
    private const ulong DoomFreshMs = 60000;
    private const int MaxSaneHit = 100_000;    // no real single hit is this big; placeholder HP pools are

    // Debuff-value credits riding on the current hit to a creature (see SupportKind). Frac × each part of
    // the hit (HP lost, blocked); Abs once per hit. Set in DamagePrefix, spent as the hit lands.
    private sealed class SupportTag { public int Slot; public SupportKind Kind; public double Frac; public double Abs; }
    private static readonly Dictionary<Creature, List<SupportTag>> _supportTags = new();

    private static int SlotOfCreature(Creature? a)
    {
        try
        {
            if (a == null) return -1;
            if (a.IsPlayer) return SlotOf(a.Player);
            if (a.IsPet) return SlotOf(a.PetOwner);
        }
        catch { }
        return -1;
    }

    // Who really owns the stacks of a power on an enemy, as parts adding up to 1. PowerModel.Applier only
    // remembers the FIRST player, so with two players stacking Poison or Doom on one enemy all of it went to
    // that one. The game's combat history has every application with its amount and player: replay it, letting
    // stacks that tick away shrink everyone's part evenly. Empty = nobody known.
    private static List<(int Slot, double Part)> OwnerShares(PowerModel? p)
    {
        var res = new List<(int, double)>();
        if (p == null) return res;
        try
        {
            int sign = p.Amount < 0 ? -1 : 1;
            var parts = new Dictionary<int, double>(); // -1 = nobody (enemy, event)
            double sum = 0;
            foreach (var h in CombatManager.Instance.History.Entries)
            {
                if (h is not MegaCrit.Sts2.Core.Combat.History.Entries.PowerReceivedEntry e || !ReferenceEquals(e.Power, p)) continue;
                double a = (double)e.Amount * sign;
                if (a > 0)
                {
                    int s = SlotOfCreature(e.Applier);
                    parts[s] = (parts.TryGetValue(s, out var cur) ? cur : 0) + a;
                    sum += a;
                }
                else if (a < 0 && sum > 0)
                {
                    double k = Math.Max(0, sum + a) / sum;
                    foreach (var key in new List<int>(parts.Keys)) parts[key] *= k;
                    sum *= k;
                }
            }
            double owned = 0;
            foreach (var kv in parts) if (kv.Key >= 0) owned += kv.Value;
            if (owned > 1e-9)
            {
                foreach (var kv in parts) if (kv.Key >= 0 && kv.Value > 1e-9) res.Add((kv.Key, kv.Value / owned));
                res.Sort((x, y) => x.Item1.CompareTo(y.Item1));
                return res;
            }
        }
        catch { res.Clear(); }
        int one = SlotOfCreature(p.Applier);
        if (one >= 0) res.Add((one, 1.0));
        return res;
    }

    // Split a whole amount over the owners so the parts add up exactly; what rounding leaves over is carried to
    // the enemy's next tick, so many small ticks don't drift towards one player.
    private static readonly Dictionary<(Creature, DotKind, int), double> _splitCarry = new();
    private static List<(int Slot, int Amount)> SplitDamage(Creature c, DotKind kind, int amount, List<(int Slot, double Part)> shares)
    {
        var res = new List<(int, int)>();
        if (shares.Count == 1) { res.Add((shares[0].Slot, amount)); return res; }
        var want = new double[shares.Count]; var got = new int[shares.Count];
        int left = amount;
        for (int i = 0; i < shares.Count; i++)
        {
            _splitCarry.TryGetValue((c, kind, shares[i].Slot), out var carry);
            want[i] = shares[i].Part * amount + carry;
            got[i] = Math.Clamp((int)Math.Floor(want[i] + 1e-9), 0, left);
            left -= got[i];
        }
        while (left > 0)
        {
            int best = 0;
            for (int i = 1; i < want.Length; i++) if (want[i] - got[i] > want[best] - got[best] + 1e-9) best = i;
            got[best]++; left--;
        }
        for (int i = 0; i < got.Length; i++)
        {
            _splitCarry[(c, kind, shares[i].Slot)] = Math.Clamp(want[i] - got[i], -1, 1);
            if (got[i] > 0) res.Add((shares[i].Slot, got[i]));
        }
        return res;
    }

    private static void TagSupport(Creature t, decimal amount, MegaCrit.Sts2.Core.ValueProps.ValueProp props, Creature? dealer, CardModel? cardSource)
    {
        _supportTags.Remove(t);
        try
        {
            var tags = new List<SupportTag>();
            if (!t.IsPlayer)
            {
                // A player (or pet/DoT) hitting a Vulnerable enemy: the game's own multiplier for THIS hit.
                var v = t.GetPower<MegaCrit.Sts2.Core.Models.Powers.VulnerablePower>();
                if (v != null)
                {
                    decimal m = v.ModifyDamageMultiplicative(t, amount, props, dealer, cardSource, null);
                    if (m > 1m) foreach (var (s, part) in OwnerShares(v))
                        tags.Add(new SupportTag { Slot = s, Kind = SupportKind.Vulnerable, Frac = part * (1.0 - 1.0 / (double)m) });
                }
            }
            else if (dealer != null && dealer.IsMonster)
            {
                // An enemy hitting a player while Weak and/or at negative Strength.
                double mW = 1.0;
                var w = dealer.GetPower<MegaCrit.Sts2.Core.Models.Powers.WeakPower>();
                if (w != null)
                {
                    decimal m = w.ModifyDamageMultiplicative(t, amount, props, dealer, cardSource, null);
                    if (m > 0m && m < 1m)
                    {
                        mW = (double)m;
                        foreach (var (s, part) in OwnerShares(w))
                            tags.Add(new SupportTag { Slot = s, Kind = SupportKind.Weak, Frac = part * (1.0 / (double)m - 1.0) });
                    }
                }
                var st = dealer.GetPower<MegaCrit.Sts2.Core.Models.Powers.StrengthPower>();
                if (st != null && st.Amount < 0)
                {
                    decimal add = st.ModifyDamageAdditive(t, amount, props, dealer, cardSource, null);
                    if (add < 0m) foreach (var (s, part) in OwnerShares(st))
                        tags.Add(new SupportTag { Slot = s, Kind = SupportKind.StrengthDown, Abs = part * (double)(-add) * mW });
                }
            }
            if (tags.Count > 0) _supportTags[t] = tags;
        }
        catch { }
    }

    // Credit the debuff value for `amount` of this hit (HP lost or blocked) landing on `c`.
    private static void ApplySupport(Creature c, int amount)
    {
        if (amount <= 0 || !_supportTags.TryGetValue(c, out var tags)) return;
        foreach (var tag in tags)
        {
            double v = tag.Frac * amount + tag.Abs;
            tag.Abs = 0; // absolute part only once per hit
            if (v > 0) _tracker.AddSupport(tag.Slot, tag.Kind, v);
        }
    }

    private static void SetPending(Creature c, (string Label, Creature? Dealer, string? Icon, DotKind Dot) p)
    {
        _pending[c] = p;
        _pendingAt[c] = Time.GetTicksMsec();
    }

    private static bool PendingFresh(Creature c)
        => _pending.ContainsKey(c) && _pendingAt.TryGetValue(c, out ulong at) && Time.GetTicksMsec() - at <= PendingFreshMs;

    private static void ConsumePending(Creature c) { _pending.Remove(c); _pendingAt.Remove(c); _supportTags.Remove(c); }
    // Set by a power's hook just before it deals damage; consumed by the next non-card hit. Only valid
    // for ~1 frame (a damaging hook stamps-and-deals synchronously) so a stale stamp from a passive
    // relic hook can't mislabel a later unrelated hit (e.g. a potion).
    private static (string Label, string? Icon)? _activeSource;
    private static long _frame;
    private static long _activeFrame;
    private static string? _doomIcon;
    private static IReadOnlyList<Player> _players = Array.Empty<Player>();
    private static bool _combatLast;
    private static int _errCount;

    private static DamageChartView? _bars;
    // Details!-style meter (default always-on window). "meter": false in the config brings back the old
    // per-round bar chart instead.
    private static MeterView? _meter;
    private static PostFightView? _post;     // Details-style end-of-fight summary (draggable, player tabs)
    private static PostFightView? _runPanel; // same window on the map: whole-run stats
    private static bool _runPanelOnMap = true, _runPanelDismissed;
    private static float? _runXFrac, _runYFrac;
    private static float? _postXFrac, _postYFrac;
    private static bool _useMeter = true;
    private static MeterMode _meterMode = MeterMode.DamageDone;
    private static int _meterRows = 8;
    private static float _meterWidth = 330f;
    private static float _meterRowScale = 1f;
    private static bool _meterOutOfCombat = true; // show whole-run numbers between fights
    private static readonly DotHud _hud = new();
    // A fight just ended and the player hasn't reached the map yet (rewards / summary): the meter stays up
    // showing that fight (Fight segment by default) instead of disappearing.
    private static bool _postFight;
    private static bool _lastFightWon = true;
    private static DamageDetailView? _detail;
    private static DamageTooltipView? _tooltip;
    private static bool _detailVisible;
    private static bool _summaryActive;       // auto end-of-combat summary showing
    private static bool _summaryOnEnd = true; // config
    private static bool _recapVisible;        // on-demand run recap takeover showing (out of combat)
    private static bool _recapEnabled = true; // config
    private static float _uiScale = 1f;       // config: extra font/spacing multiplier for the takeover
    // Power/relic/orb/potion source-attribution Harmony hooks. Default OFF: the blanket patching of every
    // hook method (~791) can intermittently deadlock the CLR's reflection/JIT (observed as a hard hang and
    // "Bad IL range" errors). With it off, DoT/relic damage is labeled "Status"/"Other" but the mod is
    // stable. Opt in via config to get by-name attribution at that risk. See issue tracker for the fix.
    private static bool _sourceHooks;
    private static bool _combatResolved;      // this combat reached a win/loss (not abandoned)
    private static int _localSlot;            // local player's slot for this combat

    // Hotkey (default bare C, "combat stats"). A/S/D/X/M/E are taken by the game; C is free.
    private static Key _hotkeyKey = Key.C;
    private static readonly List<Key> _hotkeyMods = new();
    private static string _hotkeySpec = "c";
    private static bool _hotkeyDownLast;

    // Saved chart position (null = default top-right until first placed/dragged).
    private static float? _posXFrac;
    private static float? _posYFrac;

    private static long _lastConfigWriteTicks;

    public static void Initialize()
    {
        try
        {
            if (!LoadConfig()) { GD.Print("[STS2 Damage] disabled via config"); return; }

            var tree = (SceneTree)Engine.GetMainLoop();
            _tickCallable = Callable.From(Tick);
            tree.Connect(SceneTree.SignalName.ProcessFrame, _tickCallable);

            TryApplyDamageHook();
            TryApplyDoomHook();
            TryApplyBlockedHook();
            TryApplySuppressHook();
            if (_sourceHooks) TryApplyPowerSourceHooks();
            else GD.Print("[STS2 Damage] power-source hooks DISABLED via config");
            _initialized = true;
            GD.Print($"[STS2 Damage] initialized (build {BuildTag}, source_hooks={_sourceHooks})");
        }
        catch (Exception ex) { GD.PrintErr($"[STS2 Damage] init failed: {ex.Message}"); }
    }

    // ===== Config =====

    private static string? ConfigPath()
    {
        string? dir = Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location);
        return dir == null ? null : Path.Combine(dir, ConfigFileName);
    }

    private static void RememberConfigWriteTime(string path)
    {
        try { _lastConfigWriteTicks = File.GetLastWriteTimeUtc(path).Ticks; } catch { }
    }

    private static bool LoadConfig()
    {
        try
        {
            string? path = ConfigPath();
            if (path == null) return true;

            if (!File.Exists(path))
            {
                try { File.WriteAllText(path, "{\n  \"enabled\": true,\n  \"hotkey\": \"c\",\n  \"show_bars\": true\n}\n"); }
                catch { }
                RememberConfigWriteTime(path);
                return true;
            }

            RememberConfigWriteTime(path);
            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            var root = doc.RootElement;
            if (root.TryGetProperty("enabled", out var en) && en.ValueKind == JsonValueKind.False) return false;
            if (root.TryGetProperty("show_bars", out var sb) && sb.ValueKind == JsonValueKind.False) _showBars = false;
            if (root.TryGetProperty("summary_on_combat_end", out var su) && su.ValueKind == JsonValueKind.False) _summaryOnEnd = false;
            if (root.TryGetProperty("run_recap", out var rr) && rr.ValueKind == JsonValueKind.False) _recapEnabled = false;
            if (root.TryGetProperty("ui_scale", out var us) && us.ValueKind == JsonValueKind.Number && us.TryGetSingle(out float uss)) _uiScale = Math.Clamp(uss, 0.5f, 4f);
            if (root.TryGetProperty("source_hooks", out var shk) && shk.ValueKind == JsonValueKind.True) _sourceHooks = true;
            if (root.TryGetProperty("meter", out var mt) && mt.ValueKind == JsonValueKind.False) _useMeter = false;
            if (root.TryGetProperty("meter_out_of_combat", out var moc) && moc.ValueKind == JsonValueKind.False) _meterOutOfCombat = false;
            if (root.TryGetProperty("meter_rows", out var mr) && mr.TryGetInt32(out int mri)) _meterRows = Math.Clamp(mri, 3, 30);
            if (root.TryGetProperty("meter_row_scale", out var mrs) && mrs.TryGetSingle(out float mrsf)) _meterRowScale = Math.Clamp(mrsf, MeterView.MinRowScale, MeterView.MaxRowScale);
            if (root.TryGetProperty("meter_width", out var mw) && mw.TryGetSingle(out float mwf)) _meterWidth = Math.Clamp(mwf, MeterView.MinWidthBase, MeterView.MaxWidthBase);
            if (root.TryGetProperty("meter_mode", out var mm) && mm.ValueKind == JsonValueKind.String && Enum.TryParse<MeterMode>(mm.GetString(), true, out var mmv)) _meterMode = mmv;
            if (root.TryGetProperty("hotkey", out var hk) && hk.ValueKind == JsonValueKind.String)
            {
                _hotkeySpec = hk.GetString() ?? _hotkeySpec;
                ParseHotkey(_hotkeySpec);
            }
            if (root.TryGetProperty("run_panel_on_map", out var rpm) && rpm.ValueKind == JsonValueKind.False) _runPanelOnMap = false;
            if (root.TryGetProperty("run_x_frac", out var rpx) && rpx.TryGetSingle(out var rfx)) _runXFrac = rfx;
            if (root.TryGetProperty("run_y_frac", out var rpy) && rpy.TryGetSingle(out var rfy)) _runYFrac = rfy;
            if (root.TryGetProperty("post_x_frac", out var ppx) && ppx.TryGetSingle(out var pfx)) _postXFrac = pfx;
            if (root.TryGetProperty("post_y_frac", out var ppy) && ppy.TryGetSingle(out var pfy)) _postYFrac = pfy;
            if (root.TryGetProperty("pos_x_frac", out var px) && px.TryGetSingle(out var fx)) _posXFrac = fx;
            if (root.TryGetProperty("pos_y_frac", out var py) && py.TryGetSingle(out var fy)) _posYFrac = fy;
        }
        catch (Exception ex) { GD.PrintErr($"[STS2 Damage] config parse failed, using defaults: {ex.Message}"); }
        return true;
    }

    // Persist position (and current settings) when the chart is dragged to a new spot.
    private static void SaveConfig()
    {
        try
        {
            string? path = ConfigPath();
            if (path == null) return;
            Vector2? posN = _useMeter ? _meter?.PositionFraction : _bars?.PositionFraction;
            if (posN == null) return;
            var pos = posN.Value;
            // Start from what's on disk so hand-set keys (ui_scale, run_recap, ...) survive a drag.
            var dict = new Dictionary<string, object?>();
            try
            {
                if (File.Exists(path))
                    using (var doc = JsonDocument.Parse(File.ReadAllText(path)))
                        foreach (var kv in doc.RootElement.EnumerateObject()) dict[kv.Name] = kv.Value.Clone();
            }
            catch { }
            dict["enabled"] = true;
            dict["hotkey"] = _hotkeySpec;
            dict["show_bars"] = _showBars;
            dict["summary_on_combat_end"] = _summaryOnEnd;
            dict["meter_mode"] = _meterMode.ToString();
            if (_meter != null) { _meterRows = _meter.MaxRows; _meterWidth = _meter.WidthBase; _meterRowScale = _meter.RowScale; }
            dict["meter_row_scale"] = (float)Math.Round(_meterRowScale, 3);
            dict["meter_rows"] = _meterRows;
            dict["meter_width"] = (float)Math.Round(_meterWidth, 1);
            if (_post != null && _post.IsValid()) { var pp = _post.PositionFraction; dict["post_x_frac"] = (float)Math.Round(pp.X, 4); dict["post_y_frac"] = (float)Math.Round(pp.Y, 4); _postXFrac = pp.X; _postYFrac = pp.Y; }
            if (_runPanel != null && _runPanel.IsValid()) { var rp = _runPanel.PositionFraction; dict["run_x_frac"] = (float)Math.Round(rp.X, 4); dict["run_y_frac"] = (float)Math.Round(rp.Y, 4); _runXFrac = rp.X; _runYFrac = rp.Y; }
            dict["pos_x_frac"] = (float)Math.Round(pos.X, 4);
            dict["pos_y_frac"] = (float)Math.Round(pos.Y, 4);
            File.WriteAllText(path, JsonSerializer.Serialize(dict, new JsonSerializerOptions { WriteIndented = true }));
            RememberConfigWriteTime(path);
            _posXFrac = pos.X; _posYFrac = pos.Y;
        }
        catch (Exception ex) { GD.PrintErr($"[STS2 Damage] save config failed: {ex.Message}"); }
    }

    private static void ReloadConfigIfChangedOnDisk()
    {
        try
        {
            string? path = ConfigPath();
            if (path == null || !File.Exists(path)) return;
            long writeTicks = File.GetLastWriteTimeUtc(path).Ticks;
            if (writeTicks == _lastConfigWriteTicks) return;
            _lastConfigWriteTicks = writeTicks;

            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            var root = doc.RootElement;
            if (root.TryGetProperty("hotkey", out var hk) && hk.ValueKind == JsonValueKind.String)
            {
                string? spec = hk.GetString();
                if (!string.IsNullOrWhiteSpace(spec) && spec != _hotkeySpec)
                {
                    _hotkeySpec = spec!;
                    ParseHotkey(_hotkeySpec);
                    _hotkeyDownLast = false;
                    GD.Print($"[STS2 Damage] hotkey reloaded live: {_hotkeySpec}");
                }
            }
            bool showBars = !(root.TryGetProperty("show_bars", out var sb) && sb.ValueKind == JsonValueKind.False);
            if (showBars != _showBars)
            {
                _showBars = showBars;
                if (!_showBars) _bars?.Hide();
            }
        }
        catch (Exception ex) { GD.PrintErr($"[STS2 Damage] config reload failed: {ex.Message}"); }
    }

    private static Vector2 RootMouse()
    {
        try { return ((SceneTree)Engine.GetMainLoop()).Root.GetMousePosition(); }
        catch { return Vector2.Zero; }
    }

    private static void ParseHotkey(string? spec)
    {
        if (string.IsNullOrWhiteSpace(spec)) return;
        var parts = spec.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length == 0) return;

        var mods = new List<Key>();
        Key main = _hotkeyKey;
        foreach (var raw in parts)
        {
            string p = raw.ToLowerInvariant();
            switch (p)
            {
                case "cmd": case "meta": case "win": case "super": mods.Add(Key.Meta); break;
                case "shift": mods.Add(Key.Shift); break;
                case "alt": case "option": case "opt": mods.Add(Key.Alt); break;
                case "ctrl": case "control": mods.Add(Key.Ctrl); break;
                default:
                    if (Enum.TryParse<Key>(raw.ToUpperInvariant(), out var k)) main = k;
                    break;
            }
        }
        _hotkeyKey = main;
        _hotkeyMods.Clear();
        _hotkeyMods.AddRange(mods);
    }

    // ===== Harmony damage hook =====

    private static void TryApplyDamageHook()
    {
        try
        {
            var method = ResolveDamageMethod();
            if (method == null) { GD.Print("[STS2 Damage] damage hook not resolved; dealt attribution will use active player"); return; }
            // Map the parameter positions by name so the prefix survives the game reshuffling or
            // wrapping arguments (v0.113 moved to IEnumerable<DamageTargetData> targetData).
            var ps = method.GetParameters();
            _dTargets = Array.FindIndex(ps, p => p.Name == "targets" || p.Name == "targetData");
            _dAmount = Array.FindIndex(ps, p => p.Name == "amount" && p.ParameterType == typeof(decimal));
            _dProps = Array.FindIndex(ps, p => p.Name == "props");
            _dDealer = Array.FindIndex(ps, p => p.Name == "dealer");
            _dCard = Array.FindIndex(ps, p => p.Name == "cardSource");
            if (_dTargets < 0) { GD.Print("[STS2 Damage] damage hook: no targets parameter; dealt attribution will use active player"); return; }
            var prefix = new HarmonyMethod(typeof(DamageChartsMod).GetMethod(nameof(DamageArgsPrefix), BindingFlags.NonPublic | BindingFlags.Static));
            new Harmony("com.sts2damagecharts").Patch(method, prefix: prefix);
            GD.Print($"[STS2 Damage] damage dealer hook applied ({ps.Length} params, {ps[_dTargets].ParameterType.Name})");
        }
        catch (Exception ex) { GD.PrintErr($"[STS2 Damage] damage hook skipped: {ex.GetType().Name}: {ex.Message}"); }
    }

    // The game's hotkey dispatcher (NHotkeyManager._UnhandledInput) opens the deck/pile views on
    // bare keys like D with loose modifier matching, so Cmd+D would still open the deck. Patch it to
    // swallow the event when it matches OUR exact combo (key + required modifiers). Plain D is
    // untouched; the toggle itself is driven by polling in HandleHotkey().
    private static void TryApplySuppressHook()
    {
        // (a) Central hotkey dispatcher — swallow our exact combo so it can't trigger generic shortcuts.
        try
        {
            var method = AccessTools.Method(typeof(NHotkeyManager), "_UnhandledInput");
            if (method != null)
            {
                var prefix = new HarmonyMethod(typeof(DamageChartsMod).GetMethod(nameof(SuppressPrefix), BindingFlags.NonPublic | BindingFlags.Static));
                new Harmony("com.sts2damagecharts.suppress").Patch(method, prefix: prefix);
                GD.Print("[STS2 Damage] hotkey suppress hook applied");
            }
        }
        catch (Exception ex) { GD.PrintErr($"[STS2 Damage] hotkey suppress hook skipped: {ex.GetType().Name}: {ex.Message}"); }

        // (b) Block only the deck-open itself (NDeckViewScreen.ShowScreen) when our modifier is held.
        // This exists ONLY to stop a D-based hotkey (e.g. cmd+d) from also opening the deck — so it is
        // installed only when our hotkey actually uses the D key. With any other hotkey (the default is
        // bare C) there is no collision, and patching ShowScreen at all would needlessly risk the deck
        // not opening, so we skip it entirely.
        if (_hotkeyKey != Key.D) { GD.Print("[STS2 Damage] deck-open suppress hook not needed (hotkey isn't D)"); return; }
        // We deliberately do NOT patch the button's OnRelease: that handler also resets the button's
        // press animation, so skipping it leaves the button stuck mid-rotation. Letting OnRelease run
        // normally (press→release animation, no deck) while no-opping ShowScreen looks clean.
        try
        {
            var deckScreen = AccessTools.TypeByName("MegaCrit.Sts2.Core.Nodes.Screens.NDeckViewScreen");
            var showScreen = deckScreen != null ? AccessTools.Method(deckScreen, "ShowScreen") : null;
            if (showScreen == null) { GD.Print("[STS2 Damage] deck-open suppress hook not resolved"); return; }
            var dp = new HarmonyMethod(typeof(DamageChartsMod).GetMethod(nameof(DeckOpenPrefix), BindingFlags.NonPublic | BindingFlags.Static));
            new Harmony("com.sts2damagecharts.deck").Patch(showScreen, prefix: dp);
            GD.Print("[STS2 Damage] deck-open suppress hook applied");
        }
        catch (Exception ex) { GD.PrintErr($"[STS2 Damage] deck-open suppress hook skipped: {ex.GetType().Name}: {ex.Message}"); }
    }

    // Skip opening the deck view when our hotkey's modifier(s) are physically held (i.e. Cmd+D).
    // Returning false skips the original; __result stays null, which callers tolerate.
    private static bool DeckOpenPrefix()
    {
        try { if (OurModifiersHeld()) return false; } catch { }
        return true;
    }

    private static bool OurModifiersHeld()
    {
        if (_hotkeyMods.Count == 0) return false;
        foreach (var m in _hotkeyMods) if (!Input.IsPhysicalKeyPressed(m)) return false;
        return true;
    }

    // Return false to skip the game's hotkey dispatch for events that match our combo.
    // Also the one place mouse-wheel events reach us (no engine GUI callbacks on our CanvasLayer):
    // while the breakdown is up, route unhandled wheel notches into its scroll and swallow them.
    private static bool SuppressPrefix(InputEvent inputEvent)
    {
        try
        {
            if (inputEvent is InputEventKey k && MatchesOurCombo(k)) return false;
            if (inputEvent is InputEventMouseButton mb && mb.Pressed && (_detailVisible || _summaryActive || _recapVisible) && _detail != null)
            {
                if (mb.ButtonIndex == MouseButton.WheelUp) { _detail.ScrollBy(-3); return false; }
                if (mb.ButtonIndex == MouseButton.WheelDown) { _detail.ScrollBy(3); return false; }
            }
        }
        catch { }
        return true;
    }

    private static bool MatchesOurCombo(InputEventKey k)
    {
        if (k.PhysicalKeycode != _hotkeyKey && k.Keycode != _hotkeyKey) return false;
        foreach (var m in _hotkeyMods)
        {
            bool held = m switch
            {
                Key.Meta => k.MetaPressed,
                Key.Shift => k.ShiftPressed,
                Key.Alt => k.AltPressed,
                Key.Ctrl => k.CtrlPressed,
                _ => true,
            };
            if (!held) return false;
        }
        return true;
    }

    // The central overload every other Damage funnels into. v0.113+: IEnumerable<DamageTargetData>
    // targetData + decimal amount + props + dealer + cardSource (+ cardPlay, modifyDamageHookType).
    // Older builds: IEnumerable<Creature> targets + decimal amount + dealer + cardSource (7 or 6 params).
    // Overloads that take a DamageVar instead of a decimal amount are wrappers — never the funnel.
    private static MethodBase? ResolveDamageMethod()
    {
        MethodBase? best = null; int bestScore = -1;
        foreach (var m in typeof(MegaCrit.Sts2.Core.Commands.CreatureCmd).GetMethods(BindingFlags.Public | BindingFlags.Static))
        {
            if (m.Name != "Damage") continue;
            var ps = m.GetParameters();
            if (ps.Length < 2) continue;
            var t1 = ps[1].ParameterType;
            bool targetData = t1.IsGenericType && t1.GetGenericTypeDefinition() == typeof(IEnumerable<>)
                              && t1.GetGenericArguments()[0].Name == "DamageTargetData";
            bool creatures = t1 == typeof(IEnumerable<Creature>);
            if (!targetData && !creatures) continue;
            bool hasAmount = Array.Exists(ps, p => p.Name == "amount" && p.ParameterType == typeof(decimal));
            bool hasSource = Array.Exists(ps, p => p.Name == "cardSource") && Array.Exists(ps, p => p.Name == "dealer");
            if (!hasAmount || !hasSource) continue;
            int score = (targetData ? 100 : 0) + ps.Length;
            if (score > bestScore) { best = m; bestScore = score; }
        }
        return best;
    }

    private static int _dTargets = -1, _dAmount = -1, _dProps = -1, _dDealer = -1, _dCard = -1;
    private static FieldInfo? _targetDataField;

    // Generic prefix: pull the arguments by the positions mapped in TryApplyDamageHook and hand them
    // to DamagePrefix. Targets may be Creatures or DamageTargetData structs (read their .target field).
    private static void DamageArgsPrefix(object[] __args)
    {
        try
        {
            if (__args[_dTargets] is not System.Collections.IEnumerable raw) return;
            var targets = new List<Creature>();
            foreach (var o in raw)
            {
                if (o is Creature c) { targets.Add(c); continue; }
                if (o == null) continue;
                _targetDataField ??= o.GetType().GetField("target", BindingFlags.Public | BindingFlags.Instance);
                if (_targetDataField?.GetValue(o) is Creature tc) targets.Add(tc);
            }
            decimal amount = _dAmount >= 0 && __args[_dAmount] is decimal a ? a : 0m;
            var props = _dProps >= 0 && __args[_dProps] is MegaCrit.Sts2.Core.ValueProps.ValueProp vp ? vp : default;
            var dealer = _dDealer >= 0 ? __args[_dDealer] as Creature : null;
            var card = _dCard >= 0 ? __args[_dCard] as CardModel : null;
            DamagePrefix(targets, amount, props, dealer!, card!);
        }
        catch { /* never disrupt damage resolution */ }
    }

    // Doom executes via CreatureCmd.Kill (no Damage call), so tag the doomed creatures in the one static
    // DoomPower.DoomKill method. A single tiny patch — always on, unlike the old blanket power hooks.
    private static void TryApplyDoomHook()
    {
        try
        {
            var dk = AccessTools.DeclaredMethod(typeof(MegaCrit.Sts2.Core.Models.Powers.DoomPower), "DoomKill");
            if (dk == null) { GD.Print("[STS2 Damage] Doom hook not resolved"); return; }
            var prefix = new HarmonyMethod(typeof(DamageChartsMod).GetMethod(nameof(DoomKillPrefix), BindingFlags.NonPublic | BindingFlags.Static));
            new Harmony("com.sts2damagecharts.doom").Patch(dk, prefix: prefix);
            GD.Print("[STS2 Damage] Doom hook applied");
        }
        catch (Exception ex) { GD.PrintErr($"[STS2 Damage] Doom hook skipped: {ex.GetType().Name}: {ex.Message}"); }
    }

    // Damage blocked: Creature.DamageBlockInternal is the one synchronous spot where block absorbs a hit
    // (returns the amount absorbed). A postfix there is tiny and safe.
    private static void TryApplyBlockedHook()
    {
        try
        {
            var m = AccessTools.Method(typeof(Creature), "DamageBlockInternal");
            if (m == null) { GD.Print("[STS2 Damage] block hook not resolved"); return; }
            _blockHasDryRun = Array.Exists(m.GetParameters(), p => p.Name == "dryRun" && p.ParameterType == typeof(bool));
            var post = new HarmonyMethod(typeof(DamageChartsMod).GetMethod(_blockHasDryRun ? nameof(BlockedDryRunPostfix) : nameof(BlockedPostfix), BindingFlags.NonPublic | BindingFlags.Static));
            new Harmony("com.sts2damagecharts.block").Patch(m, postfix: post);
            GD.Print("[STS2 Damage] block hook applied");
        }
        catch (Exception ex) { GD.PrintErr($"[STS2 Damage] block hook skipped: {ex.GetType().Name}: {ex.Message}"); }
    }

    private static bool _blockHasDryRun; // v0.115+: the game also calls this only to PREVIEW a hit
    private static void BlockedDryRunPostfix(Creature __instance, decimal amount, bool dryRun, decimal __result)
    {
        // Every hit is previewed twice before it lands, and card/intent previews use it too. Counting those
        // made each hit into block count three times and shrank everyone else's share (Poison/Doom included).
        if (dryRun) { if (_pending.ContainsKey(__instance)) _previewAmount[__instance] = amount; return; }
        // The real call only names the blocked part; the size of the whole hit is what the preview just before it
        // was asked about. Needed to tell a fully blocked hit from one that also takes HP.
        if (_previewAmount.Remove(__instance, out var whole) && whole > amount) amount = whole;
        BlockedPostfix(__instance, amount, __result);
    }
    private static readonly Dictionary<Creature, decimal> _previewAmount = new();

    private static void BlockedPostfix(Creature __instance, decimal amount, decimal __result)
    {
        try
        {
            if (_disabled || __result <= 0 || __instance == null) return;
            if (__instance.IsPlayer)
            {
                int slot = SlotOf(__instance.Player);
                if (slot >= 0) _tracker.AddBlocked(slot, (int)__result);
                if (PendingFresh(__instance)) { ApplySupport(__instance, (int)__result); if (__result >= amount) ConsumePending(__instance); }
                return;
            }
            // Enemy block soaked part of a player's hit: that still counts as damage done (Joseph:
            // "count blocked damage as damage done"), credited to the same card/source. It's only a new
            // hit when the block took all of it (otherwise the HP part records the hit).
            if (!PendingFresh(__instance) || !_pending.TryGetValue(__instance, out var pend)) return;
            if (__result > MaxSaneHit) return;
            int dslot = DealtSlot(pend.Dealer);
            if (dslot < 0) return;
            int round = SafeCombatState()?.RoundNumber ?? 0;
            string src = pend.Label ?? "Status";
            int blocked = (int)__result;
            bool fullyBlocked = __result >= amount;
            _tracker.AddDealt(round, dslot, blocked, src, pend.Icon, countHit: fullyBlocked);
            ApplySupport(__instance, blocked);
            _tracker.AddLog(round, $"{src} → {TextHelper.SafeGetText(() => __instance.Monster!.Title) ?? "Enemy"}  {blocked} (blocked)", false);
            // Fully blocked = this hit is over. Its tag must not stay behind and claim the enemy's next HP loss.
            if (fullyBlocked) ConsumePending(__instance);
        }
        catch { }
    }

    // Which player slot a hit on an enemy belongs to (-1 = enemy-on-enemy, not player damage).
    private static int DealtSlot(Creature? dealer)
    {
        if (dealer != null && dealer.IsPlayer) return SlotOf(dealer.Player);
        if (dealer != null && dealer.IsPet) return SlotOf(dealer.PetOwner);
        if (dealer != null && dealer.IsMonster) return -1;
        return ActiveSlot();
    }

    // ===== Non-card source attribution from the call stack =====
    // A damaging power/relic/orb calls CreatureCmd.Damage from inside its own hook. Even though those hooks
    // are async, the code that makes the call is the compiler-generated state machine (e.g.
    // PoisonPower+<Trigger>d__7.MoveNext), which is nested INSIDE the model's type — so walking the stack
    // and climbing out of nested types finds the real source with zero extra Harmony patches. This is what
    // replaces the deadlock-prone blanket patching (source_hooks) as the default.
    private static Type[]? _sourceBases;
    private static readonly Dictionary<Type, (string Label, string? Icon, DotKind Dot)> _srcCache = new();

    private static Type[] SourceBases()
    {
        if (_sourceBases != null) return _sourceBases;
        var list = new List<Type>();
        foreach (var name in new[]
        {
            "MegaCrit.Sts2.Core.Models.PowerModel", "MegaCrit.Sts2.Core.Models.RelicModel",
            "MegaCrit.Sts2.Core.Models.OrbModel", "MegaCrit.Sts2.Core.Models.PotionModel",
            "MegaCrit.Sts2.Core.Models.CardModel", "MegaCrit.Sts2.Core.Models.EnchantmentModel",
            "MegaCrit.Sts2.Core.Models.AfflictionModel",
        })
        {
            try { var t = AccessTools.TypeByName(name); if (t != null) list.Add(t); } catch { }
        }
        return _sourceBases = list.ToArray();
    }

    private static bool IsSourceType(Type t)
    {
        foreach (var b in SourceBases()) if (b.IsAssignableFrom(t)) return true;
        return false;
    }

    private static Type? _lastStackType; // type found by the most recent SourceFromStack (for owner lookup)

    private static (string Label, string? Icon, DotKind Dot)? SourceFromStack()
    {
        try
        {
            var st = new System.Diagnostics.StackTrace(2, false);
            int n = Math.Min(st.FrameCount, 48);
            for (int i = 0; i < n; i++)
            {
                Type? t;
                try { t = st.GetFrame(i)?.GetMethod()?.DeclaringType; } catch { continue; }
                while (t != null && t.IsNested && !IsSourceType(t)) t = t.DeclaringType; // climb out of <X>d__N / closures
                if (t == null || t.IsAbstract || !IsSourceType(t)) continue;
                _lastStackType = t;
                return Describe(t);
            }
        }
        catch { }
        return null;
    }

    // The player (or their pet) who applied a power of this type to the target, if known.
    private static Creature? PowerApplier(Creature target, Type powerType)
    {
        try
        {
            foreach (var p in target.Powers)
                if (p.GetType() == powerType && p.Applier is { } a && (a.IsPlayer || a.IsPet)) return a;
        }
        catch { }
        return null;
    }

    // Owner of a non-card source: the applier for a power on the target, or the single player holding
    // that relic. Null (→ local player) when it can't be told apart.
    private static Creature? SourceOwner(Creature target, Type srcType, decimal amount)
    {
        try
        {
            if (typeof(PowerModel).IsAssignableFrom(srcType))
            {
                if (PowerApplier(target, srcType) is { } ap) return ap;
                // A power sitting on a PLAYER that hurts enemies without naming a dealer (Haunt...): it belongs to
                // the player who has it, not to whoever is looking. Two players with it: the one whose amount fits.
                Creature? any = null; int n = 0;
                foreach (var pl in _players)
                    foreach (var p in pl.Creature.Powers)
                        if (p.GetType() == srcType) { if (p.Amount == (int)amount) return pl.Creature; any = pl.Creature; n++; }
                return n == 1 ? any : null;
            }
            if (typeof(RelicModel).IsAssignableFrom(srcType))
            {
                Creature? found = null;
                foreach (var pl in _players)
                    foreach (var r in pl.Relics)
                        if (r.GetType() == srcType) { if (found != null) return null; found = pl.Creature; break; }
                return found;
            }
        }
        catch { }
        return null;
    }

    private static (string Label, string? Icon, DotKind Dot) Describe(Type t)
    {
        if (_srcCache.TryGetValue(t, out var hit)) return hit;
        DotKind dot = t == typeof(MegaCrit.Sts2.Core.Models.Powers.PoisonPower) ? DotKind.Poison
                    : t == typeof(MegaCrit.Sts2.Core.Models.Powers.DoomPower) ? DotKind.Doom : DotKind.None;
        string? label = null, icon = null;
        try
        {
            var model = ModelDb.GetByIdOrNull<AbstractModel>(ModelDb.GetId(t));
            if (model != null)
            {
                label = TextHelper.SafeGetText(() => t.GetProperty("Title")?.GetValue(model));
                foreach (var prop in new[] { "PackedIconPath", "ImagePath", "PortraitPath" })
                {
                    try { if (t.GetProperty(prop)?.GetValue(model) is string p && ResourceLoader.Exists(p)) { icon = p; break; } }
                    catch { }
                }
            }
        }
        catch { }
        if (string.IsNullOrEmpty(label)) label = TextHelper.HumanizeSourceType(t.Name);
        var r = (label!, icon, dot);
        _srcCache[t] = r;
        return r;
    }

    // Patch every PowerModel subclass's turn-start hook (where DoTs like Poison deal damage). The
    // prefix reads the power's own Title/icon from __instance — no stack walking — and stashes it as
    // the active source for the Damage call that immediately follows.
    private static void TryApplyPowerSourceHooks()
    {
        try
        {
            var bases = new List<Type>();
            foreach (var name in new[]
            {
                "MegaCrit.Sts2.Core.Models.PowerModel",  // Poison, Thorns, Black Hole, ...
                "MegaCrit.Sts2.Core.Models.RelicModel",  // Potion Shaped Rock, ...
                "MegaCrit.Sts2.Core.Models.OrbModel",    // Lightning, ...
                "MegaCrit.Sts2.Core.Models.PotionModel", // attack potions, ...
            })
            {
                var bt = AccessTools.TypeByName(name);
                if (bt != null) bases.Add(bt);
            }
            if (bases.Count == 0) { GD.Print("[STS2 Damage] source base types not found; non-card names disabled"); return; }

            var prefix = new HarmonyMethod(typeof(DamageChartsMod).GetMethod(nameof(PowerSourcePrefix), BindingFlags.NonPublic | BindingFlags.Static));
            var doomPrefix = new HarmonyMethod(typeof(DamageChartsMod).GetMethod(nameof(DoomKillPrefix), BindingFlags.NonPublic | BindingFlags.Static));
            try { var dp = "res://images/atlases/power_atlas.sprites/doom.tres"; if (ResourceLoader.Exists(dp)) _doomIcon = dp; } catch { }
            var h = new Harmony("com.sts2damagecharts.powers");

            Type[] types;
            try { types = typeof(CombatManager).Assembly.GetTypes(); }
            catch (ReflectionTypeLoadException ex) { types = ex.Types.Where(t => t != null).ToArray()!; }

            // Patch every overridden hook method (void/Task) on each power subclass — e.g.
            // AfterSideTurnStart (Poison), BeforeDamageReceived (Thorns), AfterCardPlayed /
            // AfterStarsGained (Black Hole), etc. The prefix stamps that power as the active source
            // for the Damage call that follows, so all damaging powers get named without a hardcoded list.
            int n = 0;
            foreach (var t in types)
            {
                if (t == null || t.IsAbstract) continue;
                bool isSource = false;
                foreach (var bt in bases) if (t.IsSubclassOf(bt)) { isSource = true; break; }
                if (!isSource) continue;

                // Doom kills via CreatureCmd.Kill (animation-delayed) — pre-tag the doomed creatures by
                // reference so the kill-time HP loss is labeled "Doom" regardless of timing.
                if (t.Name == "DoomPower")
                {
                    var dk = AccessTools.DeclaredMethod(t, "DoomKill");
                    if (dk != null) { try { h.Patch(dk, prefix: doomPrefix); } catch { } }
                }

                foreach (var m in t.GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
                {
                    try
                    {
                        if (m.IsSpecialName || m.IsAbstract || m.IsGenericMethod) continue;
                        var baseDecl = m.GetBaseDefinition().DeclaringType;
                        if (baseDecl == m.DeclaringType || baseDecl == typeof(object)) continue; // only real hook overrides
                        var rt = m.ReturnType;
                        if (rt != typeof(void) && !typeof(System.Threading.Tasks.Task).IsAssignableFrom(rt)) continue;
                        h.Patch(m, prefix: prefix);
                        n++;
                    }
                    catch { }
                }
            }
            GD.Print($"[STS2 Damage] power-source hooks applied to {n} methods");
        }
        catch (Exception ex) { GD.PrintErr($"[STS2 Damage] power-source hooks skipped: {ex.Message}"); }
    }

    // Pre-tag doomed creatures so their kill-time HP loss is attributed to "Doom".
    private static void DoomKillPrefix(System.Collections.Generic.IReadOnlyList<Creature> creatures)
    {
        try
        {
            if (creatures == null) return;
            var doom = Describe(typeof(MegaCrit.Sts2.Core.Models.Powers.DoomPower));
            foreach (var c in creatures)
            {
                if (c == null || c.IsDead) continue;
                ConsumePending(c); // any earlier hit is over
                _doomTags[c] = new DoomTag { Label = doom.Label, Icon = doom.Icon ?? _doomIcon, At = Time.GetTicksMsec(),
                    Shares = OwnerShares(c.GetPower<MegaCrit.Sts2.Core.Models.Powers.DoomPower>()) };
            }
        }
        catch { }
    }

    private static void PowerSourcePrefix(object __instance)
    {
        try
        {
            var t = __instance.GetType();
            string? label = TextHelper.SafeGetText(() => t.GetProperty("Title")?.GetValue(__instance));
            if (string.IsNullOrEmpty(label)) return;
            string? icon = null;
            foreach (var prop in new[] { "PackedIconPath", "ImagePath" }) // powers/relics/orbs use PackedIconPath; potions use ImagePath
            {
                try { if (t.GetProperty(prop)?.GetValue(__instance) is string p && ResourceLoader.Exists(p)) { icon = p; break; } }
                catch { }
            }
            _activeSource = (label!, icon);
            _activeFrame = _frame;
        }
        catch { }
    }

    private static void DamagePrefix(IEnumerable<Creature> targets, decimal amount, MegaCrit.Sts2.Core.ValueProps.ValueProp props, Creature dealer, CardModel cardSource)
    {
        try
        {
            if (targets == null) return;
            if (dealer != null && dealer.IsDead) return; // the game drops this hit too
            string label;
            string? icon = null;
            DotKind dot = DotKind.None;
            Type? srcType = null;
            if (cardSource != null)
            {
                label = TextHelper.SafeGetText(() => cardSource.Title) ?? "Card";
                try { if (cardSource.HasPortrait) icon = cardSource.PortraitPath; } catch { }
            }
            else if (dealer != null && dealer.IsPet)
            {
                // Pet/summon attack (e.g. Osty) — credit the pet by name (the commanding card isn't on this call).
                label = TextHelper.SafeGetText(() => dealer.Monster!.Title) ?? "Pet";
            }
            else if (ActiveFresh())
            {
                // A power's hook tagged this damage just before calling Damage (e.g. Poison). Only used
                // when fresh (~same frame) so a stale passive-relic stamp can't mislabel this hit.
                label = _activeSource!.Value.Label;
                icon = _activeSource.Value.Icon;
                _activeSource = null; // consume
            }
            else if (SourceFromStack() is { } src)
            {
                // A power/relic/orb/potion hook is on the call stack (Poison, Thorns, Lightning, ...).
                label = src.Label; icon = src.Icon; dot = src.Dot;
                srcType = _lastStackType;
            }
            else label = "Status"; // unattributed non-card damage
            foreach (var t in targets)
            {
                if (t == null || t.IsDead) continue;
                var tl = label; var ti = icon; var td = dot;
                // Belt-and-braces Poison check: dealer-less, card-less hit equal to the target's poison stacks.
                if (td == DotKind.None && cardSource == null && dealer == null && label == "Status")
                {
                    try
                    {
                        var pp = t.GetPower<MegaCrit.Sts2.Core.Models.Powers.PoisonPower>();
                        if (pp != null && pp.Amount == (int)amount)
                        {
                            var ps = Describe(typeof(MegaCrit.Sts2.Core.Models.Powers.PoisonPower));
                            tl = ps.Label; ti = ps.Icon; td = DotKind.Poison;
                        }
                    }
                    catch { }
                }
                // Multiplayer: dealer-less hits on enemies (Poison, Doom, relics) are credited to the player
                // who applied the power / owns the relic, not whoever's machine this is.
                var owner = dealer;
                if (owner == null && !t.IsPlayer)
                    owner = td == DotKind.Poison ? PowerApplier(t, typeof(MegaCrit.Sts2.Core.Models.Powers.PoisonPower))
                          : srcType != null ? SourceOwner(t, srcType, amount) : null;
                SetPending(t, (tl, owner, ti, td));
                TagSupport(t, amount, props, dealer, cardSource);
            }
        }
        catch { /* never disrupt damage resolution */ }
    }

    // ===== Per-frame tick =====

    private static void Tick()
    {
        if (_disabled || !_initialized) return;
        try
        {
            _frame++;
            if (_frame % 30 == 0) ReloadConfigIfChangedOnDisk();
            if (_frame % 20 == 0) { try { PollDebugCommands(); } catch { } }
            if (_frame > 120 && _frame % 30 == 0)
            {
                try { UiTheme.EnsurePanelStyle(((SceneTree)Engine.GetMainLoop()).Root); } catch { }
            }
            HandleHotkey();

            // Run lifecycle: a fresh run (not-in-progress -> in-progress) clears the run-wide aggregate
            // so the recap never shows a previous run's data.
            bool runActive = SafeIsRunInProgress();
            if (runActive && !_runActiveLast) { _run.Clear(); _recapVisible = false; }
            _runActiveLast = runActive;

            bool inCombat = SafeIsInCombat();
            // Edge handlers are contained AND state advances regardless, so a throw here can never
            // retry every frame (which previously stormed Godot's exception logger into a beachball).
            if (inCombat != _combatLast)
            {
                try { if (inCombat) OnCombatStart(); else OnCombatEnd(); }
                catch (Exception ex) { GD.PrintErr($"[STS2 Damage] lifecycle error: {ex.Message}"); }
                _combatLast = inCombat;
            }

            if (inCombat)
            {
                var cs = SafeCombatState();
                if (cs != null)
                {
                    SubscribeNewCreatures(cs); // keep tracking even while hidden
                    try { _tracker.CurrentRound = cs.RoundNumber; } catch { }
                    if (_frame % 10 == 0) RefreshHud(cs);
                    // Sticky: did this combat reach a real conclusion (all enemies dead, or local player
                    // dead)? If the player abandons the fight instead, this stays false and we suppress the
                    // end-of-combat summary.
                    if (!_combatResolved && IsCombatResolved(cs)) _combatResolved = true;
                    if (IsMenuOpen() || (IsBlockingUiOpen() && !_combatResolved))
                    {
                        // A game menu/modal (or a mid-fight overlay like card select) is on top — get out of its way.
                        _bars?.Hide(); _tooltip?.Hide(); _meter?.Hide(); _detail?.SetVisible(false);
                    }
                    else if (_detailVisible && _detail != null)
                    {
                        // Full-screen breakdown is up — it takes over; hide the compact bars/tooltip.
                        _bars?.Hide(); _tooltip?.Hide(); _meter?.Hide();
                        _detail.Hud = _hud;
                        _detail.SummaryMode = false; _detail.RecapMode = false; _detail.UiScaleMul = _uiScale;
                        _detail.ShowRunHistory = true;
                        _detail.RunFights = _run.HasData() ? _run.EncounterStats(_localSlot) : null;
                        _detail.SetVisible(true);
                        _detail.Render(_tracker.SourceSnapshot(), _tracker.Snapshot(), Palette);
                        _detail.UpdateMouse(Input.IsMouseButtonPressed(MouseButton.Left));
                        if (_detail.TakeCloseRequest()) { _detailVisible = false; _detail.SetVisible(false); } // ✕ clicked

                    }
                    else if (_combatResolved)
                    {
                        // The fight is won/lost: the old bar chart drops out, but the meter stays up on the
                        // right showing the finished fight.
                        _bars?.Hide(); _tooltip?.Hide(); _detail?.SetVisible(false);
                        RenderMeter(inCombat: true, postFight: true);
                    }
                    else
                    {
                        _detail?.SetVisible(false);
                        if (_showBars && _useMeter && _meter != null)
                            RenderMeter(inCombat: true, postFight: false);
                        else if (_showBars && _bars != null)
                        {
                            _bars.UiScaleMul = _uiScale;
                            _bars.Render(_tracker.Snapshot(), Palette);
                            // Poll-based drag + click + hover (no input overrides).
                            if (_bars.UpdateMouse(Input.IsMouseButtonPressed(MouseButton.Left))) SaveConfig();
                            if (_bars.TakeClick()) { _detailVisible = !_detailVisible; _detail?.SetVisible(_detailVisible); } // click chart → toggle details
                            if (!_bars.IsDragging && _bars.TryGetHover(out var hv)) _tooltip?.Render(hv, RootMouse());
                            else _tooltip?.Hide();
                        }
                    }
                }
            }
            else if (_recapVisible && _recapEnabled && _run.HasData() && _detail != null)
            {
                // On-demand run recap: a full-screen takeover shown out of combat (e.g. over the run's
                // victory/death screen). Unlike the in-combat takeover this is NOT gated by blocking UI,
                // so it can appear on top of the game's end screen.
                // The fight summary (if up) stays pending underneath and comes back when the recap closes.
                _bars?.Hide(); _tooltip?.Hide(); _meter?.Hide(); _post?.Hide();
                _detail.SummaryMode = false; _detail.RecapMode = true; _detail.ShowRunHistory = false; _detail.UiScaleMul = _uiScale; _detail.SetVisible(true);
                _detail.Render(_run.RunSourceSnapshot(), _run.RunChartSnapshot(), Palette);
                _detail.UpdateMouse(Input.IsMouseButtonPressed(MouseButton.Left));
                if (_detail.TakeCloseRequest()) { _recapVisible = false; _detail.RecapMode = false; _detail.SetVisible(false); }
            }
            else if (_summaryActive && _post != null)
            {
                // End-of-fight summary (Details-style window, draggable, player tabs), with the meter still up.
                _bars?.Hide(); _tooltip?.Hide(); _detail?.SetVisible(false);
                if (IsMapOpen()) { _summaryActive = false; _postFight = false; _post.Hide(); }
                else if (IsMenuOpen()) { _post.Hide(); _meter?.Hide(); }
                else
                {
                    _post.UiScaleMul = _uiScale;
                    _post.Render(_tracker.SourceSnapshot(), Palette, _lastFightWon ? "Fight Summary" : "Fight Summary (defeat)");
                    if (_post.UpdateMouse(Input.IsMouseButtonPressed(MouseButton.Left))) SaveConfig();
                    if (_post.TakeCloseRequest()) { _summaryActive = false; _post.Hide(); }
                    if (_useMeter && _showBars) RenderMeter(inCombat: false, postFight: true);
                }
            }
            else if (_useMeter && _showBars && _meterOutOfCombat && runActive && _run.HasData() && !IsMenuOpen())
            {
                // Right after a fight (rewards) the meter shows that fight; once on the map (rest site, shop,
                // events) it shows the whole run so far.
                if (_postFight && IsMapOpen()) _postFight = false;
                RenderMeter(inCombat: false, postFight: _postFight);
            }
            else _meter?.Hide();
            if (!_summaryActive) _post?.Hide();

            // Map: whole-run stats window (dismissable with ✕ until the next fight).
            bool showRun = _runPanelOnMap && !inCombat && runActive && _run.HasData() && !_summaryActive && !_recapVisible
                           && !_runPanelDismissed && IsMapOpen() && !IsMenuOpen();
            if (showRun)
            {
                try
                {
                    if (_runPanel == null || !_runPanel.IsValid())
                    {
                        var root = ((SceneTree)Engine.GetMainLoop()).Root;
                        UiTheme.EnsureFont(root);
                        Vector2? rp = (_runXFrac.HasValue && _runYFrac.HasValue) ? new Vector2(_runXFrac.Value, _runYFrac.Value) : null;
                        _runPanel = new PostFightView(root, rp);
                    }
                    int fights = _run.EncounterStats(_localSlot).Count;
                    _runPanel.UiScaleMul = _uiScale;
                    _runPanel.SubPrefix = $"{fights} fight{(fights == 1 ? "" : "s")}  ·  ";
                    _runPanel.Render(_run.RunSourceSnapshot(), Palette, "Run Stats");
                    if (_runPanel.UpdateMouse(Input.IsMouseButtonPressed(MouseButton.Left))) SaveConfig();
                    if (_runPanel.TakeCloseRequest()) { _runPanelDismissed = true; _runPanel.Hide(); }
                }
                catch { }
            }
            else _runPanel?.Hide();

            _errCount = 0;
        }
        catch (Exception ex)
        {
            // Disable fast on repeated errors so we never spam the broken logger or stall the game.
            if (++_errCount >= 5) HardDisable($"repeated errors: {ex.Message}");
        }
    }

    // Permanent kill-switch. Stops the per-frame tick AND removes our Harmony patches so any faulting
    // woven method (e.g. a "Bad IL range" power hook) reverts to the game's original IL — otherwise the
    // game keeps invoking the broken method every frame and the failsafe can't actually contain it.
    private static void HardDisable(string reason)
    {
        if (_disabled) return;
        _disabled = true;
        _initialized = false;
        try { GD.PrintErr($"[STS2 Damage] disabled: {reason}"); } catch { }
        try { ((SceneTree)Engine.GetMainLoop()).Disconnect(SceneTree.SignalName.ProcessFrame, _tickCallable); } catch { }
        foreach (var id in HarmonyIds) { try { new Harmony(id).UnpatchAll(id); } catch { } }
        SafeTeardown();
    }

    private static void HandleHotkey()
    {
        // Typing in a text box (a chat box, the dev console) must not toggle the breakdown.
        try
        {
            var focus = ((SceneTree)Engine.GetMainLoop()).Root.GuiGetFocusOwner();
            if (focus is LineEdit || focus is TextEdit) { _hotkeyDownLast = true; return; }
        }
        catch { }
        bool down = Input.IsPhysicalKeyPressed(_hotkeyKey);
        foreach (var m in _hotkeyMods) down = down && Input.IsPhysicalKeyPressed(m);
        if (down && !_hotkeyDownLast)
        {
            if (SafeIsInCombat())
            {
                _detailVisible = !_detailVisible; _detail?.SetVisible(_detailVisible);
            }
            else if (_recapEnabled && _run.HasData())
            {
                // Opens the run recap on top of whatever is up (fight summary, meter); closing it brings
                // those back exactly as they were.
                _recapVisible = !_recapVisible;
                if (!_recapVisible) _detail?.SetVisible(false);
            }
            else if (_summaryActive)
            {
                _summaryActive = false; _detail?.SetVisible(false);
            }
            else { _detailVisible = !_detailVisible; _detail?.SetVisible(_detailVisible); }
        }
        _hotkeyDownLast = down;
    }

    // ===== Combat lifecycle =====

    private static void OnCombatStart()
    {
        var rs = SafeRunState();
        _players = rs?.Players ?? (IReadOnlyList<Player>)Array.Empty<Player>();
        if (_players.Count == 0) return;

        var labels = new string[_players.Count];
        var icons = new string?[_players.Count];
        var colors = new Color[Math.Max(_players.Count, UiTheme.Players.Length)];
        for (int c = 0; c < colors.Length; c++) colors[c] = UiTheme.Players[c % UiTheme.Players.Length];
        Player? me = rs != null ? LocalContext.GetMe(rs) : null;
        int localSlot = 0;
        for (int i = 0; i < _players.Count; i++)
        {
            // Same as the game's left-side player panel: platform (Steam) name + the character's top-bar icon.
            var pl = _players[i];
            string? name = null;
            try { name = MegaCrit.Sts2.Core.Platform.PlatformUtil.GetPlayerNameRaw(RunManager.Instance.NetService.Platform, pl.NetId); } catch { }
            if (string.IsNullOrWhiteSpace(name)) name = TextHelper.SafeGetText(() => pl.Character.Title) ?? $"P{i + 1}";
            icons[i] = CharacterIconPath(pl);
            colors[i] = CharacterColor(pl, i);
            if (ReferenceEquals(pl, me)) localSlot = i;
            labels[i] = name!;
        }

        _summaryActive = false; // a new fight clears any lingering end-of-combat summary
        _recapVisible = false;   // the recap is an out-of-combat view
        _combatResolved = false; // until enemies/player actually die, this combat hasn't ended naturally
        _postFight = false;
        _runPanelDismissed = false;
        _runPanel?.Hide();
        _localSlot = localSlot;
        _tracker.Reset(_players.Count, labels, localSlot, icons);
        Palette = colors;
        _pending.Clear(); _pendingAt.Clear(); _supportTags.Clear(); _doomTags.Clear(); _splitCarry.Clear(); _previewAmount.Clear();
        UnsubscribeAll();
        EnsureViews();
        HookCombatEndEvent();
        GD.Print($"[STS2 Damage] combat start ({_players.Count} player(s))");
    }

    // 12-20: a fight that is won during the ENEMY turn (Doom at end of turn, Poison, thorns...) ends inside one
    // frame: IsInProgress flips false before the per-frame poll ever sees every enemy dead, so _combatResolved
    // stayed false and the Fight Summary / post-fight meter never showed (Joseph's logs: 8 of 20 wins on 12-20).
    // The game's own CombatEnded event only fires for a real win or loss (never for Save & Quit / F5 reload),
    // so it is the reliable signal; it can arrive after OnCombatEnd (EndCombatInternal awaits the save first).
    private static CombatManager? _hookedCm;
    private static void HookCombatEndEvent()
    {
        try
        {
            var cm = CombatManager.Instance;
            if (cm == null || ReferenceEquals(cm, _hookedCm)) return;
            if (_hookedCm != null) _hookedCm.CombatEnded -= OnGameCombatEnded;
            cm.CombatEnded += OnGameCombatEnded;
            _hookedCm = cm;
        }
        catch (Exception ex) { GD.PrintErr($"[STS2 Damage] combat-end event hook failed: {ex.Message}"); }
    }

    private static void OnGameCombatEnded(MegaCrit.Sts2.Core.Rooms.CombatRoom _)
    {
        try
        {
            if (_combatResolved) return;
            _combatResolved = true;
            if (_combatLast) return; // still inside the fight: the normal per-frame path handles it from here
            // OnCombatEnd already ran and treated the fight as abandoned: show what a win/loss shows.
            _summaryActive = _summaryOnEnd && _tracker.HasData();
            _postFight = _tracker.HasData();
            GD.Print($"[STS2 Damage] combat resolved by game event (summary={_summaryActive})");
        }
        catch (Exception ex) { GD.PrintErr($"[STS2 Damage] combat-end event error: {ex.Message}"); }
    }

    private static void OnCombatEnd()
    {
        UnsubscribeAll();
        _pending.Clear(); _pendingAt.Clear(); _supportTags.Clear(); _doomTags.Clear(); _splitCarry.Clear(); _previewAmount.Clear();
        _bars?.Hide();
        _tooltip?.Hide();
        _meter?.Hide();
        _hud.Enemies.Clear();
        // Fold this combat into the run-wide aggregate before the next combat's Reset() wipes the tracker.
        if (_tracker.HasData()) _run.Fold(_tracker.SourceSnapshot(), _tracker.Snapshot());
        // Auto-show the breakdown as an end-of-combat summary (until dismissed / map / next fight), but
        // only for a real win/loss — not when the player abandons combat (e.g. quits to the menu).
        _summaryActive = _summaryOnEnd && _combatResolved && _tracker.HasData();
        _postFight = _combatResolved && _tracker.HasData();
        try { _lastFightWon = _localSlot < _players.Count && _players[_localSlot]?.Creature?.IsDead != true; } catch { _lastFightWon = true; }
        if (_post != null) _post.ViewSlot = -1; // open on your own stats
        if (!_summaryActive) _detail?.SetVisible(false);
        GD.Print($"[STS2 Damage] combat end (summary={_summaryActive})");
    }

    private static void EnsureMeter()
    {
        if (!_useMeter) return;
        try
        {
            if (_meter != null && _meter.IsValid()) return;
            var root = ((SceneTree)Engine.GetMainLoop()).Root;
            UiTheme.EnsureFont(root);
            Vector2? savedPos = (_posXFrac.HasValue && _posYFrac.HasValue) ? new Vector2(_posXFrac.Value, _posYFrac.Value) : null;
            _meter = new MeterView(root, savedPos) { Mode = _meterMode, MaxRows = _meterRows, WidthBase = _meterWidth, RowScale = _meterRowScale, UiScaleMul = _uiScale };
        }
        catch (Exception ex) { GD.PrintErr($"[STS2 Damage] failed to create meter: {ex.Message}"); }
    }

    // Live enemy debuffs + the local player's Doom/Poison totals for the meter and breakdown.
    private static void RefreshHud(CombatState cs)
    {
        try
        {
            DotReader.ReadEnemies(cs, _hud);
            var snap = _tracker.SourceSnapshot();
            int slot = Math.Clamp(snap.LocalSlot, 0, Math.Max(0, snap.PerPlayer.Length - 1));
            if (slot < snap.PerPlayer.Length) { _hud.Dots = snap.PerPlayer[slot].Dots; _hud.DealtTotal = snap.PerPlayer[slot].DealtTotal; }
        }
        catch { }
    }

    // Draw + drive the Details-style meter for the current moment:
    //  - in combat: live fight (or run-so-far + this fight when "Run" is chosen);
    //  - post-fight (rewards): the finished fight by default, whole run on "Run" — the fight is already
    //    folded into the run aggregate once combat has ended, so no double counting;
    //  - between fights: the whole run.
    private static void RenderMeter(bool inCombat, bool postFight)
    {
        EnsureMeter();
        if (_meter == null) return;
        _meter.UiScaleMul = _uiScale;
        var fight = _tracker.SourceSnapshot();
        bool folded = !inCombat; // after OnCombatEnd the fight is inside _run
        bool canToggle = inCombat || postFight;
        bool runSeg = canToggle ? (_meter.RunSegmentChosen && _run.HasData()) : true;
        SourceSnapshot snap;
        if (!runSeg) snap = fight;
        else if (folded) snap = _run.HasData() ? _run.RunSourceSnapshot() : fight;
        else snap = _run.RunWithLive(fight);
        _meter.Render(new MeterInput
        {
            Snap = snap,
            Hud = inCombat && !postFight ? _hud : null,
            InCombat = inCombat && !postFight,
            RunSegment = runSeg,
            CanToggleSegment = canToggle && _run.HasData(),
            Palette = Palette,
        });
        if (_meter.UpdateMouse(Input.IsMouseButtonPressed(MouseButton.Left))) SaveConfig();
        if (_meter.ModeChanged) { _meter.ModeChanged = false; _meterMode = _meter.Mode; SaveConfig(); }
        if (_meter.TakeRowClick())
        {
            if (inCombat && !postFight) { _detailVisible = true; _detail?.SetVisible(true); }
            else if (_recapEnabled && _run.HasData()) { _recapVisible = true; } // → run recap (summary returns after)
        }
    }

    // The character's own color: the bright one the game uses for that player's targeting line in co-op
    // (Ironclad red, Silent green, Defect blue, Necrobinder pink, Regent gold), else its name color.
    private static Color CharacterColor(Player pl, int slot)
    {
        try
        {
            var ch = pl.Character;
            var c = ch.RemoteTargetingLineColor;
            if (c.R + c.G + c.B > 0.3f) return new Color(c.R, c.G, c.B, 1f);
            c = ch.NameColor;
            if (c.R + c.G + c.B > 0.3f) return new Color(c.R, c.G, c.B, 1f);
        }
        catch { }
        return UiTheme.Players[slot % UiTheme.Players.Length];
    }

    // res:// path of a character's top-bar icon (the art beside each name in the player panel).
    private static string? CharacterIconPath(Player pl)
    {
        try
        {
            var ch = pl.Character;
            var prop = ch.GetType().GetProperty("IconTexturePath", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
            if (prop?.GetValue(ch) is string p && ResourceLoader.Exists(p)) return p;
            var tex = ch.IconTexture;
            if (tex != null && !string.IsNullOrEmpty(tex.ResourcePath)) return tex.ResourcePath;
        }
        catch { }
        return null;
    }

    private static void EnsureViews()
    {
        try
        {
            var root = ((SceneTree)Engine.GetMainLoop()).Root;
            UiTheme.EnsureFont(root);
            UiTheme.EnsurePanelStyle(root);
            Vector2? savedPos = (_posXFrac.HasValue && _posYFrac.HasValue) ? new Vector2(_posXFrac.Value, _posYFrac.Value) : null;
            if (_bars == null || !_bars.IsValid()) _bars = new DamageChartView(root, savedPos);
            EnsureMeter();
            if (_post == null || !_post.IsValid())
            {
                Vector2? pp = (_postXFrac.HasValue && _postYFrac.HasValue) ? new Vector2(_postXFrac.Value, _postYFrac.Value) : null;
                _post = new PostFightView(root, pp);
            }
            // _detail may have been freed by the game (its content can be reparented under NGlobalUi).
            if (_detail != null && !_detail.IsValid()) { _detail.Dispose(); _detail = null; }
            if (_detail == null) _detail = new DamageDetailView(root);
            if (_tooltip == null || !_tooltip.IsValid()) _tooltip = new DamageTooltipView(root);
            if (_detail != null) { _detail.HotkeyHint = _hotkeySpec.ToUpperInvariant(); _detail.UiScaleMul = _uiScale; }
            if (_bars != null) _bars.UiScaleMul = _uiScale;
            _detail?.SetVisible(_detailVisible);
        }
        catch (Exception ex) { GD.PrintErr($"[STS2 Damage] failed to create views: {ex.Message}"); }
    }

    // ===== Capture =====

    private static void SubscribeNewCreatures(CombatState cs)
    {
        for (int i = 0; i < _players.Count; i++)
        {
            var pc = _players[i].Creature;
            if (pc != null) Subscribe(pc);
        }
        try { foreach (var e in cs.Enemies) if (e != null) Subscribe(e); }
        catch { /* enemy list may mutate; catch stragglers next frame */ }
    }

    private static void Subscribe(Creature creature)
    {
        if (_subs.ContainsKey(creature)) return;
        Action<int, int> handler = (oldHp, newHp) => OnHpChanged(creature, oldHp, newHp);
        creature.CurrentHpChanged += handler;
        _subs[creature] = handler;
        // Block gained is captured the same event-driven way as HP: sum positive BlockChanged deltas.
        Action<int, int> bh = (oldBlock, newBlock) => OnBlockChanged(creature, oldBlock, newBlock);
        try { creature.BlockChanged += bh; _blockSubs[creature] = bh; } catch { }
    }

    private static void UnsubscribeAll()
    {
        foreach (var kv in _subs) { try { kv.Key.CurrentHpChanged -= kv.Value; } catch { } }
        _subs.Clear();
        foreach (var kv in _blockSubs) { try { kv.Key.BlockChanged -= kv.Value; } catch { } }
        _blockSubs.Clear();
    }

    // Did this combat reach a natural conclusion (win/lose) rather than being abandoned (quit to menu)?
    // The game's own end-of-combat flags are the reliable signal — they're set as combat winds down to
    // victory/defeat but not when combat is torn down by leaving. Creature-death checks are a fallback.
    private static bool IsCombatResolved(CombatState cs)
    {
        try
        {
            var cm = CombatManager.Instance;
            if (cm != null && (cm.IsOverOrEnding || cm.IsEnding)) return true;
        }
        catch { }
        try
        {
            if (_localSlot >= 0 && _localSlot < _players.Count && _players[_localSlot]?.Creature?.IsDead == true)
                return true; // local player defeated
            bool anyEnemyAlive = false, anyEnemy = false;
            foreach (var e in cs.Enemies) { if (e == null) continue; anyEnemy = true; if (e.IsAlive) { anyEnemyAlive = true; break; } }
            if (anyEnemy && !anyEnemyAlive) return true; // all enemies defeated
        }
        catch { }
        return false;
    }

    private static void OnBlockChanged(Creature creature, int oldBlock, int newBlock)
    {
        if (_disabled) return;
        try
        {
            int gained = newBlock - oldBlock;
            if (gained <= 0 || !creature.IsPlayer) return; // only block *gained*, players only
            int slot = SlotOf(creature.Player);
            if (slot >= 0) _tracker.AddBlock(slot, gained);
        }
        catch { /* overlay must never break combat */ }
    }

    private static void OnHpChanged(Creature creature, int oldHp, int newHp)
    {
        if (_disabled) return;
        try
        {
            int lost = oldHp - newHp;
            if (lost == 0) return;

            int round = SafeCombatState()?.RoundNumber ?? 0;

            if (lost < 0) // HP gained — a heal (tracked as a per-player total, players only)
            {
                if (!creature.IsPlayer) return;
                int hslot = SlotOf(creature.Player);
                if (hslot < 0) return;
                int healed = -lost;
                _tracker.AddHealed(hslot, healed);
                _tracker.AddLog(round, $"{MaybeName(creature)} healed  {healed}", false);
                return;
            }

            _pending.TryGetValue(creature, out var pend);
            // Doom execution: takes all remaining HP at once, unless a hit that started later is the one landing.
            DoomTag? doomTag = null;
            if (newHp <= 0 && _doomTags.Remove(creature, out var dt) && !PendingFresh(creature) && Time.GetTicksMsec() - dt.At <= DoomFreshMs)
            {
                doomTag = dt;
                pend = (dt.Label, null, dt.Icon, DotKind.Doom);
            }

            if (lost > MaxSaneHit) return; // placeholder-HP resets, not damage

            if (creature.IsPlayer)
            {
                int slot = SlotOf(creature.Player);
                if (slot < 0) return;
                if (doomTag != null) { }
                else if (PendingFresh(creature)) { ApplySupport(creature, lost); ConsumePending(creature); } else pend = default;
                string attacker = (pend.Dealer != null && pend.Dealer.IsMonster)
                    ? (TextHelper.SafeGetText(() => pend.Dealer!.Monster!.Title) ?? "Enemy")
                    : (pend.Label ?? ConsumeActive().Label ?? "Unknown");
                string victim = MaybeName(creature);
                _tracker.AddTaken(round, slot, lost, attacker);
                _tracker.AddLog(round, $"{attacker} → {victim}  {lost}", true);
                return;
            }

            // Enemy lost HP -> damage dealt by a player (or their pet/summon, e.g. Necrobinder's Osty).
            // Only HP loss from a real hit counts: a Damage call or Doom kill tagged this enemy moments ago.
            // HP that vanishes any other way (scripted despawns, phase changes, placeholder HP) isn't damage.
            if (doomTag != null) { }
            else if (!PendingFresh(creature))
            {
                var act = ConsumeActive(); // opt-in source_hooks path (relics/orbs stamped this frame)
                if (act.Label == null) return;
                pend = (act.Label, null, act.Icon, DotKind.None);
            }
            else { ApplySupport(creature, lost); ConsumePending(creature); }
            string src = pend.Label ?? "Status"; string? icon = pend.Icon;
            string enemyName = TextHelper.SafeGetText(() => creature.Monster!.Title) ?? "Enemy";
            if (pend.Dot != DotKind.None)
            {
                // Poison ticks and Doom kills belong to everyone who stacked them, in proportion.
                var shares = doomTag?.Shares ?? OwnerShares(creature.GetPower<MegaCrit.Sts2.Core.Models.Powers.PoisonPower>());
                if (shares.Count == 0) { int me = DealtSlot(pend.Dealer); if (me < 0) return; shares.Add((me, 1.0)); }
                var split = SplitDamage(creature, pend.Dot, lost, shares);
                int killer = -1, most = 0;
                foreach (var (s, a) in split) if (a > most) { most = a; killer = s; }
                foreach (var (s, a) in split)
                {
                    _tracker.AddDealt(round, s, a, src, icon);
                    _tracker.AddDot(s, pend.Dot, a, newHp <= 0 && s == killer); // one kill, to the biggest part
                    string who = split.Count > 1 && s < _players.Count ? $" ({MaybeName(_players[s].Creature)})" : "";
                    _tracker.AddLog(round, $"{src}{who} → {enemyName}  {a}", false);
                }
                return;
            }
            int dslot = DealtSlot(pend.Dealer); // pet → its owner; dealer-less → owner or you
            if (dslot < 0) return;              // genuine enemy-on-enemy, not player damage
            _tracker.AddDealt(round, dslot, lost, src, icon);
            _tracker.AddLog(round, $"{src} → {enemyName}  {lost}", false);
        }
        catch { /* overlay must never break combat */ }
    }

    private static string MaybeName(Creature c)
    {
        try
        {
            if (c.IsPlayer)
                return _players.Count <= 1 ? "you" : (TextHelper.SafeGetText(() => c.Player!.Character.Title) ?? "you");
            return TextHelper.SafeGetText(() => c.Monster!.Title) ?? "?";
        }
        catch { return "?"; }
    }

    // Read and clear the active power/relic source (set by a patched hook just before it changed HP).
    private static bool ActiveFresh() => _activeSource.HasValue && _frame - _activeFrame <= 1;

    private static (string? Label, string? Icon) ConsumeActive()
    {
        if (ActiveFresh()) { var v = _activeSource!.Value; _activeSource = null; return (v.Label, v.Icon); }
        return (null, null);
    }

    private static int SlotOf(Player? player)
    {
        if (player == null) return -1;
        for (int i = 0; i < _players.Count; i++) if (ReferenceEquals(_players[i], player)) return i;
        return -1;
    }

    private static int ActiveSlot()
    {
        try { var rs = SafeRunState(); if (rs != null) { int s = SlotOf(LocalContext.GetMe(rs)); if (s >= 0) return s; } }
        catch { }
        return _players.Count > 0 ? 0 : -1;
    }

    // ===== Safe accessors =====

    // ===== Hide when a game menu / modal / overlay is on top =====
    private static Type? _tCapstone, _tModal, _tOverlay, _tMap;
    private static bool _blockersResolved;

    private static void ResolveBlockers()
    {
        if (_blockersResolved) return;
        _blockersResolved = true;
        try
        {
            Type[] types;
            try { types = typeof(CombatManager).Assembly.GetTypes(); }
            catch (ReflectionTypeLoadException ex) { types = ex.Types.Where(t => t != null).ToArray()!; }
            foreach (var t in types)
            {
                if (t == null) continue;
                switch (t.Name)
                {
                    case "NCapstoneContainer": _tCapstone = t; break; // deck view, settings, etc.
                    case "NModalContainer": _tModal = t; break;        // popups / dialogs
                    case "NOverlayStack": _tOverlay = t; break;        // overlay screens (rewards, card select)
                    case "NMapScreen": _tMap = t; break;               // the map (player has moved on)
                }
            }
        }
        catch { }
    }

    // A full menu/dialog (settings, deck, popup) — overlay should get out of the way.
    private static bool IsMenuOpen()
    {
        try
        {
            ResolveBlockers();
            return InstanceBool(_tCapstone, "InUse")
                || InstanceMemberNotNull(_tModal, "OpenModal", isMethod: false);
        }
        catch { return false; }
    }

    // Menu OR an overlay screen (rewards / card select). Used during combat.
    private static bool IsBlockingUiOpen()
    {
        try { return IsMenuOpen() || InstanceMemberNotNull(_tOverlay, "Peek", isMethod: true); }
        catch { return false; }
    }

    // The map is open → the player has left the post-combat moment.
    private static bool IsMapOpen()
    {
        try { ResolveBlockers(); return InstanceBool(_tMap, "IsOpen") || InstanceBool(_tMap, "Visible"); }
        catch { return false; }
    }

    private static object? GetInstance(Type? t)
        => t?.GetProperty("Instance", BindingFlags.Public | BindingFlags.Static)?.GetValue(null);

    private static bool InstanceBool(Type? t, string prop)
    {
        var i = GetInstance(t);
        return i != null && i.GetType().GetProperty(prop)?.GetValue(i) is bool b && b;
    }

    private static bool InstanceMemberNotNull(Type? t, string member, bool isMethod)
    {
        var i = GetInstance(t);
        if (i == null) return false;
        object? val = isMethod
            ? i.GetType().GetMethod(member, Type.EmptyTypes)?.Invoke(i, null)
            : i.GetType().GetProperty(member)?.GetValue(i);
        return val != null;
    }

    private static bool SafeIsInCombat() { try { return CombatManager.Instance?.IsInProgress == true; } catch { return false; } }
    private static CombatState? SafeCombatState() { try { return CombatManager.Instance?.DebugOnlyGetState(); } catch { return null; } }
    private static RunState? SafeRunState() { try { return RunManager.Instance.IsInProgress ? RunManager.Instance.DebugOnlyGetState() : null; } catch { return null; } }
    private static bool SafeIsRunInProgress() { try { return RunManager.Instance.IsInProgress; } catch { return false; } }

    private static void SafeTeardown()
    {
        try { UnsubscribeAll(); } catch { }
        try { if (_hookedCm != null) _hookedCm.CombatEnded -= OnGameCombatEnded; _hookedCm = null; } catch { }
        try { _bars?.Dispose(); } catch { }
        try { _detail?.Dispose(); } catch { }
        try { _tooltip?.Dispose(); } catch { }
        try { _meter?.Dispose(); } catch { }
        try { _post?.Dispose(); } catch { }
        try { _runPanel?.Dispose(); } catch { }
        _runPanel = null;
        _bars = null; _detail = null; _tooltip = null; _meter = null; _post = null;
    }
}
