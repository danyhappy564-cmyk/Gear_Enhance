using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Threading.Tasks;
using HarmonyLib;

namespace GearEnhance;

internal static class StatPatches
{
    internal static readonly EffectRegistry Registry = new EffectRegistry();
    // 1.4.0 status panel: true while it reads the game's own values (every hook returns at once).
    [ThreadStatic] internal static bool Raw;

    internal static List<string> Install(Harmony harmony)
    {
        var failed = new List<string>();
        void Try(string what, Action install)
        {
            try { install(); }
            catch (Exception ex) { failed.Add(what + ": " + ex.GetBaseException().Message); }
        }
        var weapon = RequiredType("EFT.InventoryLogic.Weapon");
        var armor = RequiredType("EFT.InventoryLogic.ArmorComponent");
        Try("반동 / recoil", () => PatchGetter(harmony, weapon, "RecoilDelta", nameof(Recoil)));
        Try("인체공학 / ergonomics", () => PatchGetter(harmony, weapon, "ErgonomicsTotal", nameof(Ergonomics)));
        Try("산탄 확산 / shotgun spread", () => PatchGetter(harmony, weapon, "TotalShotgunDispersion", nameof(Precision)));
        Try("정밀도 / precision", () => ModuleHooks.Patch(GameBridge.RequiredMethod(weapon, "GetTotalCenterOfImpact", 1),
            postfix: Hook(nameof(Precision))));
        // The game folds these getters into the penalty sums it builds (EquipmentPenaltyComponent's lambdas,
        // one per armor piece), so those sums are patched as well; the getters still serve the other readers.
        foreach (var property in new[] { "SpeedPenalty", "MousePenalty", "WeaponErgonomicPenalty" })
            Try("이동 불이익 / mobility " + property, () => PatchGetter(harmony, armor, property, nameof(Mobility)));
        Try("이동 불이익 합계 / mobility sums", () => PatchPenaltySums(harmony));
        Try("내구도 / durability", () =>
        {
            var damage = GameBridge.RequiredMethod(armor, "ApplyDurabilityDamage", 2);
            if (damage.GetParameters()[0].ParameterType != typeof(float))
                throw new MissingMethodException("ArmorComponent.ApplyDurabilityDamage(float, ...)");
            ModuleHooks.Patch(damage, prefix: Hook(nameof(Durability)));
        });
        Try("프로필 동기화 / profile sync", () =>
        {
            var profiles = GameBridge.RequiredMethod(RequiredType("EFT.EftClientBackendSession"), "GetProfiles", 1);
            ModuleHooks.Patch(profiles, prefix: Hook(nameof(ProfilesPrefix)), postfix: Hook(nameof(ProfilesPostfix)));
        });
        return failed;
    }

