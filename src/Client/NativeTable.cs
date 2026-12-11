using System;
using System.Collections.Generic;
using Il2CppInterop.Runtime;
using Il2CppInterop.Runtime.InteropTypes;

namespace GearEnhance;

// ConditionalWeakTable stand-in for game objects. A game object reaches managed code through a new wrapper
// every time, so the wrapper is no key: the native pointer is, checked through a weak native handle so a
// pointer reused after the game freed the object never returns the old value. Managed keys fall back to identity.
internal sealed class NativeTable<TValue> where TValue : class
{
    private readonly Dictionary<IntPtr, (IntPtr Handle, TValue Value)> native = new Dictionary<IntPtr, (IntPtr, TValue)>();
    private readonly Dictionary<object, TValue> managed = new Dictionary<object, TValue>(ReferenceEqualityComparer.Instance);
    private readonly object gate = new object();

    internal TValue GetValue(object key, Func<object, TValue> create)
    {
        lock (gate)
        {
            if (TryGetLocked(key, out var value)) return value;
            value = create(key);
            AddLocked(key, value);
            return value;
        }
    }

    internal bool TryGetValue(object key, out TValue value) { lock (gate) return TryGetLocked(key, out value); }

    internal void Add(object key, TValue value) { lock (gate) { RemoveLocked(key); AddLocked(key, value); } }

    internal bool Remove(object key) { lock (gate) return RemoveLocked(key); }

    private bool TryGetLocked(object key, out TValue value)
    {
        value = null;
        if (key == null) return false;
        if (!(key is Il2CppObjectBase o)) return managed.TryGetValue(key, out value);
        if (!native.TryGetValue(o.Pointer, out var entry)) return false;
        if (IL2CPP.il2cpp_gchandle_get_target(entry.Handle) != o.Pointer)
        {
            IL2CPP.il2cpp_gchandle_free(entry.Handle);
            native.Remove(o.Pointer);
            return false;
        }
        value = entry.Value;
        return true;
    }

    private void AddLocked(object key, TValue value)
    {
        if (key == null) return;
        if (!(key is Il2CppObjectBase o)) { managed[key] = value; return; }
        if (native.Count >= 4096) Prune();
        native[o.Pointer] = (IL2CPP.il2cpp_gchandle_new_weakref(o.Pointer, false), value);
    }

    private bool RemoveLocked(object key)
    {
        if (key == null) return false;
        if (!(key is Il2CppObjectBase o)) return managed.Remove(key);
        if (!native.TryGetValue(o.Pointer, out var entry)) return false;
        IL2CPP.il2cpp_gchandle_free(entry.Handle);
        return native.Remove(o.Pointer);
    }

    // Drop entries whose game object is gone.
    private void Prune()
    {
        var dead = new List<IntPtr>();
        foreach (var pair in native)
            if (IL2CPP.il2cpp_gchandle_get_target(pair.Value.Handle) != pair.Key) dead.Add(pair.Key);
        foreach (var pointer in dead) { IL2CPP.il2cpp_gchandle_free(native[pointer].Handle); native.Remove(pointer); }
        if (native.Count >= 4096) { foreach (var entry in native.Values) IL2CPP.il2cpp_gchandle_free(entry.Handle); native.Clear(); }
    }
}

// Equality for collections keyed by game objects: same native object, whichever wrapper it came in.
internal sealed class NativeKey : IEqualityComparer<object>
{
    internal static readonly NativeKey Instance = new NativeKey();
    public new bool Equals(object a, object b) => Spt50.Il2.Same(a, b);
    public int GetHashCode(object o) => o is Il2CppObjectBase native ? native.Pointer.GetHashCode()
        : System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(o);
}
