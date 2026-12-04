#if PROSTO_INTERP
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using DseCecil;
using HarmonyLib;
using ProbablyStolen.Port.Mods;
using Stage = ProbablyStolen.Port.Mods.StaticModHooks.Stage;

internal static class PortHarmonyHooks
{
    private const string AssemblyName = "0Harmony";
    private const BindingFlags DeclaredMembers = BindingFlags.Public | BindingFlags.NonPublic |
        BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly;

    private static readonly Type[] ApiTypes =
    {
        typeof(Harmony), typeof(HarmonyMethod), typeof(HarmonyAttribute), typeof(HarmonyPatch),
        typeof(HarmonyPriority), typeof(HarmonyPrepare), typeof(HarmonyPrefix), typeof(HarmonyPostfix),
        typeof(HarmonyFinalizer), typeof(HarmonyTargetMethod), typeof(HarmonyTargetMethods),
        typeof(HarmonyBefore), typeof(HarmonyAfter), typeof(AccessTools), typeof(MethodType),
        typeof(ArgumentType), typeof(HarmonyPatchType), typeof(HarmonyReversePatchType), typeof(Priority),
        typeof(Patch), typeof(Patches), typeof(AccessTools.FieldRef<,>)
    };

    private static readonly HashSet<string> SupportedTypes = new HashSet<string>(ApiTypes.Select(MetadataName));
    private static readonly HashSet<string> SupportedMembers = new HashSet<string>(ApiTypes.SelectMany(ApiSignatures),
        StringComparer.Ordinal);

    // Match the preserved shim's public ABI, including staticness and generic arity.
    private static IEnumerable<string> ApiSignatures(Type type)
    {
        const BindingFlags flags = BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly;
        foreach (var field in type.GetFields(flags))
            yield return Signature(MetadataName(type), field.Name, SignatureType(field.FieldType));
        foreach (var method in type.GetConstructors(flags).Cast<MethodBase>().Concat(type.GetMethods(flags)))
        {
            var info = method as MethodInfo;
            yield return Signature(MetadataName(type), method.Name, SignatureType(info?.ReturnType ?? typeof(void))) +
                MethodSignature(!method.IsStatic, info?.GetGenericArguments().Length ?? 0,
                    method.GetParameters().Select(p => SignatureType(p.ParameterType)));
        }
    }

    private static string Signature(string type, string name, string result) => result + " " + type + "::" + name;

    private static string MetadataName(Type type) => type.FullName.Replace('+', '/');

    private static string MethodSignature(bool hasThis, int arity, IEnumerable<string> parameters) =>
        (hasThis ? " instance" : " static") + "`" + arity + "(" + string.Join(",", parameters) + ")";

    private static string SignatureType(Type type)
    {
        if (type.IsGenericParameter)
            return (type.DeclaringMethod == null ? "!" : "!!") + type.GenericParameterPosition;
        if (type.IsArray)
            return SignatureType(type.GetElementType()) + "[" + new string(',', type.GetArrayRank() - 1) + "]";
        if (type.IsByRef) return SignatureType(type.GetElementType()) + "&";
        if (type.IsGenericType)
            return MetadataName(type.GetGenericTypeDefinition()) + "<" + string.Join(",", type.GetGenericArguments().Select(SignatureType)) + ">";
        return MetadataName(type);
    }

    private static string SignatureType(TypeReference type)
    {
        if (type is GenericParameter parameter)
            return (parameter.Type == GenericParameterType.Method ? "!!" : "!") + parameter.Position;
        if (type is GenericInstanceType instance)
            return instance.ElementType.FullName + "<" + string.Join(",", instance.GenericArguments.Select(SignatureType)) + ">";
        if (type is ArrayType array)
            return SignatureType(array.ElementType) + "[" + new string(',', array.Rank - 1) + "]";
        if (type is ByReferenceType reference) return SignatureType(reference.ElementType) + "&";
        return type.FullName;
    }

