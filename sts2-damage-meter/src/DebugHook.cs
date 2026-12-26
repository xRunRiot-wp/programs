using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using Godot;
using MegaCrit.Sts2.Core.Commands;
using MegaCrit.Sts2.Core.Context;
using MegaCrit.Sts2.Core.DevConsole;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Runs;

namespace STS2_DamageCharts;

// Headless test hook (no keyboard/mouse needed): drop a dc_cmd.txt next to the DLL, one command per
// line. The file is consumed; results go to dc_out.txt and the Godot log. Harmless when the file is absent.
//   newrun <CHAR> [CHAR..]  start a throwaway run (not saved); several characters = fake co-op on this machine
//   apply / buff / hit / hp set up and deal test damage as a given player (see each case)
//   truth [reset]          HP + block the enemies really lost, to compare with the meter
//   rows <mode> [run]      the meter's rows as text;  log = the damage log
//   con <console command>  run a dev-console command, e.g. con fight <ENCOUNTER>, con power POISON_POWER 12 1
//   endturn                end the local player's turn (lets Poison tick / Doom execute)
//   mode <MeterMode>       DamageDone | PerTurn | Taken | DoomPoison | Debuffs
//   seg run|fight          meter segment while in combat
//   hover <row>            force the meter tooltip for a row (-1 = real mouse)
//   detail on|off          full-screen breakdown
//   shot <png path>        save a screenshot of the game viewport
//   state                  dump tracker / meter / debuff state
//   ids <prefix>           list model ids (encounters, powers, characters) containing <prefix>
public static partial class DamageChartsMod
{
    private static DevConsole? _devConsole;
    private static long _truthHp;
    private static int _extraFrames; private static bool _extraHooked;
    private static bool _truthPause;
    private static readonly System.Collections.Generic.List<string> _truthLog = new();

