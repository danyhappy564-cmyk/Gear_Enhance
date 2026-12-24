using System;
using EFT.InventoryLogic;
using Il2CppInterop.Runtime;
using Il2CppInterop.Runtime.InteropTypes;

namespace GearEnhance;

// Inspection values follow the real ones: when the inspection window opens on a transcended weapon, its own
// `Recoil back` and fire rate attributes are wrapped once; the wrappers read the records when shown.
// A game delegate over a managed lambda is never freed, together with everything the lambda holds. So only the
// weapons that need it are wrapped, and the lambdas hold no game object: the weapon's effect id, and the attribute
// through a weak handle. The game's own value function stays first in the attribute's delegate list and is read there.
internal static partial class TranscendPatches
{
    private static void InspectionOpened(ItemContext itemContext)
    {
        try
        {
            if (!Registry.HasTranscend || itemContext?.Item is not { } item || !GameBridge.IsWeapon(item)) return;
            var info = Weapon(item);
            if (info == null) return;
            foreach (var entry in GameBridge.Items(GameBridge.Get(item, "Attributes")))
            {
                var attribute = (entry as Il2CppObjectBase)?.TryCast<ItemAttribute>();
                var id = attribute?.Id?.ToString();
                if (id == "RecoilBack") WrapRecoilBack(CloneLinks.EffectId(item), attribute);
                else if (id == "FireRate") WrapFireRate(CloneLinks.EffectId(item), info.Automatic, attribute);
            }
        }
        catch (Exception ex)
        {
            if (displayReported) return;
            displayReported = true;
            Plugin.LogError("Gear Enhance: 초월 검사 화면 수치 연결 실패(효과는 정상). Inspection value hook failed (effects still work): " + ex);
        }
    }

    // The attribute, without keeping it (and the weapon and raid behind it) alive.
    private sealed class WeakAttribute(ItemAttribute attribute)
    {
        private readonly nint handle = IL2CPP.il2cpp_gchandle_new_weakref(attribute.Pointer, false);
        internal ItemAttribute Target
        {
            get { var at = IL2CPP.il2cpp_gchandle_get_target(handle); return at == IntPtr.Zero ? null : new ItemAttribute(at); }
        }
        internal float Base() => First(Target?.Base);
        internal float Delta() => First(Target?.TryCast<RangedItemAttribute>()?.Delta);
        internal string Text() => (Target?.StringValue?.GetInvocationList()[0]?.TryCast<Il2CppSystem.Func<string>>())?.Invoke() ?? "";
        private static float First(Il2CppSystem.Func<float> all) => (all?.GetInvocationList()[0]?.TryCast<Il2CppSystem.Func<float>>())?.Invoke() ?? 0;
    }

    // The game's function first, ours last: calling the pair returns ours.
    private static T After<T>(T original, T ours) where T : Il2CppSystem.Delegate => Il2CppSystem.Delegate.Combine(original, ours).Cast<T>();
    private static bool Wrapped(Il2CppSystem.Delegate value) => value.GetInvocationList().Length > 1;

    internal static double HorizontalOf(string id)
    {
        var second = id == null ? 0 : Registry.TranscendLevel(id, TranscendTrack.Second);
        return second <= 0 ? 0 : TranscendEffects.HorizontalWithCap(Registry.Amount(id, EnhancePath.Recoil), TranscendEffects.HorizontalRecoil(second, Tuning));
    }

    internal static int FireRateBonusOf(string id, bool automatic, double baseRate)
    {
        var third = id == null || !automatic ? 0 : Registry.TranscendLevel(id, TranscendTrack.Third);
        return third <= 0 ? 0 : (int)Math.Round(TranscendEffects.FireRateBonus(baseRate, third, Tuning));
    }

    private static void WrapRecoilBack(string weapon, ItemAttribute attribute)
    {
        var ranged = attribute.TryCast<RangedItemAttribute>();
        if (weapon == null || attribute.Base == null || ranged?.Delta == null || attribute.StringValue == null || Wrapped(attribute.StringValue)) return;
        var held = new WeakAttribute(attribute);
        Func<float> scaled = () =>
        {
            var original = held.Delta();
            var reduction = HorizontalOf(weapon);
            return reduction > 0 ? (float)((1 + original) * (1 - reduction / 100) - 1) : original;
        };
        ranged.Delta = After(ranged.Delta, (Il2CppSystem.Func<float>)scaled);
        attribute.StringValue = After(attribute.StringValue, (Il2CppSystem.Func<string>)(Func<string>)(() =>
            HorizontalOf(weapon) > 0 ? ((int)Math.Round(held.Base() * (1 + scaled()))).ToString() : held.Text()));
    }

    private static void WrapFireRate(string weapon, bool automatic, ItemAttribute attribute)
    {
        if (weapon == null || attribute.Base == null || attribute.StringValue == null || Wrapped(attribute.StringValue)) return;
        var held = new WeakAttribute(attribute);
        attribute.Base = After(attribute.Base, (Il2CppSystem.Func<float>)(Func<float>)(() =>
        {
            var rate = held.Base();
            return rate + FireRateBonusOf(weapon, automatic, rate);
        }));
        attribute.StringValue = After(attribute.StringValue, (Il2CppSystem.Func<string>)(Func<string>)(() =>
        {
            var shown = held.Text();
            var rate = held.Base();
            var bonus = FireRateBonusOf(weapon, automatic, rate);
            if (bonus == 0 || string.IsNullOrEmpty(shown)) return shown;
            var digits = 0;
            while (digits < shown.Length && char.IsDigit(shown[digits])) digits++;
            return digits == 0 ? shown : ((int)Math.Round(rate) + bonus) + shown.Substring(digits);
        }));
    }
}