    internal static bool ValidateImage(ModuleDefinition module)
    {
        var references = module.AssemblyReferences.Where(r =>
            string.Equals(r.Name, AssemblyName, StringComparison.OrdinalIgnoreCase)).ToArray();
        if (references.Length == 0) return false;
        var shim = typeof(HarmonyPatch).Assembly.GetName();
        if (references.Length != 1 || !string.Equals(references[0].FullName, shim.FullName, StringComparison.Ordinal))
            throw new NotSupportedException("Unsupported Harmony identity: " + string.Join(", ", references.Select(r => r.FullName)));
        foreach (var type in module.GetTypeReferences())
            if (type.Scope?.Name == AssemblyName && !SupportedTypes.Contains(type.FullName))
                throw new NotSupportedException("Unsupported Harmony type: " + type.FullName);

        bool manual = false;
        foreach (var member in module.GetMemberReferences())
        {
            if (member.DeclaringType.Scope?.Name != AssemblyName) continue;
            var declaringType = member.DeclaringType is GenericInstanceType instance
                ? instance.ElementType.FullName : member.DeclaringType.FullName;
            string signature = null;
            if (member is FieldReference field)
                signature = Signature(declaringType, member.Name, SignatureType(field.FieldType));
            if (member is MethodReference method)
            {
                signature = Signature(declaringType, member.Name, SignatureType(method.ReturnType)) +
                    MethodSignature(method.HasThis, method.GenericParameters.Count,
                        method.Parameters.Select(p => SignatureType(p.ParameterType)));
                manual |= member.DeclaringType.FullName == typeof(Harmony).FullName &&
                    (member.Name == nameof(Harmony.PatchAll) || member.Name == nameof(Harmony.Patch));
            }
            if (!SupportedMembers.Contains(signature))
                throw new NotSupportedException("Unsupported Harmony member: " + member.FullName);
        }
        return manual;
    }

    private sealed class PatchScope
    {
        internal readonly HashSet<string> Owners = new HashSet<string>(StringComparer.Ordinal);
        internal readonly HashSet<string> PatchedAssemblies = new HashSet<string>(StringComparer.Ordinal);
        internal readonly HashSet<string> Registering = new HashSet<string>(StringComparer.Ordinal);
        private readonly string prefix;

        internal PatchScope(string modId)
        {
            prefix = "external-harmony:" + modId.Length + ":" + modId + ":" + (++scopeSequence) + ":";
        }

        internal string Key(string id) => prefix + id;
    }

    private static readonly object Gate = new object();
    private static readonly Dictionary<Assembly, PatchScope> Scopes = new Dictionary<Assembly, PatchScope>();
    private static long scopeSequence;

    static PortHarmonyHooks()
    {
        AccessTools.FieldRefResolver = StaticModHooks.ResolveFieldRefAccessor;
        Harmony.PatchAssembly = PatchFromMod;
        Harmony.PatchSingle = PatchSingle;
        Harmony.UnpatchSingleByType = UnpatchByType;
        Harmony.UnpatchSingleByMethod = UnpatchByMethod;
        Harmony.RemovePatches = UnpatchFromMod;
        Harmony.QueryPatches = PatchedMethods;
        Harmony.QueryPatchInfo = GetPatchInfo;
        Harmony.QueryAllPatchedMethods = StaticModHooks.GetPatchedMethods;
    }

    internal static void Register(LoadedMod mod)
    {
        if (!mod.Assembly.GetReferencedAssemblies().Any(a => a.Name == AssemblyName)) return;
        lock (Gate)
        {
            if (Scopes.ContainsKey(mod.Assembly)) return;
            var scope = new PatchScope(mod.Manifest.ID);
            Scopes.Add(mod.Assembly, scope);
            try
            {
                if (!mod.ManagesHarmonyPatches)
                    PatchAll(scope, mod.Assembly, "mod." + mod.Manifest.ID);
            }
            catch
            {
                Remove(mod);
                throw;
            }
        }
    }

    private static void PatchFromMod(Assembly caller, string id, Assembly targetAssembly)
    {
        PortInterpretedMods.Trace($"PatchAll {id}: caller={caller?.GetName().Name}, target={targetAssembly?.GetName().Name}");
        if (caller != targetAssembly)
            throw new UnauthorizedAccessException("Harmony can only register patches from the calling mod.");
        lock (Gate) PatchAll(RequireScope(caller), targetAssembly, id);
    }

