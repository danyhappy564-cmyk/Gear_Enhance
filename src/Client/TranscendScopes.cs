using System;
using System.Collections.Generic;
using HarmonyLib;

namespace GearEnhance;

// The game compiles ArmorClass, BluntThroughput and the durability reads of the price code into their callers
// (the shot, hit and price code), and its methods carry no IL to rewrite. So the value those callers read is
// changed for the length of the call instead: a prefix sets the template / durability the call will read, a
// finalizer puts the original back. Everything runs on the game thread inside one call; the template is shared
// by items of the same kind, but no other item reads it until the finalizer has restored it.
internal static partial class TranscendPatches
{
    private sealed class Restore
    {
        private readonly List<(object Target, string Name, object Value)> saved = new List<(object, string, object)>(4);
        internal void Set(object target, string name, object original, object value)
        {
            if (Equals(original, value) || !GameBridge.Set(target, name, value)) return;
            saved.Add((target, name, original));
        }
        internal void Undo()
        {
            for (var i = saved.Count - 1; i >= 0; i--) GameBridge.Set(saved[i].Target, saved[i].Name, saved[i].Value);
            saved.Clear();
        }
    }

    // First member of these names the template has, real class first (an interface wrapper shows none).
    private static (object Target, string Name, object Value) TemplateMember(object component, params string[] names)
    {
        var template = GameBridge.Real(GameBridge.Get(component, "Template"));
        if (template == null) return (null, null, null);
        foreach (var name in names)
        {
            var value = GameBridge.Get(template, name);
            if (value != null) return (template, name, value);
        }
        return (null, null, null);
    }

    internal static void InstallScopes(Harmony harmony, Action<string, Action> attempt)
    {
        var armor = GameBridge.RuntimeType("EFT.InventoryLogic.ArmorComponent") ?? throw new TypeLoadException("ArmorComponent");
        attempt("방어등급·둔탁상 / armor class · blunt damage", () =>
        {
            ModuleHooks.Patch(GameBridge.RequiredMethod(armor, "ApplyDamage", 7), prefix: new HarmonyMethod(typeof(TranscendPatches), nameof(HitPrefix)) { priority = Priority.First }, finalizer: Hook(nameof(ScopeEnd)));
            ModuleHooks.Patch(GameBridge.RequiredMethod(armor, "SetPenetrationStatus", 1), prefix: Hook(nameof(ClassPrefix)), finalizer: Hook(nameof(ScopeEnd)));
        });
        attempt("상인 판매가 / trader price", () =>
        {
            var price = GameBridge.RuntimeType("EFT.Trading.PriceCalculator") ?? throw new TypeLoadException("PriceCalculator");
            ModuleHooks.Patch(GameBridge.RequiredMethod(price, "CalculateBasePriceForSingleItem", 3), prefix: Hook(nameof(PricePrefix)), finalizer: Hook(nameof(ScopeEnd)));
            ModuleHooks.Patch(GameBridge.RequiredMethod(price, "CalculateBuyoutBasePriceForSingleItem", 4), prefix: Hook(nameof(PricePrefix)), finalizer: Hook(nameof(ScopeEnd)));
        });
    }

    private static void ClassScope(object component, Restore restore)
    {
        if (!Registry.HasTranscend) return;
        var (template, name, value) = TemplateMember(component, "ArmorClass", "armorClass");
        if (template == null || !(value is int original)) return;
        restore.Set(template, name, original, ReadArmorClass(component, original));
    }

    // ApplyDamage and SetPenetrationStatus may run inside one another: only the outer one changes the values.
    [ThreadStatic] private static int scopes;

    private static void ClassPrefix(object __instance, out Restore __state)
    {
        __state = null;
        if (scopes > 0) return;
        try { var restore = new Restore(); ClassScope(__instance, restore); scopes++; __state = restore; }
        catch (Exception ex) { ScopeFailed("방어등급", ex); }
    }

    private static void HitPrefix(object __instance, out Restore __state)
    {
        __state = null;
        if (scopes > 0) return;
        try
        {
            var restore = new Restore();
            ClassScope(__instance, restore);
            var (template, name, value) = TemplateMember(__instance, "BluntThroughput");
            if (template != null && value is float blunt) restore.Set(template, name, blunt, Blunt(__instance, blunt));
            scopes++;
            __state = restore;
        }
        catch (Exception ex) { ScopeFailed("둔탁상", ex); }
    }

    // Price of one item: its repairable part is read with the granted max durability left out.
    private static void PricePrefix(object __0, out Restore __state)
    {
        __state = null;
        if (scopes > 0 || !Registry.HasGrants) return;
        try
        {
            var item = GameBridge.Real(__0);
            object repairable = null;
            foreach (var component in GameBridge.Items(GameBridge.Get(item, "Components")))
                if (GameBridge.Is(component, typeof(EFT.InventoryLogic.RepairableComponent))) { repairable = GameBridge.Real(component); break; }
            if (repairable == null || !(GameBridge.Get(repairable, "MaxDurability") is float max) || !(GameBridge.Get(repairable, "Durability") is float durability)) return;
            var restore = new Restore();
            restore.Set(repairable, "Durability", durability, PlainDurability(repairable, durability));
            restore.Set(repairable, "MaxDurability", max, PlainMax(repairable, max));
            scopes++;
            __state = restore;
        }
        catch (Exception ex) { ScopeFailed("상인 판매가", ex); }
    }

    private static Exception ScopeEnd(Exception __exception, Restore __state)
    {
        if (__state != null) { scopes--; __state.Undo(); }
        return __exception;
    }

    private static readonly HashSet<string> scopeReported = new HashSet<string>();
    private static void ScopeFailed(string what, Exception ex)
    {
        if (scopeReported.Add(what)) Plugin.LogError($"Gear Enhance: 초월 {what} 적용 실패(게임 계산은 원래대로) / transcend {what} failed: " + ex.GetBaseException().Message);
    }
}
