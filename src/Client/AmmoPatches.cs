using System;
using System.Collections.Generic;
using System.Reflection;
using EFT;
using EFT.InventoryLogic;
using HarmonyLib;

namespace GearEnhance;

// Mythic guns take away part of their round's bad values (accuracy, recoil, burn, heat, misfire, feed failure).
// The game compiles the ammo getters into the shot code and its methods carry no IL to rewrite, so the round's
// template is changed for the length of the verified shot / malfunction call of the player's own mythic gun and
// put back by the finalizer. The template is shared by rounds of the same kind; nothing else reads it in between
// (same thread, inside the call). AmmoFactor is a real getter here and is scaled by a postfix in the same scope.
internal static class AmmoPatches
{
    private static EffectRegistry Registry => StatPatches.Registry;
    private static readonly string[] Names = { "ammoAccr", "ammoRec", "DurabilityBurnModificator", "HeatFactor",
        "MisfireChance", "MalfMisfireChance", "MalfFeedChance", "AmmoFactor" };
    private static bool enabled, reported, hasAny;
    private static int snapshotVersion = -1;
    // The registry deliberately exposes single-id reads only. Inspect its snapshot only
    // when Version changes; no registry edit or scan is needed on a shot/frame.
    private static readonly FieldInfo mythic = typeof(EffectRegistry).GetField("mythic", BindingFlags.Instance | BindingFlags.NonPublic);

    internal static void Install(Harmony harmony)
    {
        enabled = false;
        if (mythic == null) throw new MissingFieldException("EffectRegistry.mythic");
        var controller = typeof(Player.FirearmController);
        ModuleHooks.Patch(AccessTools.Method(controller, nameof(Player.FirearmController.Shot)) ?? throw new MissingMethodException("FirearmController.Shot"),
            prefix: Hook(nameof(BeginWeaponShot)), finalizer: Hook(nameof(EndShot)));
        ModuleHooks.Patch(AccessTools.Method(controller, nameof(Player.FirearmController.LauncherShot)) ?? throw new MissingMethodException("FirearmController.LauncherShot"),
            prefix: Hook(nameof(BeginShot)), finalizer: Hook(nameof(EndShot)));
        ModuleHooks.Patch(AccessTools.Method(controller, nameof(Player.FirearmController.GetTotalMalfunctionChance)) ?? throw new MissingMethodException("FirearmController.GetTotalMalfunctionChance"),
            prefix: Hook(nameof(BeginMalfunction)), finalizer: Hook(nameof(EndShot)));
        ModuleHooks.Patch(AccessTools.Method(controller, nameof(Player.FirearmController.GetSpecificMalfunctionVariants)) ?? throw new MissingMethodException("FirearmController.GetSpecificMalfunctionVariants"),
            prefix: Hook(nameof(BeginShot)), finalizer: Hook(nameof(EndShot)));
        ModuleHooks.Patch(AccessTools.PropertyGetter(typeof(AmmoTemplate), nameof(AmmoTemplate.AmmoFactor)) ?? throw new MissingMethodException("AmmoTemplate.AmmoFactor"),
            postfix: Hook(nameof(TemplateFactor)));
        enabled = true;
        Plugin.LogInfo("신화 탄 불이익 감소 연결 / mythic ammo penalties: 사격·고장 계산 동안 탄 값 조정 (shot / malfunction scope)");
    }

    private static HarmonyMethod Hook(string name) => new HarmonyMethod(typeof(AmmoPatches), name);

    private static bool Active()
    {
        if (!enabled || StatPatches.Raw || !Registry.HasMythic) return false;
        if (snapshotVersion != Registry.Version)
        {
            var version = Registry.Version;
            var records = (Dictionary<string, (int Level, string[] Zones)>)mythic.GetValue(Registry);
            hasAny = false;
            foreach (var entry in records)
            {
                if (entry.Value.Level < 1) continue;
                var track = Registry.Find(entry.Key);
                if (track == null || track.Path != EnhancePath.Recoil && track.Path != EnhancePath.Ergonomics && track.Path != EnhancePath.Precision) continue;
                hasAny = true; break;
            }
            snapshotVersion = version;
        }
        return hasAny;
    }

    private sealed class WeaponInfo { internal int Version = -1, Level; }
    private static readonly NativeTable<WeaponInfo> weapons = new NativeTable<WeaponInfo>();
    private static readonly Func<object, WeaponInfo> newWeapon = _ => new WeaponInfo();

