using System;
using System.Collections.Generic;
using Godot;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Entities.Powers;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Powers;

namespace STS2_DamageCharts;

// Which damage-over-time a dealt hit came from. Poison/Doom get their own dedicated section in every
// view (totals, share of damage, ticks, kills) on top of appearing as rows in the by-source list.
internal enum DotKind { None, Poison, Doom }

// Per-player Doom & Poison totals for one scope (a combat, or the whole run).
internal sealed class DotTotals
{
    public long PoisonTotal;
    public int PoisonTicks;
    public int PoisonMaxTick;
    public int PoisonKills;
    public long DoomTotal;   // HP removed by Doom kills (Doom executes; its "damage" is the HP it took)
    public int DoomKills;

    public long Total => PoisonTotal + DoomTotal;
    public bool HasData => PoisonTotal > 0 || DoomTotal > 0;

    public DotTotals Clone() => (DotTotals)MemberwiseClone();

    public void Add(DotTotals o)
    {
        PoisonTotal += o.PoisonTotal;
        PoisonTicks += o.PoisonTicks;
        PoisonMaxTick = Math.Max(PoisonMaxTick, o.PoisonMaxTick);
        PoisonKills += o.PoisonKills;
        DoomTotal += o.DoomTotal;
        DoomKills += o.DoomKills;
    }
}

// "Debuff value": damage a player's debuffs added or prevented, credited to whoever applied them
// (Joseph, 2026-09-27: "a more obvious way to check how much weaken/vuln/strength reduce someone has done").
//   Vulnerable   = extra damage enemies took  (hit × (1 − 1/multiplier))
//   Weak         = damage enemies didn't deal (hit × (1/multiplier − 1))
//   StrengthDown = damage prevented by negative Strength on the attacker (|Strength| per hit)
internal enum SupportKind { Vulnerable, Weak, StrengthDown }

internal static class Support
{
    public static readonly SupportKind[] All = { SupportKind.Vulnerable, SupportKind.Weak, SupportKind.StrengthDown };
    public static readonly Color VulnColor = new(1.00f, 0.55f, 0.30f);
    public static readonly Color WeakColor = new(0.55f, 0.75f, 1.00f);
    public static readonly Color StrColor = new(0.90f, 0.85f, 0.40f);

    public static Color ColorOf(SupportKind k) => k == SupportKind.Vulnerable ? VulnColor : k == SupportKind.Weak ? WeakColor : StrColor;
    public static string Name(SupportKind k) => k == SupportKind.Vulnerable ? "Vulnerable" : k == SupportKind.Weak ? "Weak" : "Strength down";
    public static string What(SupportKind k) => k == SupportKind.Vulnerable ? "extra damage dealt" : "damage prevented";
    public static string Sign(SupportKind k) => k == SupportKind.Vulnerable ? "+" : "−";

    public static double Total(Dictionary<SupportKind, double> d) { double t = 0; foreach (var v in d.Values) t += v; return t; }
    public static double Get(Dictionary<SupportKind, double> d, SupportKind k) => d.TryGetValue(k, out var v) ? v : 0;

    public static Dictionary<SupportKind, double> Sum(Dictionary<SupportKind, double> a, Dictionary<SupportKind, double> b)
    {
        var r = new Dictionary<SupportKind, double>(a);
        foreach (var kv in b) r[kv.Key] = Get(r, kv.Key) + kv.Value;
        return r;
    }
}

// One debuff currently on an enemy.
internal readonly struct DebuffInfo
{
    public readonly string Name;
    public readonly int Amount;
    public readonly string? Icon;
    public DebuffInfo(string name, int amount, string? icon) { Name = name; Amount = amount; Icon = icon; }
}

// Live state of one enemy: HP, every debuff on it, and what its Poison/Doom will do.
internal sealed class EnemyStatus
{
    public string Name = "";
    public int Hp, MaxHp;
    public List<DebuffInfo> Debuffs = new();
    public int Poison;          // poison stacks
    public int PoisonNextTurn;  // damage the poison will deal at its next tick (game's own calculation)
    public int Doom;            // doom stacks
    public bool PoisonKills;    // the next Poison tick(s) take all its HP
    public bool Doomed;         // dies to Doom at the end of its turn (its HP after the Poison tick <= Doom, like the game's own HP bar)
}

// Everything the HUD needs about Doom/Poison and enemy debuffs, rebuilt a few times per second.
internal sealed class DotHud
{
    public DotTotals Dots = new();
    public long DealtTotal;
    public List<EnemyStatus> Enemies = new();

    public int PoisonOnEnemies, PoisonNextTurn, DoomOnEnemies, DoomedCount, DebuffCount;
}

internal static class DotReader
{
    public static readonly Color PoisonColor = new(0.80f, 0.94f, 0.20f); // lime: distinct from the Silent's emerald
    public static readonly Color DoomColor = new(0.74f, 0.50f, 0.98f);

    private static string? _poisonIcon, _doomIcon;
    private static string _poisonName = "Poison", _doomName = "Doom";
    private static bool _iconsResolved;