    private static MethodInfo PatchSingle(Assembly caller, string id, MethodBase target, HarmonyMethod prefix,
        HarmonyMethod postfix, HarmonyMethod finalizer)
    {
        lock (Gate)
        {
            var scope = RequireScope(caller);
            ValidateTarget(target);
            if (prefix != null || postfix != null || finalizer != null)
            {
                var before = ManualCallback(caller, id, prefix, Stage.Prefix);
                var after = ManualCallback(caller, id, postfix, Stage.Postfix);
                var cleanup = ManualCallback(caller, id, finalizer, Stage.Finalizer);
                var owner = scope.Key(id);
                var existing = StaticModHooks.GetPatchSnapshot(target).Where(patch => patch.Owner == owner);
                var callbacks = existing.Select(patch => (patch.Stage, patch.Method)).ToList();
                if (before != null) callbacks.Add((Stage.Prefix, before.Method));
                if (after != null) callbacks.Add((Stage.Postfix, after.Method));
                if (cleanup != null) callbacks.Add((Stage.Finalizer, cleanup.Method));
                ValidateState(callbacks);
                StaticModHooks.Register(owner, target, before, after, cleanup);
                scope.Owners.Add(id);
            }

            // The build-time wrapper is the callable replacement for this backend.
            return target as MethodInfo;
        }
    }

    private static HookCallback ManualCallback(Assembly caller, string owner, HarmonyMethod descriptor, Stage stage)
    {
        if (descriptor == null) return null;
        var method = descriptor.method;
        if (method?.DeclaringType?.Assembly != caller)
            throw new UnauthorizedAccessException("Harmony callbacks must be static methods declared by the calling mod.");
        return FindCallback(method, stage, owner,
            descriptor.priority == -1 ? Priority.Normal : descriptor.priority,
            descriptor.before, descriptor.after, descriptor.debug ?? Harmony.DEBUG);
    }

    private static void UnpatchByType(Assembly caller, string id, MethodBase target, HarmonyPatchType type, string harmonyId)
    {
        if (target == null) throw new ArgumentNullException(nameof(target));
        lock (Gate)
        {
            var scope = RequireScope(caller);
            Stage stage;
            switch (type)
            {
                case HarmonyPatchType.All: stage = Stage.All; break;
                case HarmonyPatchType.Prefix: stage = Stage.Prefix; break;
                case HarmonyPatchType.Postfix: stage = Stage.Postfix; break;
                case HarmonyPatchType.Finalizer: stage = Stage.Finalizer; break;
                case HarmonyPatchType.Transpiler:
                case HarmonyPatchType.ReversePatch:
                case HarmonyPatchType.InnerPrefix:
                case HarmonyPatchType.InnerPostfix: return;
                default: throw new ArgumentOutOfRangeException(nameof(type));
            }
            foreach (var owner in OwnedIds(scope, harmonyId ?? id))
            {
                StaticModHooks.Remove(scope.Key(owner), target, stage);
                scope.PatchedAssemblies.Remove(owner);
            }
        }
    }

    private static void UnpatchByMethod(Assembly caller, MethodBase target, MethodInfo patch)
    {
        if (target == null) throw new ArgumentNullException(nameof(target));
        if (patch == null) throw new ArgumentNullException(nameof(patch));
        lock (Gate)
        {
            var scope = RequireScope(caller);
            foreach (var owner in OwnedIds(scope, "*"))
            {
                StaticModHooks.Remove(scope.Key(owner), target, patch);
                scope.PatchedAssemblies.Remove(owner);
            }
        }
    }

    private static void UnpatchFromMod(Assembly caller, string id)
    {
        lock (Gate)
        {
            var scope = RequireScope(caller);
            foreach (var owner in OwnedIds(scope, id ?? "*"))
            {
                StaticModHooks.RemoveOwner(scope.Key(owner));
                scope.PatchedAssemblies.Remove(owner);
                scope.Owners.Remove(owner);
            }
        }
    }

    private static string[] OwnedIds(PatchScope scope, string id)
    {
        if (id == "*")
        {
            if (scope.Registering.Count > 0)
                throw new InvalidOperationException("Cannot unpatch while PatchAll is registering.");
            return scope.Owners.ToArray();
        }
        if (scope.Registering.Contains(id))
            throw new InvalidOperationException("Cannot unpatch an owner while it is registering: " + id);
        return scope.Owners.Contains(id) ? new[] { id } : Array.Empty<string>();
    }

    private static IEnumerable<MethodBase> PatchedMethods(Assembly caller, string id)
    {
        lock (Gate)
        {
            var key = RequireScope(caller).Key(id);
            return StaticModHooks.GetPatchedMethods()
                .Where(target => StaticModHooks.GetPatchSnapshot(target).Any(patch => patch.Owner == key)).ToArray();
        }
    }

