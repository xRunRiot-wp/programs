// Unified Save Path, fixed (Joseph, 2026-12-20: "send adam the mod where his main game progress is used even
// with mods" / "fix it both and send it to adam").
// The original mod (JiesiLuo, 1.0.0) broke when the game (v0.115) gave UserDataPathProvider.GetProfileDir a
// second overload: Harmony threw "Ambiguous match" and the mod only half-loaded. This version patches each
// method by its exact signature, one at a time, so a future game change can't knock the others out.
// What it does: the game puts modded saves under "<account>/modded/profileN"; this makes modded play use the
// normal "<account>/profileN" folder instead, so progress is shared with vanilla play.
using System;
using System.Reflection;
using HarmonyLib;
using MegaCrit.Sts2.Core.Modding;
using MegaCrit.Sts2.Core.Saves;

namespace UnifiedSavePath;

[ModInitializer("Initialize")]
public static class UnifiedSavePathMod
{
    const string Tag = "[Unified Save Path]";

    public static void Initialize()
    {
        var harmony = new Harmony("mod.unifiedsavepath.sts2");
        var t = typeof(UserDataPathProvider);
        int ok = 0;

        // GetAccountDir(bool? forceModState) builds the "modded" part of every save path: always ""
        ok += Patch(harmony, AccessTools.DeclaredMethod(t, "GetAccountDir", new[] { typeof(bool?) }),
                    nameof(AccountDirPrefix));
        // both GetProfileDir overloads (old builds only had the first one)
        ok += Patch(harmony, AccessTools.DeclaredMethod(t, "GetProfileDir", new[] { typeof(int) }),
                    nameof(ProfileDirPrefix));
        ok += Patch(harmony, AccessTools.DeclaredMethod(t, "GetProfileDir", new[] { typeof(int), typeof(bool?) }),
                    nameof(ProfileDirPrefix2));
        // IsRunningModded is what the original switched off; keep doing that for anything else that reads it
        ok += Patch(harmony, AccessTools.DeclaredPropertyGetter(t, "IsRunningModded"), nameof(IsModdedPrefix));
        try { UserDataPathProvider.IsRunningModded = false; } catch { }

        Say($"{Tag} initialized: {ok} patch(es) applied, saves use the normal profile folders");
    }

    // 12-20: Console.WriteLine never reaches the game's godot.log, so nobody could see whether it loaded.
    // The game's own logger writes there; Console stays for the offline test (no game running).
    static void Say(string s)
    {
        Console.WriteLine(s);
        // only inside the game: outside it the logger's static setup crashes the process (offline test)
        string exe = System.IO.Path.GetFileNameWithoutExtension(Environment.ProcessPath ?? "");
        if (exe.StartsWith("SlayTheSpire2", StringComparison.OrdinalIgnoreCase))
            try { MegaCrit.Sts2.Core.Logging.Log.Info(s); } catch { }
    }

    static int Patch(Harmony h, MethodBase? target, string prefix)
    {
        if (target == null) { Say($"{Tag} skipped {prefix}: method not in this game version"); return 0; }
        try
        {
            h.Patch(target, prefix: new HarmonyMethod(typeof(UnifiedSavePathMod).GetMethod(prefix,
                BindingFlags.Static | BindingFlags.NonPublic)));
            return 1;
        }
        catch (Exception e) { Say($"{Tag} couldn't patch {target.Name}: {e.Message}"); return 0; }
    }

    static bool AccountDirPrefix(ref string __result) { __result = ""; return false; }
    static bool ProfileDirPrefix(int profileId, ref string __result) { __result = $"profile{profileId}"; return false; }
    static bool ProfileDirPrefix2(int profileId, ref string __result) { __result = $"profile{profileId}"; return false; }
    static bool IsModdedPrefix(ref bool __result) { __result = false; return false; }
}
