using System;
using System.Collections;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using Il2CppInterop.Runtime;
using Il2CppInterop.Runtime.InteropTypes;
using HarmonyLib;

namespace GearEnhance;

// Runtime bindings are confined here. No game DLLs, stubs, certificate bypasses,
// or copies of another mod's interaction implementation are shipped.
internal static class GameBridge
{
    private static readonly ConcurrentDictionary<string, Type> runtimeTypes = new ConcurrentDictionary<string, Type>();
    internal static Type RuntimeType(string name)
    {
        if (runtimeTypes.TryGetValue(name, out var type)) return type;
        type = AccessTools.TypeByName(name);
        if (type != null) runtimeTypes.TryAdd(name, type);
        return type;
    }
    // IL2CPP: a game object arrives wrapped as the type its getter declares (Item, not Weapon), and reflection
    // on the wrapper only sees that type's members. Rewrap it as its real class, found from the native class
    // pointer (nearest ancestor with a managed wrapper when the class itself has none, e.g. closed generics).
    private static readonly ConcurrentDictionary<IntPtr, ConstructorInfo> wrappers = new ConcurrentDictionary<IntPtr, ConstructorInfo>();
    internal static object Real(object value)
    {
        if (!(value is Il2CppObjectBase native) || native.Pointer == IntPtr.Zero) return value;
        var klass = IL2CPP.il2cpp_object_get_class(native.Pointer);
        if (!wrappers.TryGetValue(klass, out var ctor)) wrappers[klass] = ctor = Wrapper(klass);
        return ctor == null || ctor.DeclaringType == value.GetType() ? value : ctor.Invoke(new object[] { native.Pointer });
    }
    private static ConstructorInfo Wrapper(IntPtr klass)
    {
        for (var k = klass; k != IntPtr.Zero; k = IL2CPP.il2cpp_class_get_parent(k))
        {
            var type = ManagedType(k, 0);
            if (type == null || type.ContainsGenericParameters) continue;
            var ctor = type.GetConstructor(new[] { typeof(IntPtr) });
            if (ctor != null) return ctor;
        }
        return null;
    }
    private static Type ManagedType(IntPtr klass, int depth)
    {
        var name = Marshal.PtrToStringAnsi(IL2CPP.il2cpp_class_get_name(klass));
        if (string.IsNullOrEmpty(name) || depth > 8) return null;
        var outer = IL2CPP.il2cpp_class_get_declaring_type(klass);
        if (outer != IntPtr.Zero)
            return ManagedType(outer, depth + 1)?.GetNestedType(name, BindingFlags.Public | BindingFlags.NonPublic);
        var space = Marshal.PtrToStringAnsi(IL2CPP.il2cpp_class_get_namespace(klass));
        var full = string.IsNullOrEmpty(space) ? name : space + "." + name;
        return RuntimeType(full) ?? (full.StartsWith("System.") ? RuntimeType("Il2Cpp" + full) : null);
    }

    internal static UnityEngine.RectTransform Rt(UnityEngine.Component c) => c == null ? null : c.TryCast<UnityEngine.RectTransform>();

    // Type test on the native class: `is`/IsInstanceOfType only see the wrapper.
    internal static bool Is(object value, Type type)
    {
        if (value == null || type == null) return false;
        if (value is Il2CppObjectBase native && typeof(Il2CppObjectBase).IsAssignableFrom(type))
        {
            var klass = Il2CppClassPointerStore.GetNativeClassPointer(type);
            return klass != IntPtr.Zero && native.Pointer != IntPtr.Zero
                && IL2CPP.il2cpp_class_is_assignable_from(klass, IL2CPP.il2cpp_object_get_class(native.Pointer));
        }
        return type.IsInstanceOfType(value);
    }

    // Walk a game collection (IL2CPP List/array/IEnumerable, or a managed one). Not one: nothing.
    internal static IEnumerable<object> Items(object value)
    {
        if (value == null || value is string) yield break;
        if (value is IEnumerable managed) { foreach (var x in managed) yield return x; yield break; }
        value = Real(value);
        var type = value.GetType();
        var count = type.GetProperty("Count", BindingFlags.Public | BindingFlags.Instance);
        var at = type.GetMethod("get_Item", BindingFlags.Public | BindingFlags.Instance, null, new[] { typeof(int) }, null);
        if (count != null && at != null && count.GetValue(value) is int n)
        {
            for (var i = 0; i < n && i < 100000; i++) yield return at.Invoke(value, new object[] { i });
            yield break;
        }
        var start = type.GetMethod("GetEnumerator", BindingFlags.Public | BindingFlags.Instance, null, Type.EmptyTypes, null);
        var walker = start?.Invoke(value, null);
        if (walker == null) yield break;
        walker = Real(walker);
        var move = walker.GetType().GetMethod("MoveNext", Type.EmptyTypes);
        var current = walker.GetType().GetProperty("Current");
        if (move == null || current == null) yield break;
        for (var i = 0; i < 100000 && move.Invoke(walker, null) is true; i++) yield return current.GetValue(walker);
    }
    internal static bool IsCollection(object value) => value is IEnumerable && !(value is string)
        || value is Il2CppObjectBase && (value.GetType().GetMethod("GetEnumerator", Type.EmptyTypes) != null || Real(value).GetType().GetMethod("GetEnumerator", Type.EmptyTypes) != null);