    private static Patches GetPatchInfo(MethodBase target)
    {
        if (target == null) throw new ArgumentNullException(nameof(target));
        var snapshot = StaticModHooks.GetPatchSnapshot(target);
        if (snapshot.Count == 0) return null;
        return new Patches(ForStage(Stage.Prefix), ForStage(Stage.Postfix), null, ForStage(Stage.Finalizer), null, null);

        Patch[] ForStage(Stage stage) => snapshot.Where(p => p.Stage == stage)
            .Select(p => new Patch(p.Method, unchecked((int)(p.Sequence - 1)), p.OwnerId, p.Priority,
                p.Before.ToArray(), p.After.ToArray(), p.Debug)).ToArray();
    }

    private static PatchScope RequireScope(Assembly assembly)
    {
        if (assembly != null && Scopes.TryGetValue(assembly, out var scope)) return scope;
        throw new UnauthorizedAccessException("Harmony caller is not an enabled external mod.");
    }

    private static void PatchAll(PatchScope scope, Assembly assembly, string ownerId)
    {
        if (scope.PatchedAssemblies.Contains(ownerId) || !scope.Registering.Add(ownerId)) return;
        var subscriptions = new List<IDisposable>();
        try
        {
            foreach (var type in assembly.GetTypes())
                RegisterPatch(scope.Key(ownerId), ownerId, type, subscriptions);
            scope.PatchedAssemblies.Add(ownerId);
            scope.Owners.Add(ownerId);
            PortInterpretedMods.Trace($"Harmony {ownerId}: registered {subscriptions.Count} callback groups");
        }
        catch
        {
            foreach (var subscription in subscriptions) subscription.Dispose();
            throw;
        }
        finally
        {
            scope.Registering.Remove(ownerId);
        }
    }

    private static void RegisterPatch(string owner, string ownerId, Type patchType, List<IDisposable> subscriptions)
    {
        var classPatches = patchType.GetCustomAttributes<HarmonyPatch>(false).ToArray();
        var methods = patchType.GetMethods(DeclaredMembers);
        if (classPatches.Length == 0 && !methods.Any(method => method.IsDefined(typeof(HarmonyPatch), false))) return;
        foreach (var method in methods)
            if (method.Name == "Cleanup" || method.Name == "Transpiler" || method.Name == "ILManipulator")
                throw new NotSupportedException("Unsupported Harmony convention: " + patchType.FullName + "." + method.Name);

        var prepare = FindPatchMethod(methods, "Prepare", typeof(HarmonyPrepare));
        if (prepare != null)
        {
            ValidateFactory(prepare, typeof(bool));
            if (!(bool)prepare.Invoke(null, null)) return;
        }

        var classTarget = HarmonyMethod.Merge(classPatches.Select(patch => patch.info).ToList());
        var priority = patchType.GetCustomAttribute<HarmonyPriority>(false)?.info.priority ?? Priority.Normal;
        var before = patchType.GetCustomAttribute<HarmonyBefore>(false)?.info.before;
        var after = patchType.GetCustomAttribute<HarmonyAfter>(false)?.info.after;
        var callbacks = new Dictionary<MethodBase, List<(Stage Stage, HookCallback Callback)>>();
        MethodBase[] sharedTargets = null;
        foreach (var method in methods)
        {
            var patches = method.GetCustomAttributes<HarmonyPatch>(false).ToArray();
            if (classPatches.Length == 0 && patches.Length == 0) continue;
            foreach (var stage in CallbackStages(method))
            {
                MethodBase[] targets;
                if (patches.Length == 0)
                {
                    targets = sharedTargets ?? (sharedTargets = ResolveTargets(patchType, classTarget, methods));
                }
                else
                {
                    var target = HarmonyMethod.Merge(new[] { classTarget }.Concat(patches.Select(patch => patch.info)).ToList());
                    targets = ResolveTargets(patchType, target, methods);
                }

                var callback = FindCallback(method, stage, ownerId,
                    method.GetCustomAttribute<HarmonyPriority>(false)?.info.priority ?? priority,
                    method.GetCustomAttribute<HarmonyBefore>(false)?.info.before ?? before,
                    method.GetCustomAttribute<HarmonyAfter>(false)?.info.after ?? after, Harmony.DEBUG);
                foreach (var target in targets)
                {
                    ValidateTarget(target);
                    if (!callbacks.TryGetValue(target, out var entries))
                        callbacks.Add(target, entries = new List<(Stage, HookCallback)>());
                    entries.Add((stage, callback));
                }
            }
        }

        foreach (var group in callbacks)
        {
            var existing = StaticModHooks.GetPatchSnapshot(group.Key).Where(patch => patch.Owner == owner).ToArray();
            var pending = group.Value.Where(entry => !existing.Any(patch =>
                patch.Stage == entry.Stage && patch.Method == entry.Callback.Method)).ToArray();
            ValidateState(existing.Select(patch => (patch.Stage, patch.Method))
                .Concat(pending.Select(entry => (entry.Stage, entry.Callback.Method))));
            foreach (var entry in pending)
                subscriptions.Add(StaticModHooks.Register(owner, group.Key,
                    prefix: entry.Stage == Stage.Prefix ? entry.Callback : null,
                    postfix: entry.Stage == Stage.Postfix ? entry.Callback : null,
                    finalizer: entry.Stage == Stage.Finalizer ? entry.Callback : null));
        }
    }