    private static void PollDebugCommands()
    {
        string? dir = Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location);
        if (dir == null) return;
        string cmdPath = Path.Combine(dir, "dc_cmd.txt");
        if (!File.Exists(cmdPath)) return;
        // Never in co-op: dev-console commands would be sent to the other players.
        try { if (RunManager.Instance.IsInProgress && !RunManager.Instance.IsSingleplayerOrFakeMultiplayer) return; } catch { return; }
        string[] lines;
        try { lines = File.ReadAllLines(cmdPath); File.Delete(cmdPath); } catch { return; }
        var outp = new StringBuilder();
        foreach (var raw in lines)
        {
            string line = raw.Trim();
            if (line.Length == 0 || line.StartsWith("#")) continue;
            string res;
            try { res = RunDebugCommand(line); }
            catch (Exception ex) { res = $"ERROR {ex.GetType().Name}: {ex.Message}"; }
            outp.AppendLine($"> {line}\n{res}");
            GD.Print($"[STS2 Damage][test] {line} -> {res}");
        }
        try { File.AppendAllText(Path.Combine(dir, "dc_out.txt"), outp.ToString()); } catch { }
    }

    private static string RunDebugCommand(string line)
    {
        int sp = line.IndexOf(' ');
        string cmd = (sp < 0 ? line : line[..sp]).ToLowerInvariant();
        string arg = sp < 0 ? "" : line[(sp + 1)..].Trim();
        switch (cmd)
        {
            case "newrun":
            {
                // newrun SILENT [NECROBINDER ...]: throwaway unsaved run; several characters = local "fake co-op"
                // (all players on this machine), which is how per-player credit is tested without a second PC.
                var ids = arg.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (ids.Length == 0) return "newrun <CHARACTER> [CHARACTER...]";
                var unlock = MegaCrit.Sts2.Core.Saves.SaveManager.Instance.GenerateUnlockStateFromProgress();
                var players = new System.Collections.Generic.List<MegaCrit.Sts2.Core.Entities.Players.Player>();
                ulong net = 1;
                foreach (var id in ids)
                {
                    var ch = ModelDb.AllCharacters.First(c => c.Id.Entry.Equals(id, StringComparison.OrdinalIgnoreCase));
                    players.Add(MegaCrit.Sts2.Core.Entities.Players.Player.CreateForNewRun(ch, unlock, net++));
                }
                var acts = ActModel.GetDefaultList().Select(a => a.ToMutable()).ToList();
                var state = RunState.CreateForNewRun(players, acts, Array.Empty<ModifierModel>(), MegaCrit.Sts2.Core.Runs.GameMode.Standard, false, 0, "METERTEST");
                RunManager.Instance.SetUpNewSingleplayer(state, false, null);
                var start = typeof(NGame).GetMethod("StartRun", BindingFlags.Instance | BindingFlags.NonPublic)!;
                MegaCrit.Sts2.Core.Helpers.TaskHelper.RunSafely((System.Threading.Tasks.Task)start.Invoke(NGame.Instance, new object[] { state })!);
                return $"starting run with {players.Count} player(s)";
            }
            case "apply":
            {
                // apply <POWER_ID> <amount> <enemy index> <player index | -1>: power applied BY that player
                var a = arg.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                var pw = ModelDb.All.OfType<PowerModel>().First(x => x.Id.Entry.Equals(a[0], StringComparison.OrdinalIgnoreCase));
                var en = SafeCombatState()!.Enemies[int.Parse(a[2])];
                int pi = int.Parse(a[3]);
                MegaCrit.Sts2.Core.Helpers.TaskHelper.RunSafely(PowerCmd.Apply(new MegaCrit.Sts2.Core.GameActions.Multiplayer.BlockingPlayerChoiceContext(),
                    pw.ToMutable(), en, int.Parse(a[1]), pi < 0 ? null : _players[pi].Creature, null));
                return "applied";
            }
            case "buff":
            {
                // buff <POWER_ID> <amount> <player index>: a power ON that player (Accelerant, Haunt, ...)
                var a = arg.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                var pw = ModelDb.All.OfType<PowerModel>().First(x => x.Id.Entry.Equals(a[0], StringComparison.OrdinalIgnoreCase));
                var c = _players[int.Parse(a[2])].Creature;
                MegaCrit.Sts2.Core.Helpers.TaskHelper.RunSafely(PowerCmd.Apply(new MegaCrit.Sts2.Core.GameActions.Multiplayer.BlockingPlayerChoiceContext(),
                    pw.ToMutable(), c, int.Parse(a[1]), c, null));
                return "buffed";
            }
            case "hit":
            {
                // hit <amount> <enemy index> <player index>: a plain attack by that player
                var a = arg.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                MegaCrit.Sts2.Core.Helpers.TaskHelper.RunSafely(CreatureCmd.Damage(new MegaCrit.Sts2.Core.GameActions.Multiplayer.BlockingPlayerChoiceContext(),
                    SafeCombatState()!.Enemies[int.Parse(a[1])], int.Parse(a[0]), MegaCrit.Sts2.Core.ValueProps.ValueProp.Move, _players[int.Parse(a[2])].Creature, null, null));
                return "hit";
            }
            case "hp":
            {
                // hp <enemy index> <hp> [block]: set an enemy up before the damage starts (not counted as damage)
                var a = arg.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                var en = SafeCombatState()!.Enemies[int.Parse(a[0])];
                _truthPause = true;
                try
                {
                    en.SetMaxHpInternal(int.Parse(a[1])); en.SetCurrentHpInternal(int.Parse(a[1]));
                    if (a.Length > 2) en.GainBlockInternal(int.Parse(a[2]));
                }
                finally { _truthPause = false; }
                return $"{en.CurrentHp}/{en.MaxHp} block {en.Block}";
            }
            case "fps":
                Engine.MaxFps = int.Parse(arg);
                try { DisplayServer.WindowSetVsyncMode(DisplayServer.VSyncMode.Disabled); } catch { }
                return $"max fps {Engine.MaxFps}";
            case "highfps":
                // Make the frame counter run as fast as on a 300+ fps screen: highfps <extra frames per frame>
                _extraFrames = int.Parse(arg);
                if (!_extraHooked) { _extraHooked = true; ((SceneTree)Engine.GetMainLoop()).ProcessFrame += () => _frame += _extraFrames; }
                return $"+{_extraFrames} per frame";
            case "soul":
            {
                // soul <player index>: that player's Haunt goes off as if they had played a Soul
                var pl = _players[int.Parse(arg)];
                var card = SafeCombatState()!.CreateCard<MegaCrit.Sts2.Core.Models.Cards.Soul>(pl);
                var play = (MegaCrit.Sts2.Core.Entities.Cards.CardPlay)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(MegaCrit.Sts2.Core.Entities.Cards.CardPlay));
                typeof(MegaCrit.Sts2.Core.Entities.Cards.CardPlay).GetProperty("Card")!.SetValue(play, card);
                var haunt = pl.Creature.Powers.First(x => x.GetType().Name == "HauntPower");
                MegaCrit.Sts2.Core.Helpers.TaskHelper.RunSafely(haunt.AfterCardPlayed(new MegaCrit.Sts2.Core.GameActions.Multiplayer.BlockingPlayerChoiceContext(), play));
                return "soul";
            }
            case "truth":
            {
                // The game's own numbers, independent of the meter: HP every enemy lost + damage its block took.
                // "truth reset" starts watching the current fight.
                var cs = SafeCombatState();
                if (arg == "reset")
                {
                    _truthHp = 0; _truthLog.Clear();
                    foreach (var e in cs!.Enemies)
                    {
                        var en = e;
                        en.CurrentHpChanged += (o, n) => { if (!_truthPause && n < o) { _truthHp += o - n; _truthLog.Add($"r{SafeCombatState()?.RoundNumber}:{o}->{n}"); } };
                    }
                    return "watching " + cs.Enemies.Count;
                }
                long blocked = 0;
                try
                {
                    foreach (var h in MegaCrit.Sts2.Core.Combat.CombatManager.Instance.History.Entries)
                        if (h is MegaCrit.Sts2.Core.Combat.History.Entries.DamageReceivedEntry d && !d.Receiver.IsPlayer) blocked += d.Result.BlockedDamage;
                }
                catch { }
                return $"truth hp={_truthHp} blocked={blocked} fps={Engine.GetFramesPerSecond()} side={cs?.CurrentSide} round={cs?.RoundNumber} log=[{string.Join(" ", _truthLog)}]";
            }
            case "log":
                return string.Join("\n", _tracker.SourceSnapshot().Log.Select(l => $"r{l.Round} {l.Text}"));
            case "rows":
            {
                // What the meter would show right now, as text: rows <mode> [run]
                var a = arg.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                var md = Enum.Parse<MeterMode>(a[0], true);
                bool run = a.Length > 1 && a[1] == "run" && _run.HasData();
                var inp = new MeterInput { Snap = run ? (SafeIsInCombat() ? _run.RunWithLive(_tracker.SourceSnapshot()) : _run.RunSourceSnapshot()) : _tracker.SourceSnapshot(),
                                           Hud = SafeIsInCombat() ? _hud : null, InCombat = SafeIsInCombat(), RunSegment = run, Palette = Palette };
                var rows = MeterRows.Build(md, inp, out string strip);
                return $"[{MeterRows.ModeName(md)}] {strip}\n" + string.Join("\n", rows.Select(r => $"   {(r.Sub ? "   " : "")}{r.Name} | {r.Right} | bar={r.Value:0.##}"));
            }
            case "con":
            {
                _devConsole ??= new DevConsole(true);
                var r = _devConsole.ProcessCommand(arg);
                return $"{(r.success ? "ok" : "FAIL")}: {r.msg}";
            }
            case "endturn":
            {
                var rs = SafeRunState();
                var me = rs != null ? LocalContext.GetMe(rs) : null;
                if (me == null) return "no local player";
                foreach (var pl in rs!.Players) if (!pl.Creature.IsDead) PlayerCmd.EndTurn(pl, false);
                return "turn ended";
            }
            case "mode":
                if (_meter != null && Enum.TryParse<MeterMode>(arg, true, out var m)) { _meter.Mode = m; _meterMode = m; return $"mode {m}"; }
                return "no meter / bad mode";
            case "seg":
                if (_meter == null) return "no meter";
                _meter.RunSegmentChosen = arg.Equals("run", StringComparison.OrdinalIgnoreCase);
                return $"segment run={_meter.RunSegmentChosen}";
            case "hover":
                if (_meter == null) return "no meter";
                _meter.DebugHoverRow = int.TryParse(arg, out int hr) ? hr : -1;
                return $"hover row {_meter.DebugHoverRow}";
            case "detail":
                _detailVisible = arg != "off";
                _detail?.SetVisible(_detailVisible);
                return $"detail {_detailVisible}";
            case "shot":
            {
                var img = ((SceneTree)Engine.GetMainLoop()).Root.GetViewport().GetTexture().GetImage();
                var err = img.SavePng(arg);
                return $"shot {arg} {err} {img.GetWidth()}x{img.GetHeight()}";
            }
            case "ids":
            {
                var ids = ModelDb.All.Select(x => x.Id.Entry).Where(x => x.Contains(arg, StringComparison.OrdinalIgnoreCase)).Distinct().Take(60);
                return string.Join(" ", ids);
            }
            case "state":
            {
                var sb = new StringBuilder();
                var snap = _tracker.SourceSnapshot();
                sb.Append($"inCombat={SafeIsInCombat()} run={SafeIsRunInProgress()} runFights={(_run.HasData() ? _run.EncounterStats(_localSlot).Count : 0)} rounds={snap.Rounds}\n");
                for (int s = 0; s < snap.PerPlayer.Length; s++)
                {
                    var p = snap.PerPlayer[s];
                    sb.Append($"P{s} dealt={p.DealtTotal} taken={p.TakenTotal} poison={p.Dots.PoisonTotal}/{p.Dots.PoisonTicks}t/{p.Dots.PoisonKills}k doom={p.Dots.DoomTotal}/{p.Dots.DoomKills}k\n");
                    foreach (var e in p.Dealt) sb.Append($"   dealt  {e.Name}={e.Total} hits={e.Hits} max={e.MaxHit}\n");
                    foreach (var e in p.Taken) sb.Append($"   taken  {e.Name}={e.Total} hits={e.Hits}\n");
                }
                foreach (var en in _hud.Enemies)
                    sb.Append($"enemy {en.Name} {en.Hp}/{en.MaxHp} debuffs=[{string.Join(", ", en.Debuffs.Select(d => $"{d.Name} {d.Amount}"))}] poisonNext={en.PoisonNextTurn} doomed={en.Doomed}\n");
                sb.Append($"meter mode={_meter?.Mode} visible={_meter?.IsShown}");
                return sb.ToString();
            }
        }
        return "unknown command";
    }
}