    private static readonly ConcurrentDictionary<(Type, string), MemberInfo> members = new ConcurrentDictionary<(Type, string), MemberInfo>();
    internal static object Get(object instance, string name)
    {
        if (instance == null) return null;
        if (!(instance is Type)) instance = Real(instance);
        var member = Member(instance, name);
        var target = instance is Type ? null : instance;
        return member is PropertyInfo property ? property.GetValue(target)
            : member is FieldInfo field ? field.GetValue(target) : null;
    }

    // Same lookup as Get. Returns false when the member is missing or read-only.
    internal static bool Set(object instance, string name, object value)
    {
        if (instance == null) return false;
        if (!(instance is Type)) instance = Real(instance);
        var member = Member(instance, name);
        var target = instance is Type ? null : instance;
        if (member is FieldInfo field && !field.IsInitOnly) { field.SetValue(target, value); return true; }
        if (member is PropertyInfo property && property.GetSetMethod(true) != null) { property.SetValue(target, value); return true; }
        return false;
    }

    private static MemberInfo Member(object instance, string name)
    {
        var type = instance as Type ?? instance.GetType();
        if (!members.TryGetValue((type, name), out var member))
        {
            const BindingFlags flags = BindingFlags.Public | BindingFlags.NonPublic
                | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly;
            // Standard reflection also works in the .NET test host; Harmony's
            // runtime helpers are only needed when installing patches in Mono.
            // A setter-only override (Diz BindableState<T>.Value) keeps its getter
            // on the base type, so skip unreadable declarations and keep walking.
            for (var current = type; current != null && member == null; current = current.BaseType)
            {
                var declared = current.GetProperty(name, flags);
#pragma warning disable P5005 // property first; the field lookup only covers the mod's own types
                member = declared?.GetGetMethod(true) != null ? declared : current.GetField(name, flags);
#pragma warning restore P5005
            }
            if (member != null) members.TryAdd((type, name), member);
        }
        return member;
    }