    private static IEnumerable<Stage> CallbackStages(MethodInfo method)
    {
        if (method.Name == "Prefix" || method.IsDefined(typeof(HarmonyPrefix), false)) yield return Stage.Prefix;
        if (method.Name == "Postfix" || method.IsDefined(typeof(HarmonyPostfix), false)) yield return Stage.Postfix;
        if (method.Name == "Finalizer" || method.IsDefined(typeof(HarmonyFinalizer), false)) yield return Stage.Finalizer;
    }

    private static MethodBase[] ResolveTargets(Type patchType, HarmonyMethod patch, MethodInfo[] methods)
    {
        var single = FindPatchMethod(methods, "TargetMethod", typeof(HarmonyTargetMethod));
        var multiple = FindPatchMethod(methods, "TargetMethods", typeof(HarmonyTargetMethods));
        if (single == null && multiple == null && patch.declaringType != null)
        {
            var target = ResolveNamedTarget(patch);
            if (target != null) return new[] { target };
            throw new NotSupportedException("Missing Harmony target: " + patch.declaringType + "." + patch.methodName);
        }
        if (patch.declaringType != null || patch.methodName != null || patch.methodType != null ||
            patch.argumentTypes != null || (single == null) == (multiple == null))
            throw new NotSupportedException("Expected a named target or one target factory on " + patchType.FullName);
        if (single != null)
        {
            ValidateFactory(single, typeof(MethodBase));
            return new[] { (MethodBase)single.Invoke(null, null) };
        }
        ValidateFactory(multiple, typeof(IEnumerable<MethodBase>));
        var selected = (IEnumerable<MethodBase>)multiple.Invoke(null, null);
        if (selected == null) throw new NotSupportedException("Null Harmony target list from " + multiple);
        return selected.Distinct().ToArray();
    }

    private static MethodBase ResolveNamedTarget(HarmonyMethod patch)
    {
        var type = patch.declaringType;
        var name = patch.methodName;
        var args = patch.argumentTypes;
        var kind = patch.methodType ?? MethodType.Normal;
        switch (kind)
        {
            case MethodType.Constructor: return AccessTools.Constructor(type, args);
            case MethodType.StaticConstructor: return type.TypeInitializer;
            case MethodType.Getter:
            case MethodType.Setter:
                if (string.IsNullOrEmpty(name)) return null;
                var property = args == null ? AccessTools.DeclaredProperty(type, name) :
                    type.GetProperty(name, DeclaredMembers, null, null, args, null);
                return kind == MethodType.Getter ? property?.GetGetMethod(true) : property?.GetSetMethod(true);
            case MethodType.EventAdd: return type.GetEvent(name, DeclaredMembers)?.GetAddMethod(true);
            case MethodType.EventRemove: return type.GetEvent(name, DeclaredMembers)?.GetRemoveMethod(true);
            case MethodType.Finalizer: return AccessTools.DeclaredMethod(type, "Finalize", Type.EmptyTypes);
            case MethodType.Enumerator:
            case MethodType.Async:
                var method = AccessTools.DeclaredMethod(type, name, args);
                var machine = kind == MethodType.Async
                    ? (StateMachineAttribute)method?.GetCustomAttribute<AsyncStateMachineAttribute>()
                    : method?.GetCustomAttribute<IteratorStateMachineAttribute>();
                return machine?.StateMachineType.GetMethods(DeclaredMembers).SingleOrDefault(candidate =>
                    candidate.Name == "MoveNext" || candidate.Name.EndsWith(".MoveNext", StringComparison.Ordinal));
            case MethodType.Normal: return AccessTools.DeclaredMethod(type, name, args);
            default:
                if (kind >= MethodType.OperatorImplicit && kind <= MethodType.OperatorComma)
                    return AccessTools.DeclaredMethod(type, "op_" + kind.ToString().Substring("Operator".Length), args);
                throw new NotSupportedException("Unsupported Harmony method type: " + kind);
        }
    }

