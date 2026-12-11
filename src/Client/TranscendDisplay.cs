using System;
using EFT.InventoryLogic;

namespace GearEnhance;

// Inspection values follow the real ones: the weapon's own `Recoil back` and fire rate attributes are wrapped
// once when it is created; the wrappers read the records when shown. The attribute's value functions are the
// game's own delegates here, so the wrappers are built as game delegates over managed lambdas.
internal static partial class TranscendPatches
{
    private static void WeaponCreated(object __instance)
    {
        try
        {
            foreach (var entry in GameBridge.Items(GameBridge.Get(__instance, "Attributes")))
            {
                var attribute = (entry as Il2CppInterop.Runtime.InteropTypes.Il2CppObjectBase)?.TryCast<ItemAttribute>();
                var id = attribute?.Id?.ToString();
                if (id == "RecoilBack") WrapRecoilBack(__instance, attribute);
                else if (id == "FireRate") WrapFireRate(__instance, attribute);
            }
        }
        catch (Exception ex)
        {
            if (displayReported) return;
            displayReported = true;
            Plugin.LogError("Gear Enhance: 초월 검사 화면 수치 연결 실패(효과는 정상). Inspection value hook failed (effects still work): " + ex);
        }
    }

    internal static void WrapRecoilBack(object weapon, ItemAttribute attribute)
    {
        var ranged = attribute.TryCast<RangedItemAttribute>();
        var value = attribute.Base; var delta = ranged?.Delta; var text = attribute.StringValue;
        if (value == null || delta == null || text == null) return;
        Func<float> scaled = () =>
        {
            var original = delta.Invoke();
            var reduction = Horizontal(weapon);
            return reduction > 0 ? (float)((1 + original) * (1 - reduction / 100) - 1) : original;
        };
        ranged.Delta = scaled;
        attribute.StringValue = (Func<string>)(() =>
            Horizontal(weapon) > 0 ? ((int)Math.Round(value.Invoke() * (1 + scaled()))).ToString() : text.Invoke());
    }

    internal static void WrapFireRate(object weapon, ItemAttribute attribute)
    {
        var value = attribute.Base; var text = attribute.StringValue;
        if (value == null || text == null) return;
        attribute.Base = (Func<float>)(() =>
        {
            var rate = value.Invoke();
            return rate + FireRateBonus(weapon, rate);
        });
        attribute.StringValue = (Func<string>)(() =>
        {
            var shown = text.Invoke();
            var rate = value.Invoke();
            var bonus = FireRateBonus(weapon, rate);
            if (bonus == 0 || string.IsNullOrEmpty(shown)) return shown;
            var digits = 0;
            while (digits < shown.Length && char.IsDigit(shown[digits])) digits++;
            return digits == 0 ? shown : ((int)Math.Round(rate) + bonus) + shown.Substring(digits);
        });
    }
}
