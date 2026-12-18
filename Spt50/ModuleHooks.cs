// SPT 5.0 port kit (12-18): client patches must go through ModulePatch — SPT disables mods that call Harmony directly (wiki SPT0014).
// ModulePatch only applies [PatchPrefix]/[PatchPostfix]/[PatchFinalizer] methods declared on its own class, so a mod that picks
// its targets at runtime and reuses one static hook per target would need one hand-written class per hook.
// ModuleHooks.Patch builds that class at runtime instead: a ModulePatch subclass whose static methods have the hook's exact
// signature (types, ref/out, parameter names) and forward to it. Call sites change from harmony.Patch(...) to ModuleHooks.Patch(...).
// HarmonyMethod priority/before/after are carried over as [HarmonyPriority]/[HarmonyBefore]/[HarmonyAfter] on the built method.
using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using System.Threading;
using HarmonyLib;
using SPTushonka.Reflection.Patching;

namespace Spt50
{
    /// <summary>Base of the runtime-built hook patches. The target is set before Enable() reads it.</summary>
    public abstract class ModuleHookPatch : ModulePatch
    {
        protected ModuleHookPatch() : base(null)
        {
        }

        internal MethodBase HookTarget;

        protected override MethodBase GetTargetMethod() => HookTarget;
    }

    public static class ModuleHooks
    {
        private static readonly object Gate = new();

        // One dynamic assembly per hook so it can carry IgnoresAccessChecksTo(<hook's assembly>) — hooks are usually private.
        private static ModuleBuilder NewModule(Assembly hookAssembly)
        {
            var ab = AssemblyBuilder.DefineDynamicAssembly(new AssemblyName("Spt50.ModuleHooks." + Guid.NewGuid().ToString("N")), AssemblyBuilderAccess.Run);
            ab.SetCustomAttribute(new CustomAttributeBuilder(
                typeof(System.Runtime.CompilerServices.IgnoresAccessChecksToAttribute).GetConstructor([typeof(string)])!, [hookAssembly.GetName().Name]));
            return ab.DefineDynamicModule("Spt50.ModuleHooks");
        }
        private static int _count;

        /// <summary>Patch <paramref name="target"/> with existing static hook methods, through a ModulePatch. Returns the enabled patch.</summary>
        public static ModulePatch Patch(MethodBase target, HarmonyMethod prefix = null, HarmonyMethod postfix = null, HarmonyMethod finalizer = null)
        {
            if (target == null) throw new ArgumentNullException(nameof(target));
            if (prefix == null && postfix == null && finalizer == null) throw new ArgumentException("no hook given");
            Type type;
            lock (Gate)
            {
                var name = "Hook" + Interlocked.Increment(ref _count) + "_" + Name(prefix ?? postfix ?? finalizer);
                var tb = NewModule((prefix ?? postfix ?? finalizer).method.DeclaringType!.Assembly).DefineType(name, TypeAttributes.Public | TypeAttributes.Sealed | TypeAttributes.Class, typeof(ModuleHookPatch));
                var baseCtor = typeof(ModuleHookPatch).GetConstructor(BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public, null, Type.EmptyTypes, null)!;
                var ctor = tb.DefineConstructor(MethodAttributes.Public, CallingConventions.Standard, Type.EmptyTypes);
                var il = ctor.GetILGenerator();
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Call, baseCtor);
                il.Emit(OpCodes.Ret);
                Forward(tb, "Prefix", prefix, typeof(PatchPrefixAttribute));
                Forward(tb, "Postfix", postfix, typeof(PatchPostfixAttribute));
                Forward(tb, "Finalizer", finalizer, typeof(PatchFinalizerAttribute));
                type = tb.CreateType()!;
            }
            var patch = (ModuleHookPatch)Activator.CreateInstance(type)!;
            patch.HookTarget = target;
            patch.Enable();
            lock (Gate) Enabled.Add(patch);
            return patch;
        }

        // Each mod compiles its own copy of this file, so this list only holds that mod's hooks.
        private static readonly List<ModulePatch> Enabled = [];

        /// <summary>Takes every hook this mod made through Patch() off again (replaces harmony.UnpatchSelf()).</summary>
        public static void DisableAll()
        {
            List<ModulePatch> all;
            lock (Gate) { all = [.. Enabled]; Enabled.Clear(); }
            foreach (var p in all)
            {
                try { p.Disable(); } catch (Exception) { }
            }
        }

        private static string Name(HarmonyMethod hook)
        {
            var m = hook.method;
            var s = (m.DeclaringType?.Name ?? "X") + "_" + m.Name;
            var chars = new List<char>();
            foreach (var c in s) chars.Add(char.IsLetterOrDigit(c) || c == '_' ? c : '_');
            return new string(chars.ToArray());
        }

        // static <ret> Prefix(<same params>) => Hook(<same args>);  with the hook's parameter names (Harmony matches by name)
        private static void Forward(TypeBuilder tb, string name, HarmonyMethod hook, Type attribute)
        {
            if (hook == null) return;
            var m = hook.method as MethodInfo ?? throw new ArgumentException("hook must be a method");
            if (!m.IsStatic) throw new ArgumentException($"hook {m.Name} must be static");
            var ps = m.GetParameters();
            var types = new Type[ps.Length];
            for (int i = 0; i < ps.Length; i++) types[i] = ps[i].ParameterType;
            var mb = tb.DefineMethod(name, MethodAttributes.Public | MethodAttributes.Static | MethodAttributes.HideBySig, m.ReturnType, types);
            for (int i = 0; i < ps.Length; i++) mb.DefineParameter(i + 1, ps[i].Attributes, ps[i].Name);
            mb.SetCustomAttribute(new CustomAttributeBuilder(attribute.GetConstructor(Type.EmptyTypes)!, []));
            // ModulePatch builds new HarmonyMethod(method), which reads [HarmonyPriority]/[HarmonyBefore]/[HarmonyAfter] off the method → carry them over
            if (hook.priority >= 0)
                mb.SetCustomAttribute(new CustomAttributeBuilder(typeof(HarmonyPriority).GetConstructor([typeof(int)])!, [hook.priority]));
            if (hook.before is { Length: > 0 } before)
                mb.SetCustomAttribute(new CustomAttributeBuilder(typeof(HarmonyBefore).GetConstructor([typeof(string[])])!, [before]));
            if (hook.after is { Length: > 0 } after)
                mb.SetCustomAttribute(new CustomAttributeBuilder(typeof(HarmonyAfter).GetConstructor([typeof(string[])])!, [after]));
            var il = mb.GetILGenerator();
            for (int i = 0; i < ps.Length; i++) il.Emit(OpCodes.Ldarg, (short)i);
            il.Emit(OpCodes.Call, m);
            il.Emit(OpCodes.Ret);
        }
    }
}

namespace System.Runtime.CompilerServices
{
    // Read by the runtime by name: lets the runtime-built hook classes call the mod's private hook methods.
    [AttributeUsage(AttributeTargets.Assembly, AllowMultiple = true)]
    internal sealed class IgnoresAccessChecksToAttribute(string assemblyName) : Attribute
    {
        public string AssemblyName { get; } = assemblyName;
    }
}