    internal static MethodInfo RequiredMethod(Type type, string name, int count) =>
        type?.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static)
            .SingleOrDefault(m => m.Name == name && m.GetParameters().Length == count)
        ?? throw new MissingMethodException(type?.FullName, name);

    internal static bool InStash(object context)
    {
        return !EFT.InGameStatus.InRaid
            && Is(Get(context, "_inventoryController"), typeof(EFT.InventoryLogic.BackEndInventoryController));
    }

    private const string ArmoredEquipment = "57bef4c42459772e8d35a53b";
    private static readonly string[] EligibleBases = { "5422acb9af1c889c16000029", "5448e54d4bdc2dcc718b4568",
        "5448e5284bdc2dcb718b4567", "5a341c4086f77401f2541505", ArmoredEquipment, "5a341c4686f77469e155819e", "5448e5724bdc2ddf718b4568" };
    // Worn armor: vest, rig, helmet, face cover, eyewear. Other armored equipment is a part.
    private static readonly string[] WornArmorBases = { "5448e54d4bdc2dcc718b4568", "5448e5284bdc2dcb718b4567",
        "5a341c4086f77401f2541505", "5a341c4686f77469e155819e", "5448e5724bdc2ddf718b4568" };

    // Read the game's already-linked template ancestry. Cycles are bounded. No
    // allocations: badge getters call this for every item cell drawn.
    private static bool HasBase(object item, string[] bases)
    {
        var template = Get(item, "Template");
        for (var n = 0; template != null && n < 64; n++)
        {
            if (Array.IndexOf(bases, Get(template, "_id")?.ToString()) >= 0) return true;
            var parent = Get(template, "Parent");
            if (Spt50.Il2.Same(parent, template)) break;
            template = parent;
        }
        return false;
    }
    private static readonly string[] ArmoredBase = { ArmoredEquipment };

    internal static bool Eligible(object item) => HasBase(item, EligibleBases);

    // Plates, soft inserts and helmet add-ons share their armor's enhancement (1.2.0) and
    // are never enhanced alone. Matches SptEnhanceBackend.IsArmorPart on the server.
    internal static bool IsArmorPart(object item) => HasBase(item, ArmoredBase) && !HasBase(item, WornArmorBases);

    internal static bool IsWeapon(object item) => Is(item, typeof(EFT.InventoryLogic.Weapon));
    internal static string ProfileId(object session) => Get(Get(session, "Profile"), "Id")?.ToString() ?? "";

    // Only a slot (armor plate slot, helmet visor slot) links a part to its gear.
    // A grid (rig pocket, backpack) never does.
    internal static object SlotParent(object item)
    {
        var container = Get(Get(item, "CurrentAddress"), "Container");
        return Is(container, typeof(EFT.InventoryLogic.Slot)) ? Get(container, "ParentItem") : null;
    }

    internal static void RefreshGameplay()
    {
        if (!Comfort.Common.Singleton<EFT.GameWorld>.Instantiated) return;
        var player = Comfort.Common.Singleton<EFT.GameWorld>.Instance?.MainPlayer;
        if (player == null) return;
        player.RecalculateEquipmentParams();
        var hands = player.HandsController?.TryCast<EFT.Player.FirearmController>();
        hands?.WeaponModified();
        var shot = player.ProceduralWeaponAnimation?.Shootingg;
        if (shot == null) return;
        shot.OnWeaponParametersChanged();
        // Left/right kick range (transcendence) is only rebuilt by this call.
        if (shot._weapon != null) shot.CalculateRecoilParameters();
    }

    internal static void AddInteraction(object interactions, Action action)
    {
        var caption = Loc.L("장비 강화", "Enhance gear");
        var interaction = new EFT.UI.DynamicContextInteraction("rf.gear.enhance", caption, action, null, null, null);
        var dictionary = Spt50.Il2.As<Il2CppSystem.Collections.Generic.Dictionary<string, EFT.UI.DynamicContextInteraction>>(Get(interactions, "_dynamicInteractions"))
            ?? throw new MissingFieldException("ContextInteractions._dynamicInteractions");
        dictionary[caption] = interaction;
    }

    // The session the game sends inventory operations through (its wrapper may be any interface it was read as).
    private static EFT.ClientBackendSession Session(object session) =>
        (session as Il2CppObjectBase)?.TryCast<EFT.ClientBackendSession>() ?? throw new InvalidCastException("ClientBackendSession");

    internal static async Task Flush(object session)
    {
        var task = Session(session).FlushOperationQueue();
        var until = DateTime.UtcNow.AddSeconds(15);
        while (!task.IsCompleted)
        {
            if (DateTime.UtcNow > until)
                throw new TimeoutException(Loc.L("기존 인벤토리 작업의 응답 시간이 초과됐습니다.", "Pending inventory actions timed out."));
            await Task.Delay(50);
        }
        if (!Succeeded(task.Result)) throw Loc.Invalid("기존 인벤토리 작업을 완료하지 못했습니다.", "Pending inventory actions failed.");
    }

    internal static Task<bool> Execute(object session, string quoteId, bool destruction) =>
        Send(session, Json.Serialize(new { Action = "GearEnhance", quoteId, confirmDestruction = destruction }));

    // Plate sync after an insert: the server answers with the changed items (max
    // durability) the same way as an enhancement, so the game applies them itself.
    internal static Task<bool> SyncInserts(object session, string settings, bool autoRegister) =>
        Send(session, Json.Serialize(new { Action = "GearEnhanceInserts", protocolVersion = EnhanceProtocol.Version, settings, autoRegister }));

    // The game serialises the operation with its own Newtonsoft, so hand it one of that library's objects.
    private static Task<bool> Send(object session, string operation)
    {
        var completion = new TaskCompletionSource<bool>();
        Session(session).SendOperationRightNow(Newtonsoft.Json.Linq.JObject.Parse(operation),
            (Action<Comfort.Common.IResult>)(result => completion.TrySetResult(Succeeded(result))));
        return completion.Task;
    }

    private static bool Succeeded(Comfort.Common.IResult result) => result != null && result.Succeed;

    internal static async Task<T> Query<T>(string path, object body) where T : class
    {
        var json = Json.Serialize(body);
        var raw = await Task.Run(() =>
            SPTushonka.Common.Http.RequestHandler.PostJson(path, json));
        var response = Json.Deserialize<ApiReply<T>>(raw ?? "");
        if (response?.Ok != true || response.Data == null)
            throw new InvalidOperationException(response == null ? Loc.L("서버 응답을 읽을 수 없습니다.", "Cannot read the server response.")
                : !Loc.English ? response.Error
                : Loc.Error(response.ErrorKey, response.ErrorArgs, string.IsNullOrEmpty(response.ErrorEnglish) ? response.Error : response.ErrorEnglish));
        return response.Data;
    }

    internal static async Task<T> WithTimeout<T>(Task<T> task, int milliseconds = 15000)
    {
        if (await Task.WhenAny(task, Task.Delay(milliseconds)) != task)
            throw new TimeoutException(Loc.L("서버 응답 시간이 초과됐습니다.", "The server response timed out."));
        return await task;
    }
}
