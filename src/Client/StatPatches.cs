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

    internal static void Install(Harmony harmony)
    {
        var weapon = RequiredType("EFT.InventoryLogic.Weapon");
        var armor = RequiredType("EFT.InventoryLogic.ArmorComponent");
        PatchGetter(harmony, weapon, "RecoilDelta", nameof(Recoil));
        PatchGetter(harmony, weapon, "ErgonomicsTotal", nameof(Ergonomics));
        PatchGetter(harmony, weapon, "TotalShotgunDispersion", nameof(Precision));
        harmony.Patch(GameBridge.RequiredMethod(weapon, "GetTotalCenterOfImpact", 1),
            postfix: Hook(nameof(Precision)));
        foreach (var property in new[] { "SpeedPenalty", "MousePenalty", "WeaponErgonomicPenalty" })
            PatchGetter(harmony, armor, property, nameof(Mobility));
        var damage = GameBridge.RequiredMethod(armor, "ApplyDurabilityDamage", 2);
        if (damage.GetParameters()[0].ParameterType != typeof(float))
            throw new MissingMethodException("ArmorComponent.ApplyDurabilityDamage(float, ...)");
        harmony.Patch(damage, prefix: Hook(nameof(Durability)));
        var profiles = GameBridge.RequiredMethod(RequiredType("EFT.EftClientBackendSession"), "GetProfiles", 0);
        if (profiles.ReturnType != typeof(Task)) throw new MissingMethodException("GetProfiles must return Task");
        harmony.Patch(profiles, prefix: Hook(nameof(ProfilesPrefix)), postfix: Hook(nameof(ProfilesPostfix)));

        // Native inspection cards include the carrier's own template penalties.
        // Preserve the owner on the stack when reading its template so only that
        // item's contribution is scaled, alongside patched plate getters.
        var penalty = RequiredType("EFT.InventoryLogic.EquipmentPenaltyComponent");
        foreach (var type in new[] { penalty }.Concat(penalty.GetNestedTypes(BindingFlags.Public | BindingFlags.NonPublic)))
        foreach (var method in AccessTools.GetDeclaredMethods(type).Where(m => m.GetMethodBody() != null))
            harmony.Patch(method, transpiler: Hook(nameof(PenaltyDisplay)));
    }

    private static Type RequiredType(string name) => GameBridge.RuntimeType(name) ?? throw new TypeLoadException(name);
    private static HarmonyMethod Hook(string name) => new HarmonyMethod(typeof(StatPatches), name);
    private static void PatchGetter(Harmony harmony, Type type, string name, string hook) =>
        harmony.Patch(AccessTools.PropertyGetter(type, name) ?? throw new MissingMemberException(type.FullName, name),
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
    private static void ProfilesPostfix(object __instance, ref Task __result)
    {
        Session = __instance;
        __result = AfterProfiles(__result, __instance);
    }
    private static async Task AfterProfiles(Task original, object session)
    {
        await original;
        if (Plugin.Instance != null) await Plugin.Instance.SyncEffects(session);
    }

    private static float DisplayPenalty(object component, float value)
    {
        var amount = Amount(GameBridge.Get(component, "Item"), EnhancePath.Mobility, true);
        return amount > 0 && value < 0 ? EnhanceEffects.Reduce(value, amount) : value;
    }
    private static IEnumerable<CodeInstruction> PenaltyDisplay(IEnumerable<CodeInstruction> instructions)
    {
        var list = instructions.ToList();
        for (var i = 0; i < list.Count; i++)
        {
            var field = list[i];
            if (i + 1 < list.Count && field.opcode == OpCodes.Ldfld && field.operand is FieldInfo info
                && info.Name == "Template" && info.DeclaringType.FullName == "EFT.InventoryLogic.EquipmentPenaltyComponent"
                && list[i + 1].operand is MethodInfo getter &&
                (getter.Name == "get_SpeedPenaltyPercent" || getter.Name == "get_MousePenalty" || getter.Name == "get_WeaponErgonomicPenalty"))
            {
                var duplicate = new CodeInstruction(OpCodes.Dup);
                duplicate.MoveLabelsFrom(field);
                duplicate.MoveBlocksFrom(field);
                yield return duplicate;
                yield return field;
                yield return list[++i];
                yield return new CodeInstruction(OpCodes.Call, typeof(StatPatches).GetMethod(nameof(DisplayPenalty), BindingFlags.Static | BindingFlags.NonPublic));
            }
            else yield return field;
        }
    }
}