    // The player's own gun's mythic level, 0 for anything else (a bot's looted gun, stash ammo).
    private static int Stage(object weapon)
    {
        if (weapon == null || !MythicPatches.Main(out var profile, out var equipment) || equipment == null || profile != Registry.ProfileId) return 0;
        var heldBy = GameBridge.Get(weapon, "Owner");
        if (heldBy == null || !Spt50.Il2.Same(GameBridge.Get(heldBy, "RootItem"), equipment)) return 0;
        var info = weapons.GetValue(weapon, newWeapon);
        if (info.Version != Registry.Version)
        {
            var id = CloneLinks.EffectId(weapon, out var settled);
            info.Level = id == null ? -1 : Registry.MythicLevel(id);
            if (settled) info.Version = Registry.Version;
        }
        return Math.Max(0, info.Level);
    }

    // The round being fired by the player's mythic gun: its template, the share taken off, and what to put back.
    [ThreadStatic] private static object shotTemplate;
    [ThreadStatic] private static float shotShare;
    private sealed class ShotState
    {
        internal object Template;
        internal readonly List<(string Name, object Value)> Saved = new List<(string, object)>(8);
    }

    private static void BeginShot(object __instance, object ammo, out ShotState __state) => __state = BeginScope(__instance, ammo, null);
    private static void BeginWeaponShot(object __instance, object weapon, object ammo, out ShotState __state) => __state = BeginScope(__instance, ammo, weapon);
    private static void BeginMalfunction(object __instance, object ammoToFire, out ShotState __state) => __state = BeginScope(__instance, ammoToFire, null);

    private static ShotState BeginScope(object controller, object ammo, object firingWeapon)
    {
        // A malfunction check inside a shot already sees the changed template: change it once.
        if (shotTemplate != null) return null;
        try
        {
            if (!Active() || ammo == null) return null;
            var hands = (controller as Il2CppInterop.Runtime.InteropTypes.Il2CppObjectBase)?.TryCast<Player.FirearmController>();
            var player = GameBridge.Get(hands, "_player");
            if (player == null || !MythicPatches.Main(out var profile, out _) || GameBridge.Get(player, "ProfileId")?.ToString() != profile) return null;
            var weapon = firingWeapon ?? hands.Item;
            var stage = Stage(weapon);
            if (stage <= 0) return null;
            var share = (float)(MythicEffects.AmmoPenaltyCut(stage) / 100);
            var template = GameBridge.Real(GameBridge.Get(ammo, "Template"));
            if (share <= 0 || template == null) return null;
            var state = new ShotState { Template = template };
            for (var kind = 0; kind < 7; kind++)
            {
                var value = GameBridge.Get(template, Names[kind]);
                object changed = value is int whole ? NeutralInt(whole, kind, share) : value is float part ? NeutralFloat(part, kind, share) : value;
                if (value == null || Equals(value, changed) || !GameBridge.Set(template, Names[kind], changed)) continue;
                state.Saved.Add((Names[kind], value));
            }
            shotTemplate = template; shotShare = share;
            return state;
        }
        catch (Exception ex) { Fail(ex); return null; }
    }

    private static Exception EndShot(Exception __exception, ShotState __state)
    {
        if (__state == null) return __exception;
        try { foreach (var (name, value) in __state.Saved) GameBridge.Set(__state.Template, name, value); }
        catch (Exception ex) { Fail(ex); }
        shotTemplate = null; shotShare = 0;
        return __exception;
    }

    private static void TemplateFactor(object __instance, ref float __result)
    {
        if (shotTemplate != null && Spt50.Il2.Same(__instance, shotTemplate)) __result = NeutralFloat(__result, 7, shotShare);
    }

    private static void Fail(Exception ex)
    {
        enabled = false;
        if (reported) return;
        reported = true;
        try { Plugin.LogError("신화 탄 불이익 감소 중단(나머지 기능은 정상) / mythic ammo penalties disabled: " + ex.GetBaseException().Message); }
        catch (Exception) { }
    }

    // Share of each bad value taken away: 20 % a mythic level, all of it at V (user 2026-10-26).
    internal static int NeutralInt(int value, int kind, float share) => kind == 0 && value < 0 || kind == 1 && value > 0
        ? (int)Math.Round(value * (1 - share), MidpointRounding.AwayFromZero) : value;
    // Multipliers (burn, heat, AmmoFactor) are bad above 1; chances are bad above 0.
    internal static float NeutralFloat(float value, int kind, float share) => kind == 2 || kind == 3 || kind == 7
        ? value > 1 ? 1 + (value - 1) * (1 - share) : value : value > 0 ? value * (1 - share) : value;
}