    // EquipmentPenaltyComponent+<>c.<.ctor>b__1_N(CompositeArmorComponent) return one armor piece's penalty;
    // the ones that read SpeedPenalty / MousePenalty / WeaponErgonomicPenalty get the mobility scaling.
    // Each shares its native body with a twin lambda that reads the same property, so the twin is scaled too (same value).
    private static void PatchPenaltySums(Harmony harmony)
    {
        var penalty = RequiredType("EFT.InventoryLogic.EquipmentPenaltyComponent");
        var lambdas = penalty.GetNestedTypes(BindingFlags.Public | BindingFlags.NonPublic)
            .SelectMany(t => t.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly))
            .Where(m => m.ReturnType == typeof(float) && m.GetParameters().Length == 1
                && m.GetParameters()[0].ParameterType.Name == "CompositeArmorComponent")
            .ToList();
        var hooked = 0;
        foreach (var method in lambdas.Where(m => PenaltyReader(m)))
        {
            ModuleHooks.Patch(method, postfix: Hook(nameof(MobilitySum)));
            hooked++;
        }
        if (hooked == 0) throw new MissingMethodException("EquipmentPenaltyComponent penalty lambdas");
    }

    // The interop marks which getters a native method body folded in (InlinedInto on the getter names the lambda).
    private static bool PenaltyReader(MethodInfo lambda)
    {
        var armor = RequiredType("EFT.InventoryLogic.ArmorComponent");
        foreach (var property in new[] { "SpeedPenalty", "MousePenalty", "WeaponErgonomicPenalty" })
        {
            var getter = AccessTools.PropertyGetter(armor, property);
            if (getter == null) continue;
            foreach (var data in getter.GetCustomAttributesData().Where(a => a.AttributeType.Name == "InlinedIntoAttribute"))
                if (data.ConstructorArguments.Count > 0 && data.ConstructorArguments[0].Value is IEnumerable<CustomAttributeTypedArgument> names
                    && names.Any(n => (n.Value as string)?.Contains("." + lambda.Name + "(") == true))
                    return true;
        }
        return false;
    }

    private static void MobilitySum(object __0, ref float __result)
    {
        if (Raw || __result == 0) return;
        var armor = __0 is Il2CppInterop.Runtime.InteropTypes.Il2CppObjectBase native
            ? native.TryCast<EFT.InventoryLogic.ArmorComponent>() : null;
        if (armor == null) return;
        Mobility(armor, ref __result);
    }

    private static Type RequiredType(string name) => GameBridge.RuntimeType(name) ?? throw new TypeLoadException(name);
    private static HarmonyMethod Hook(string name) => new HarmonyMethod(typeof(StatPatches), name);
    private static void PatchGetter(Harmony harmony, Type type, string name, string hook) =>
        ModuleHooks.Patch(AccessTools.PropertyGetter(type, name) ?? throw new MissingMemberException(type.FullName, name),
            postfix: Hook(hook));

    // Armor parts registered to an enhanced armor (plates, soft inserts, visors inserted
    // when it was enhanced or registered later) get its effect while in its slots.
    // Parts are never enhanced alone since 1.2.0 and the server leaves their older
    // records out, so in practice the armor's level is the one used.
    internal static double Amount(object item, EnhancePath path, bool inherit = false)
    {
        // The root of EFT's inventory can point to itself. All parent walks have
        // a hard bound; never recurse through the inventory graph.
        var best = 0.0;
        string origin = null;
        for (var depth = 0; item != null && depth < (inherit ? 64 : 1); depth++)
        {
            var id = CloneLinks.EffectId(item);
            if (id == null) break;
            origin ??= id;
            if (Registry.Find(id, path) != null && (depth == 0 || Registry.Registered(id, origin)))
                best = Math.Max(best, Registry.Amount(id, path));
            if (!inherit) break;
            var parent = GameBridge.SlotParent(item);
            if (Spt50.Il2.Same(item, parent)) break;
            item = parent;
        }
        return best;
    }

    // Id whose badge an armor part shows: its own, or the armor it is registered to and
    // inserted into when that one is enhanced further. Loose items in a pocket never inherit.
    internal static string BadgeOwner(object item, string id)
    {
        var owner = id;
        if (!GameBridge.Eligible(item) || GameBridge.IsWeapon(item)) return owner;
        var parent = GameBridge.SlotParent(item);
        for (var depth = 0; parent != null && !Spt50.Il2.Same(parent, item) && depth < 64; depth++)
        {
            var parentId = GameBridge.Get(parent, "Id")?.ToString();
            if (parentId == null) break;
            if (!GameBridge.IsWeapon(parent) && Registry.Registered(parentId, id) && ArmorLevel(parentId) > ArmorLevel(owner)) owner = parentId;
            item = parent;
            parent = GameBridge.SlotParent(item);
        }
        return owner;
    }
    // 1.4.2: the Mobility track of armor with no gear penalty (StatSheet.NoPenalty) cuts blunt damage
    // instead (TranscendPatches.Blunt). Plates registered to it share it, like the penalty relief.
    internal static double BluntRelief(object item)
    {
        var best = 0.0;
        string origin = null;
        for (var depth = 0; item != null && depth < 64; depth++)
        {
            var id = CloneLinks.EffectId(item);
            if (id == null) break;
            origin ??= id;
            if (Registry.Find(id, EnhancePath.Mobility) != null && (depth == 0 || Registry.Registered(id, origin)) && PenaltyFree(item))
                best = Math.Max(best, Registry.Amount(id, EnhancePath.Mobility));
            var parent = GameBridge.SlotParent(item);
            if (Spt50.Il2.Same(item, parent)) break;
            item = parent;
        }
        return best;
    }

    // Read at most once a second per armor: one shotgun blast is many hits.
    private static readonly Dictionary<object, (int At, bool Free)> penaltyFree = new Dictionary<object, (int, bool)>(NativeKey.Instance);
    internal static bool PenaltyFree(object armor)
    {
        var now = Environment.TickCount;
        if (penaltyFree.TryGetValue(armor, out var known) && unchecked(now - known.At) < 1000) return known.Free;
        if (penaltyFree.Count >= 256) penaltyFree.Clear();
        var free = StatSheet.NoPenalty(ArmorStatus.Read(armor));
        penaltyFree[armor] = (now, free);
        return free;
    }

    private static int ArmorLevel(string id) => (Registry.Find(id, EnhancePath.ArmorDurability)?.Level ?? 0)
        + (Registry.Find(id, EnhancePath.Mobility)?.Level ?? 0);

    private static void Recoil(object __instance, ref float __result)
    {
        if (Raw) return;
        var amount = Amount(__instance, EnhancePath.Recoil);
        if (amount > 0) __result = EnhanceEffects.RecoilDelta(__result, amount);
    }
    private static void Ergonomics(object __instance, ref float __result)
    {
        if (Raw) return;
        var amount = Amount(__instance, EnhancePath.Ergonomics);
        if (amount > 0) __result = EnhanceEffects.Ergonomics(__result, amount);
    }
    private static void Precision(object __instance, ref float __result)
    {
        if (Raw) return;
        var amount = Amount(__instance, EnhancePath.Precision);
        if (amount > 0) __result = EnhanceEffects.Reduce(__result, amount);
    }
    private static void Mobility(object __instance, ref float __result)
    {
        if (Raw) return;
        var amount = Amount(GameBridge.Get(__instance, "Item"), EnhancePath.Mobility, true);
        if (amount > 0 && __result < 0) __result = EnhanceEffects.Reduce(__result, amount);
    }
    private static void Durability(object __instance, ref float __0)
    {
        var amount = Amount(GameBridge.Get(__instance, "Item"), EnhancePath.ArmorDurability, true);
        if (amount > 0 && __0 > 0) __0 = EnhanceEffects.Reduce(__0, amount);
    }
    // Last loaded backend session, for the background sync of mail-returned gear.
    internal static object Session;
    private static void ProfilesPrefix() { Registry.Clear(); ItemMarkers.Clear(); }
    // The game's profile task is a native one: it cannot be wrapped, so it is watched and the sync runs after it.
    private static void ProfilesPostfix(object __instance, Il2CppSystem.Threading.Tasks.Task __result)
    {
        Session = __instance;
        _ = AfterProfiles(__result, __instance);
    }
    private static async Task AfterProfiles(Il2CppSystem.Threading.Tasks.Task original, object session)
    {
        try
        {
            for (var waited = 0; original != null && !original.IsCompleted && waited < 600; waited++) await Task.Delay(100);
            if (Plugin.Instance != null) await Plugin.Instance.SyncEffects(session);
        }
        catch (Exception ex) { Plugin.LogInfo("프로필 뒤 강화 효과 동기화 실패: " + ex.GetBaseException().Message); }
    }
}