    private static void ValidateTarget(MethodBase target)
    {
        if (target?.DeclaringType?.Assembly != typeof(IMod).Assembly ||
            target.DeclaringType.IsDefined(typeof(ModRestrictedAttribute), false) ||
            target.IsDefined(typeof(ModRestrictedAttribute), false))
            throw new NotSupportedException("Expected an unrestricted game method: " + target);
    }

    private static void ValidateFactory(MethodInfo method, Type resultType)
    {
        if (!method.IsStatic || method.ContainsGenericParameters || method.GetParameters().Length != 0 ||
            !resultType.IsAssignableFrom(method.ReturnType))
            throw new NotSupportedException("Unsupported Harmony factory signature: " + method);
    }

    private static MethodInfo FindPatchMethod(MethodInfo[] methods, string name, Type marker)
    {
        var candidates = methods.Where(m => m.Name == name || m.IsDefined(marker, false)).ToArray();
        if (candidates.Length == 0) return null;
        if (candidates.Length != 1)
            throw new NotSupportedException("Expected one " + name + " in " + methods[0].DeclaringType);
        return candidates[0];
    }

    private static HookCallback FindCallback(MethodInfo method, Stage stage, string ownerId,
        int priority, string[] before, string[] after, bool debug)
    {
        // The dispatcher checks accepted injections against the exact target signature.
        foreach (var p in method.GetParameters())
            if (p.Name != "__result" && p.Name != "__instance" && p.Name != "__runOriginal" &&
                p.Name != "__originalMethod" && !(p.Name == "__exception" && stage == Stage.Finalizer) &&
                !p.Name.StartsWith("___", StringComparison.Ordinal) &&
                !(p.Name == "__args" && p.ParameterType == typeof(object[])) &&
                p.Name != "__state" && p.Name.StartsWith("__", StringComparison.Ordinal) &&
                !int.TryParse(p.Name.Substring(2), out _))
                throw new NotSupportedException("Unsupported Harmony callback parameter: " + method + " " + p.Name);
        return new HookCallback(method, priority, ownerId, before, after, debug);
    }

    private static void ValidateState(IEnumerable<(Stage Stage, MethodInfo Method)> callbacks)
    {
        foreach (var group in callbacks.GroupBy(callback => callback.Method.DeclaringType))
        {
            var state = group.Select(callback => (callback.Stage,
                Parameter: callback.Method.GetParameters().SingleOrDefault(p => p.Name == "__state")))
                .Where(callback => callback.Parameter != null).ToArray();
            var writers = state.Where(callback => callback.Stage == Stage.Prefix).Select(callback => callback.Parameter).ToArray();
            if (writers.Any(writer => !writer.IsOut || !writer.ParameterType.IsByRef) ||
                state.Where(callback => callback.Stage != Stage.Prefix).Any(callback =>
                    callback.Parameter.ParameterType.IsByRef || writers.Length == 0 ||
                    writers.Any(writer => writer.ParameterType.GetElementType() != callback.Parameter.ParameterType)))
                throw new NotSupportedException("Incompatible Harmony __state on " + group.Key);
        }
    }

    internal static void Remove(LoadedMod mod)
    {
        lock (Gate)
        {
            if (mod.Assembly == null || !Scopes.TryGetValue(mod.Assembly, out var scope)) return;
            Scopes.Remove(mod.Assembly);
            foreach (var id in scope.Owners) StaticModHooks.RemoveOwner(scope.Key(id));
        }
    }
}
#endif