    public static string? PoisonIcon { get { ResolveIcons(); return _poisonIcon; } }
    public static string? DoomIcon { get { ResolveIcons(); return _doomIcon; } }
    public static string PoisonName { get { ResolveIcons(); return _poisonName; } }
    public static string DoomName { get { ResolveIcons(); return _doomName; } }

    // The by-source lists key on the (localized) label, so the views recognize Poison/Doom rows by name.
    public static DotKind KindOf(string sourceName)
        => sourceName == PoisonName ? DotKind.Poison : sourceName == DoomName ? DotKind.Doom : DotKind.None;

    public static string? IconOf(DotKind k) => k == DotKind.Poison ? PoisonIcon : k == DotKind.Doom ? DoomIcon : null;

    public static Color ColorOf(DotKind k, Color fallback) => k == DotKind.Poison ? PoisonColor : k == DotKind.Doom ? DoomColor : fallback;

    private static void ResolveIcons()
    {
        if (_iconsResolved) return;
        try
        {
            var pp = ModelDb.Power<PoisonPower>();
            var dp = ModelDb.Power<DoomPower>();
            _iconsResolved = true;
            try { var p = pp.PackedIconPath; if (ResourceLoader.Exists(p)) _poisonIcon = p; } catch { }
            try { var p = dp.PackedIconPath; if (ResourceLoader.Exists(p)) _doomIcon = p; } catch { }
            _poisonName = TextHelper.SafeGetText(() => pp.Title) ?? _poisonName;
            _doomName = TextHelper.SafeGetText(() => dp.Title) ?? _doomName;
        }
        catch { /* ModelDb not ready yet — retry next call */ }
    }

    // Read-only snapshot of every living enemy's debuffs. Never mutates game state.
    public static void ReadEnemies(CombatState cs, DotHud hud)
    {
        hud.Enemies.Clear();
        hud.PoisonOnEnemies = hud.PoisonNextTurn = hud.DoomOnEnemies = hud.DoomedCount = hud.DebuffCount = 0;
        List<Creature> enemies;
        try { enemies = new List<Creature>(cs.Enemies); } catch { return; }
        foreach (var e in enemies)
        {
            try
            {
                if (e == null || !e.IsAlive) continue;
                var st = new EnemyStatus
                {
                    Name = TextHelper.SafeGetText(() => e.Monster!.Title) ?? "Enemy",
                    Hp = e.CurrentHp,
                    MaxHp = e.MaxHp,
                };
                foreach (var p in new List<PowerModel>(e.Powers))
                {
                    try
                    {
                        if (p.TypeForCurrentAmount != PowerType.Debuff) continue;
                        string name = TextHelper.SafeGetText(() => p.Title) ?? p.GetType().Name;
                        string? icon = null;
                        try { var ip = p.PackedIconPath; if (ResourceLoader.Exists(ip)) icon = ip; } catch { }
                        st.Debuffs.Add(new DebuffInfo(name, p.DisplayAmount, icon));
                        if (p is PoisonPower pp)
                        {
                            st.Poison = pp.Amount;
                            try { st.PoisonNextTurn = pp.CalculateTotalDamageNextTurn(); } catch { st.PoisonNextTurn = pp.Amount; }
                        }
                        else if (p is DoomPower)
                        {
                            st.Doom = p.Amount;
                        }
                    }
                    catch { }
                }
                st.PoisonNextTurn = Math.Min(st.PoisonNextTurn, st.Hp); // never more than it has left
                st.PoisonKills = st.Poison > 0 && st.PoisonNextTurn >= st.Hp;
                st.Doomed = st.Doom > 0 && !st.PoisonKills && st.Hp - st.PoisonNextTurn <= st.Doom;
                hud.Enemies.Add(st);
                hud.PoisonOnEnemies += st.Poison;
                hud.PoisonNextTurn += st.PoisonNextTurn;
                hud.DoomOnEnemies += st.Doom;
                if (st.Doomed) hud.DoomedCount++;
                hud.DebuffCount += st.Debuffs.Count;
            }
            catch { }
        }
    }

    // Whole percentages of a list that add up to exactly 100 (largest remainders get the leftover points).
    public static int[] Pcts(long[] parts)
    {
        var res = new int[parts.Length];
        long whole = 0;
        foreach (var p in parts) whole += Math.Max(0, p);
        if (whole <= 0) return res;
        var rem = new double[parts.Length];
        int left = 100;
        for (int i = 0; i < parts.Length; i++)
        {
            double x = 100.0 * Math.Max(0, parts[i]) / whole;
            res[i] = (int)Math.Floor(x); rem[i] = x - res[i]; left -= res[i];
        }
        while (left-- > 0)
        {
            int best = -1;
            for (int i = 0; i < rem.Length; i++) if (parts[i] > 0 && (best < 0 || rem[i] > rem[best] + 1e-12)) best = i;
            if (best < 0) break;
            res[best]++; rem[best] = -1;
        }
        return res;
    }

    public static int Pct(long part, long whole) => whole > 0 ? (int)Math.Round(100.0 * part / whole) : 0;
}
