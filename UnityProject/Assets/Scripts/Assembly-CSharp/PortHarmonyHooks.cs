#if PROSTO_INTERP
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Runtime.Serialization;
using System.Text.RegularExpressions;
using System.Threading;
using DseCecil;
using HarmonyLib;
using ProbablyStolen.Port.Mods;
using Cil = DseCecil.Cil;
using Emit = System.Reflection.Emit;
using CallSite = DseCecil.CallSite;
using Stage = ProbablyStolen.Port.Mods.StaticModHooks.Stage;

internal static class PortHarmonyHooks
{
    private const string AssemblyName = "0Harmony";
    private const BindingFlags DeclaredMembers = BindingFlags.Public | BindingFlags.NonPublic |
        BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly;
    private static readonly Regex OrdinalLambdaName = new Regex(@"^<([^>]+)>b__\d+_(\d+)$");

    private static readonly Type[] ApiTypes =
    {
        typeof(Harmony), typeof(HarmonyMethod), typeof(HarmonyAttribute), typeof(HarmonyPatch),
        typeof(HarmonyPriority), typeof(HarmonyPrepare), typeof(HarmonyPrefix), typeof(HarmonyPostfix),
        typeof(HarmonyFinalizer), typeof(HarmonyTargetMethod), typeof(HarmonyTargetMethods),
        typeof(HarmonyBefore), typeof(HarmonyAfter), typeof(AccessTools), typeof(MethodType),
        typeof(ArgumentType), typeof(HarmonyPatchType), typeof(HarmonyReversePatchType), typeof(Priority),
        typeof(Patch), typeof(Patches), typeof(AccessTools.FieldRef<,>), typeof(AccessTools.FieldRef<>),
        typeof(HarmonyTranspiler), typeof(CodeInstruction), typeof(CodeInstructionExtensions),
        typeof(ExceptionBlock), typeof(ExceptionBlockType), typeof(Transpilers),
        typeof(PatchClassProcessor), typeof(PatchProcessor), typeof(Traverse), typeof(Traverse<>),
        typeof(CodeMatcher), typeof(CodeMatcher.ErrorHandler), typeof(CodeMatch), typeof(HarmonyPatchCategory), typeof(HarmonyPatchAll),
        typeof(HarmonyCleanup), typeof(HarmonyDebug), typeof(HarmonyArgument), typeof(HarmonyDelegate),
        typeof(HarmonyReversePatch), typeof(MethodDispatchType), typeof(SymbolExtensions),
        typeof(GeneralExtensions), typeof(HarmonyLib.CollectionExtensions), typeof(FileLog)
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
        var markerType = typeof(StaticHookTargetAttribute);
        string runtimeName = markerType.Assembly.GetName().Name;
        foreach (var type in module.GetTypeReferences())
        {
            // Only the loader can assign external hook slots. A declared slot could alias an existing target.
            if (type.FullName == markerType.FullName &&
                string.Equals(type.Scope?.Name, runtimeName, StringComparison.OrdinalIgnoreCase))
                throw new NotSupportedException("External Harmony images cannot declare woven hook slots.");
            if (type.Scope?.Name == AssemblyName && !SupportedTypes.Contains(type.FullName))
                throw new NotSupportedException("Unsupported Harmony type: " + type.FullName);
        }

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
                manual |= declaringType == typeof(Harmony).FullName &&
                    (member.Name == nameof(Harmony.PatchAll) || member.Name == nameof(Harmony.PatchAllUncategorized));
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
        internal readonly Assembly Assembly;
        internal readonly string ModId;
        private readonly string prefix;

        internal PatchScope(Assembly assembly, string modId)
        {
            Assembly = assembly;
            ModId = modId;
            prefix = "external-harmony:" + modId.Length + ":" + modId + ":" + (++scopeSequence) + ":";
        }

        internal string Key(string id) => prefix + id;
    }

    private static readonly object Gate = new object();
    private static readonly Dictionary<Assembly, PatchScope> Scopes = new Dictionary<Assembly, PatchScope>();
    private static long scopeSequence;
    private static bool compilingTranspilers;

    internal static Func<Assembly, byte[]> SourceAssemblyProvider
    {
        get => PortTranspilerEngine.SourceAssemblyProvider;
        set => PortTranspilerEngine.SourceAssemblyProvider = value;
    }

    static PortHarmonyHooks()
    {
        AccessTools.FieldRefResolver = StaticModHooks.ResolveFieldRefAccessor;
        AccessTools.StaticFieldRefResolver = ResolveStaticFieldRefAccessor;
        Harmony.PatchAssembly = PatchFromMod;
        Harmony.ProcessClass = ProcessClass;
        Harmony.ProcessCategory = ProcessCategory;
        Harmony.PatchSingle = PatchSingle;
        Harmony.UnpatchSingleByType = UnpatchByType;
        Harmony.UnpatchSingleByMethod = UnpatchByMethod;
        Harmony.RemovePatches = UnpatchFromMod;
        Harmony.QueryPatches = PatchedMethods;
        Harmony.QueryPatchInfo = GetPatchInfo;
        Harmony.QueryAllPatchedMethods = StaticModHooks.GetPatchedMethods;
        PatchProcessor.ReadInstructions = ReadInstructions;
        CodeMatcher.DefineLabelBackend = PortIlInspectionShim.DefineLabel;
        CodeMatcher.DeclareLocalBackend = PortIlInspectionShim.DeclareLocal;
    }

    private static MethodInfo ResolveStaticFieldRefAccessor(FieldInfo field, Type fieldType)
    {
        var declaring = field.DeclaringType;
        if (!field.IsStatic || field.IsInitOnly || field.IsLiteral || field.FieldType != fieldType ||
            declaring == null || IsRestricted(field))
            throw new NotSupportedException("Unsupported static FieldRef field: " + field);

        for (var enclosing = declaring; enclosing != null; enclosing = enclosing.DeclaringType)
            if (IsRestricted(enclosing))
                throw new NotSupportedException("Restricted static FieldRef type: " + enclosing);

        foreach (var accessor in declaring.GetMethods(DeclaredMembers))
        {
            if (accessor.IsPublic && accessor.IsStatic && !accessor.ContainsGenericParameters &&
                accessor.ReturnType.IsByRef && accessor.ReturnType.GetElementType() == fieldType &&
                accessor.GetParameters().Length == 0 &&
                accessor.GetCustomAttribute<PortFieldRefAccessorAttribute>(false)?.FieldName == field.Name)
                return accessor;
        }
        throw new NotSupportedException("No build-time static FieldRef accessor for " + field);

        bool IsRestricted(MemberInfo member) => member.GetCustomAttributesData().Any(attribute =>
            attribute.AttributeType.FullName == "ModRestrictedAttribute");
    }

    internal static void Register(LoadedMod mod)
    {
        if (!mod.Assembly.GetReferencedAssemblies().Any(a => a.Name == AssemblyName)) return;
        lock (Gate)
        {
            EnsureCanMutate();
            if (Scopes.ContainsKey(mod.Assembly)) return;
            var scope = new PatchScope(mod.Assembly, mod.Manifest.ID);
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
        lock (Gate)
        {
            var effectiveCaller = ResolveEffectiveCaller(caller, id, targetAssembly);
            PortInterpretedMods.Trace($"PatchAll {id}: caller={caller?.GetName().Name}, effectiveCaller={effectiveCaller?.GetName().Name}, target={targetAssembly?.GetName().Name}");
            if (effectiveCaller != targetAssembly)
                throw new UnauthorizedAccessException("Harmony can only register patches from the calling mod.");
            PatchAll(RequireScope(effectiveCaller), targetAssembly, id);
        }
    }

    private static List<MethodInfo> ProcessClass(Assembly caller, Harmony instance, Type patchType,
        bool allowUnannotatedType, bool remove)
    {
        lock (Gate)
        {
            caller = ResolveEffectiveCaller(caller, instance.Id, patchType.Assembly);
            var scope = RequirePatchAssembly(caller, patchType.Assembly);
            if (remove)
            {
                RemoveClasses(scope, instance.Id, new HashSet<Type> { patchType });
                return null;
            }
            return RegisterClasses(scope, instance.Id, new[] { patchType }, instance, allowUnannotatedType);
        }
    }

    private static void ProcessCategory(Assembly caller, Harmony instance, Assembly assembly, string category, bool remove)
    {
        lock (Gate)
        {
            caller = ResolveEffectiveCaller(caller, instance.Id, assembly);
            var scope = RequirePatchAssembly(caller, assembly);
            var types = assembly.GetTypes().Where(type =>
                string.Equals(type.GetCustomAttribute<HarmonyPatchCategory>(false)?.info.category ?? string.Empty,
                    category, StringComparison.Ordinal));
            if (remove)
                RemoveClasses(scope, instance.Id, new HashSet<Type>(types));
            else
                RegisterClasses(scope, instance.Id, types, instance);
        }
    }

    private static PatchScope RequirePatchAssembly(Assembly caller, Assembly assembly)
    {
        if (caller != assembly)
            throw new UnauthorizedAccessException("Harmony can only process patch classes from the calling mod.");
        return RequireScope(caller);
    }

    private static void RemoveClasses(PatchScope scope, string id, HashSet<Type> types)
    {
        if (OwnedIds(scope, id).Length == 0) return;
        var owner = scope.Key(id);
        var matches = StaticModHooks.GetPatchedMethods().SelectMany(target => StaticModHooks.GetPatchSnapshot(target)
            .Where(Matches).Select(patch => (Target: target, patch.Method))).Distinct().ToArray();
        if (matches.Length == 0) return;
        RemoveCallbacks(matches.Select(match => match.Target).Distinct(), Matches, () =>
        {
            foreach (var match in matches)
                StaticModHooks.Remove(owner, match.Target, match.Method);
        });
        scope.PatchedAssemblies.Remove(id);

        bool Matches(StaticModHooks.PatchSnapshot patch) =>
            patch.Owner == owner && types.Contains(patch.Method.DeclaringType);
    }

    private static MethodInfo PatchSingle(Assembly caller, string id, MethodBase target, HarmonyMethod prefix,
        HarmonyMethod postfix, HarmonyMethod transpiler, HarmonyMethod finalizer)
    {
        lock (Gate)
        {
            var hint = prefix?.method?.DeclaringType?.Assembly ?? postfix?.method?.DeclaringType?.Assembly ??
                transpiler?.method?.DeclaringType?.Assembly ?? finalizer?.method?.DeclaringType?.Assembly;
            caller = ResolveEffectiveCaller(caller, id, hint);
            var scope = RequireScope(caller);
            ValidateTarget(target, caller);
            if (prefix != null || postfix != null || transpiler != null || finalizer != null)
            {
                var owner = scope.Key(id);
                var pending = new List<(MethodBase Target, Stage Stage, HookCallback Callback)>();
                Add(prefix, Stage.Prefix);
                Add(postfix, Stage.Postfix);
                Add(transpiler, Stage.Transpiler);
                Add(finalizer, Stage.Finalizer);
                RegisterCallbacks(owner, pending);
                scope.Owners.Add(id);

                void Add(HarmonyMethod descriptor, Stage stage)
                {
                    var callback = ManualCallback(caller, id, target, descriptor, stage);
                    if (callback != null) pending.Add((target, stage, callback));
                }
            }

            // The build-time wrapper is the callable replacement for this backend.
            return target as MethodInfo;
        }
    }

    private static HookCallback ManualCallback(Assembly caller, string owner, MethodBase target, HarmonyMethod descriptor, Stage stage)
    {
        if (descriptor == null) return null;
        var method = descriptor.method;
        if (method?.DeclaringType?.Assembly != caller)
            throw new UnauthorizedAccessException("Harmony callbacks must be static methods declared by the calling mod.");
        return FindCallback(target, method, stage, owner,
            descriptor.priority == -1 ? Priority.Normal : descriptor.priority,
            descriptor.before, descriptor.after, descriptor.debug ?? Harmony.DEBUG);
    }

    private static void UnpatchByType(Assembly caller, string id, MethodBase target, HarmonyPatchType type, string harmonyId)
    {
        if (target == null) throw new ArgumentNullException(nameof(target));
        lock (Gate)
        {
            var scope = RequireScope(ResolveEffectiveCaller(caller, id));
            Stage stage;
            switch (type)
            {
                case HarmonyPatchType.All: stage = Stage.All; break;
                case HarmonyPatchType.Prefix: stage = Stage.Prefix; break;
                case HarmonyPatchType.Postfix: stage = Stage.Postfix; break;
                case HarmonyPatchType.Finalizer: stage = Stage.Finalizer; break;
                case HarmonyPatchType.Transpiler: stage = Stage.Transpiler; break;
                case HarmonyPatchType.ReversePatch: stage = Stage.ReversePatch; break;
                case HarmonyPatchType.InnerPrefix:
                case HarmonyPatchType.InnerPostfix: return;
                default: throw new ArgumentOutOfRangeException(nameof(type));
            }
            var owners = OwnedIds(scope, harmonyId ?? id);
            var keys = new HashSet<string>(owners.Select(scope.Key));
            RemoveCallbacks(new[] { target }, patch => keys.Contains(patch.Owner) &&
                (stage == Stage.All || stage == patch.Stage), () =>
            {
                foreach (var key in keys) StaticModHooks.Remove(key, target, stage);
            });
            foreach (var owner in owners) scope.PatchedAssemblies.Remove(owner);
        }
    }

    private static void UnpatchByMethod(Assembly caller, MethodBase target, MethodInfo patch)
    {
        if (target == null) throw new ArgumentNullException(nameof(target));
        if (patch == null) throw new ArgumentNullException(nameof(patch));
        lock (Gate)
        {
            var scope = RequireScope(ResolveEffectiveCaller(caller, hint: patch.DeclaringType?.Assembly));
            var owners = OwnedIds(scope, "*");
            var keys = new HashSet<string>(owners.Select(scope.Key));
            RemoveCallbacks(new[] { target }, entry => keys.Contains(entry.Owner) && entry.Method.Equals(patch), () =>
            {
                foreach (var key in keys) StaticModHooks.Remove(key, target, patch);
            });
            foreach (var owner in owners) scope.PatchedAssemblies.Remove(owner);
        }
    }

    private static void UnpatchFromMod(Assembly caller, string id)
    {
        lock (Gate)
        {
            var scope = RequireScope(ResolveEffectiveCaller(caller, id));
            if (!string.IsNullOrEmpty(id) && id != "*" && !scope.Owners.Contains(id) &&
                Scopes.Values.Any(other => other != scope && other.Owners.Contains(id)))
                throw new UnauthorizedAccessException("Harmony cannot remove patches owned by another mod.");
            var owners = OwnedIds(scope, id ?? "*");
            RemoveOwners(scope, owners);
            foreach (var owner in owners)
            {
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
            var key = RequireScope(ResolveEffectiveCaller(caller, id)).Key(id);
            return StaticModHooks.GetPatchedMethods()
                .Where(target => StaticModHooks.GetPatchSnapshot(target).Any(patch => patch.Owner == key)).ToArray();
        }
    }

    private static Patches GetPatchInfo(MethodBase target)
    {
        if (target == null) throw new ArgumentNullException(nameof(target));
        var snapshot = StaticModHooks.GetPatchSnapshot(target);
        if (snapshot.Count == 0) return null;
        return new Patches(ForStage(Stage.Prefix), ForStage(Stage.Postfix), ForStage(Stage.Transpiler),
            ForStage(Stage.Finalizer), null, null);

        Patch[] ForStage(Stage stage) => snapshot.Where(p => p.Stage == stage)
            .Select(p => new Patch(p.Method, unchecked((int)(p.Sequence - 1)), p.OwnerId, p.Priority,
                p.Before.ToArray(), p.After.ToArray(), p.Debug)).ToArray();
    }

    // Call under Gate so stack candidates and owner IDs are checked against the live scopes.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static Assembly ResolveEffectiveCaller(Assembly caller, string id = null, Assembly hint = null)
    {
        if (caller != null && Scopes.ContainsKey(caller)) return caller;

        var frames = new System.Diagnostics.StackTrace(1, false).GetFrames();
        if (frames != null)
        {
            foreach (var frame in frames)
            {
                var assembly = frame.GetMethod()?.DeclaringType?.Assembly;
                if (assembly != null && Scopes.ContainsKey(assembly)) return assembly;
            }
        }

#if UNITY_IOS || UNITY_EDITOR
        string stackModId = PortInterpretedMods.TryGetModIdFromStackTrace(UnityEngine.StackTraceUtility.ExtractStackTrace());
        if (!string.IsNullOrEmpty(stackModId))
        {
            foreach (var entry in Scopes)
                if (string.Equals(entry.Value.ModId, stackModId, StringComparison.Ordinal))
                    return entry.Key;
        }

#endif
        if (hint != null && Scopes.ContainsKey(hint)) return hint;
        if (string.IsNullOrEmpty(id)) return caller;

        Assembly owner = null;
        foreach (var entry in Scopes)
        {
            if (!entry.Value.Owners.Contains(id)) continue;
            if (owner != null) return caller;
            owner = entry.Key;
        }
        return owner ?? caller;
    }

    private static PatchScope RequireScope(Assembly assembly)
    {
        if (assembly != null && Scopes.TryGetValue(assembly, out var scope)) return scope;
        throw new UnauthorizedAccessException("Harmony caller is not an enabled external mod.");
    }

    private static void PatchAll(PatchScope scope, Assembly assembly, string ownerId)
    {
        EnsureCanMutate();
        if (scope.PatchedAssemblies.Contains(ownerId)) return;
        if (RegisterClasses(scope, ownerId, assembly.GetTypes(), new Harmony(ownerId)) != null)
            scope.PatchedAssemblies.Add(ownerId);
    }

    private static List<MethodInfo> RegisterClasses(PatchScope scope, string ownerId, IEnumerable<Type> types,
        Harmony instance, bool allowUnannotatedType = false)
    {
        EnsureCanMutate();
        if (!scope.Registering.Add(ownerId)) return null;
        var owner = scope.Key(ownerId);
        var pending = new List<(MethodBase Target, Stage Stage, HookCallback Callback)>();
        var reverseBodies = new Dictionary<MethodBase, Func<object, object[], object>>();
        var targets = new HashSet<MethodBase>();
        try
        {
            foreach (var type in types)
                CollectPatch(scope.Assembly, owner, instance, type, allowUnannotatedType, pending, reverseBodies, targets);
            RegisterCallbacks(owner, pending, reverseBodies);
            scope.Owners.Add(ownerId);
            PortInterpretedMods.Trace($"Harmony {ownerId}: registered {pending.Count} callbacks");
            return targets.Select(target => target as MethodInfo).ToList();
        }
        finally
        {
            scope.Registering.Remove(ownerId);
        }
    }

    private static void CollectPatch(Assembly caller, string owner, Harmony instance, Type patchType, bool allowUnannotatedType,
        List<(MethodBase Target, Stage Stage, HookCallback Callback)> registration,
        Dictionary<MethodBase, Func<object, object[], object>> reverseBodies, HashSet<MethodBase> targets)
    {
        var classPatches = patchType.GetCustomAttributes<HarmonyPatch>(false).ToArray();
        var methods = patchType.GetMethods(DeclaredMembers);
        bool patchAll = patchType.IsDefined(typeof(HarmonyPatchAll), false);
        var classReverseAttr = patchType.GetCustomAttribute<HarmonyReversePatch>(false);
        bool classReversePatch = classReverseAttr != null;
        bool classAnnotated = classPatches.Length != 0 || patchAll ||
            patchType.IsDefined(typeof(HarmonyPatchCategory), false) ||
            classReversePatch;
        if (!allowUnannotatedType && !classAnnotated &&
            !methods.Any(method => method.IsDefined(typeof(HarmonyPatch), false) ||
                method.IsDefined(typeof(HarmonyReversePatch), false))) return;

        var cleanup = FindPatchMethod(methods, "Cleanup", typeof(HarmonyCleanup));
        if (cleanup == null)
        {
            CollectClassCallbacks();
            return;
        }

        var cleanupParameters = cleanup.GetParameters();
        if (!cleanup.IsStatic || cleanup.ContainsGenericParameters ||
            (cleanup.ReturnType != typeof(void) && cleanup.ReturnType != typeof(Exception)) ||
            cleanupParameters.Any(parameter => parameter.ParameterType != typeof(Harmony) &&
                parameter.ParameterType != typeof(Exception) && parameter.ParameterType != typeof(MethodBase)))
            throw new NotSupportedException("Unsupported Harmony cleanup signature: " + cleanup);
        Exception failure = null;
        try
        {
            CollectClassCallbacks();
        }
        catch (Exception exception)
        {
            failure = exception;
        }
        var cleanupArgs = cleanupParameters.Select(parameter => parameter.ParameterType == typeof(Harmony)
            ? (object)instance : parameter.ParameterType == typeof(Exception) ? failure : null).ToArray();
        var cleanupResult = cleanup.Invoke(null, cleanupArgs);
        if (cleanup.ReturnType == typeof(Exception)) failure = (Exception)cleanupResult;
        if (failure != null) ExceptionDispatchInfo.Capture(failure).Throw();

        void CollectClassCallbacks()
        {
            if (methods.Any(method => method.Name == "ILManipulator"))
                throw new NotSupportedException("Unsupported Harmony convention: " + patchType.FullName + ".ILManipulator");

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
            var debug = patchType.GetCustomAttribute<HarmonyDebug>(false)?.info.debug ?? Harmony.DEBUG;
            var callbacks = new Dictionary<MethodBase, List<(Stage Stage, HookCallback Callback)>>();
            MethodBase[] sharedTargets = null;
            foreach (var method in methods)
            {
                var patches = method.GetCustomAttributes<HarmonyPatch>(false).ToArray();
                var methodReverseAttr = method.GetCustomAttribute<HarmonyReversePatch>(false);
                if (methodReverseAttr != null || (classReversePatch && IsReversePatchStub(method)))
                {
                    var targetInfo = patches.Length == 0 ? classTarget : HarmonyMethod.Merge(new[] { classTarget }
                        .Concat(patches.Select(patch => patch.info)).ToList());
                    var originals = patches.Length == 0
                        ? sharedTargets ?? (sharedTargets = ResolveTargets(patchType, targetInfo, methods, patchAll))
                        : ResolveTargets(patchType, targetInfo, methods, patchAll);
                    if (originals.Length != 1)
                        throw new NotSupportedException("HarmonyReversePatch stub " + method.DeclaringType + "." + method.Name +
                            " must resolve to exactly 1 target method (found " + originals.Length + ").");
                    var target = originals[0];
                    ValidateTarget(target, caller);
                    if (!method.IsStatic || method.ContainsGenericParameters)
                        throw new NotSupportedException("HarmonyReversePatch stub must be a closed static method: " + method);
                    if (!method.IsDefined(typeof(StaticHookTargetAttribute), false))
                        throw new NotSupportedException("HarmonyReversePatch stub was not woven: " + method.DeclaringType + "." + method.Name);
                    var reverseType = methodReverseAttr?.info.reversePatchType ??
                        classReverseAttr?.info.reversePatchType ?? HarmonyReversePatchType.Original;
                    var reverseTranspiler = FindReversePatchTranspiler(methods, method, classReversePatch);
                    var reverseBody = BuildReversePatchBody(target, method, reverseType, reverseTranspiler);
                    targets.Add(method);
                    var existingReverse = StaticModHooks.GetPatchSnapshot(method).Where(patch => patch.Owner == owner).ToArray();
                    if (!existingReverse.Any(patch => patch.Stage == Stage.ReversePatch && patch.Method == method))
                    {
                        var callback = new HookCallback(method,
                            method.GetCustomAttribute<HarmonyPriority>(false)?.info.priority ?? priority,
                            instance.Id,
                            method.GetCustomAttribute<HarmonyBefore>(false)?.info.before ?? before,
                            method.GetCustomAttribute<HarmonyAfter>(false)?.info.after ?? after,
                            method.GetCustomAttribute<HarmonyDebug>(false)?.info.debug ?? debug);
                        registration.Add((method, Stage.ReversePatch, callback));
                        reverseBodies[method] = reverseBody;
                    }
                    continue;
                }
                if (!classAnnotated && !allowUnannotatedType && patches.Length == 0) continue;
                foreach (var stage in CallbackStages(method))
                {
                    if (classReversePatch && stage == Stage.Transpiler) continue;
                    var targetInfo = patches.Length == 0 ? classTarget : HarmonyMethod.Merge(new[] { classTarget }
                        .Concat(patches.Select(patch => patch.info)).ToList());
                    var originals = patches.Length == 0
                        ? sharedTargets ?? (sharedTargets = ResolveTargets(patchType, targetInfo, methods, patchAll))
                        : ResolveTargets(patchType, targetInfo, methods, patchAll);
                    foreach (var target in originals)
                    {
                        ValidateTarget(target, caller);
                        var callback = FindCallback(target, method, stage, instance.Id,
                            method.GetCustomAttribute<HarmonyPriority>(false)?.info.priority ?? priority,
                            method.GetCustomAttribute<HarmonyBefore>(false)?.info.before ?? before,
                            method.GetCustomAttribute<HarmonyAfter>(false)?.info.after ?? after,
                            method.GetCustomAttribute<HarmonyDebug>(false)?.info.debug ?? debug);
                        if (!callbacks.TryGetValue(target, out var entries))
                            callbacks.Add(target, entries = new List<(Stage, HookCallback)>());
                        entries.Add((stage, callback));
                    }
                }
            }

            foreach (var group in callbacks)
            {
                targets.Add(group.Key);
                var existing = StaticModHooks.GetPatchSnapshot(group.Key).Where(patch => patch.Owner == owner).ToArray();
                foreach (var entry in group.Value)
                    if (!existing.Any(patch => patch.Stage == entry.Stage && patch.Method == entry.Callback.Method))
                        registration.Add((group.Key, entry.Stage, entry.Callback));
            }
        }
    }

    private static bool IsReversePatchStub(MethodInfo method) =>
        method.IsStatic && !method.IsConstructor &&
        !method.Name.StartsWith("<", StringComparison.Ordinal) &&
        !CallbackStages(method).Any() &&
        method.Name != "Prepare" && method.Name != "Cleanup" &&
        method.Name != "TargetMethod" && method.Name != "TargetMethods" &&
        method.Name != "ILManipulator" &&
        !method.IsDefined(typeof(HarmonyPrepare), false) &&
        !method.IsDefined(typeof(HarmonyCleanup), false) &&
        !method.IsDefined(typeof(HarmonyTargetMethod), false) &&
        !method.IsDefined(typeof(HarmonyTargetMethods), false);

    private static MethodInfo FindReversePatchTranspiler(MethodInfo[] methods, MethodInfo stub, bool classReversePatch)
    {
        var prefix = "<" + stub.Name + ">";
        var localTranspiler = methods.FirstOrDefault(method =>
            method.IsStatic &&
            method.Name.StartsWith(prefix, StringComparison.Ordinal) &&
            method.Name.IndexOf("g__Transpiler", StringComparison.Ordinal) >= 0);
        if (localTranspiler != null) return localTranspiler;
        return classReversePatch ? FindPatchMethod(methods, "Transpiler", typeof(HarmonyTranspiler)) : null;
    }

    private static Func<object, object[], object> BuildReversePatchBody(MethodBase target, MethodInfo stub,
        HarmonyReversePatchType reverseType, MethodInfo reverseTranspiler)
    {
        if (reverseTranspiler != null)
        {
            StaticModHooks.EnsureTranspilerTarget(target);
            var transpilers = new List<MethodInfo>();
            if (reverseType == HarmonyReversePatchType.Snapshot)
            {
                var existing = StaticModHooks.GetPatchSnapshot(target)
                    .Where(patch => patch.Stage == Stage.Transpiler)
                    .OrderByDescending(patch => patch.Priority)
                    .ThenBy(patch => patch.Sequence)
                    .ToList();
                while (existing.Count != 0)
                {
                    int next = existing.FindIndex(patch => !existing.Any(other => other.OwnerId != patch.OwnerId &&
                        (other.Before.Contains(patch.OwnerId) || patch.After.Contains(other.OwnerId))));
                    if (next < 0) next = 0;
                    transpilers.Add(existing[next].Method);
                    existing.RemoveAt(next);
                }
            }
            transpilers.Add(reverseTranspiler);
            compilingTranspilers = true;
            try { return PortTranspilerEngine.Compile(target, transpilers, stub); }
            finally { compilingTranspilers = false; }
        }

        bool isInstance = !target.IsStatic;
        int offset = isInstance ? 1 : 0;
        var stubParams = stub.GetParameters();
        var targetParams = target.GetParameters();
        if (stubParams.Length != targetParams.Length + offset)
            throw new NotSupportedException("HarmonyReversePatch stub " + stub.DeclaringType + "." + stub.Name +
                " parameter count (" + stubParams.Length + ") does not match target " +
                target.DeclaringType + "." + target.Name + " (" + (targetParams.Length + offset) + ").");
        bool returnsValue = stub.ReturnType != typeof(void);
        int targetSlot = reverseType == HarmonyReversePatchType.Original
            ? (target.GetCustomAttribute<StaticHookTargetAttribute>(false)?.SlotId ?? -1)
            : -1;

        return (_, args) =>
        {
            object targetInstance = isInstance ? args[0] : null;
            object[] targetArgs;
            if (isInstance)
            {
                targetArgs = new object[targetParams.Length];
                if (targetParams.Length > 0)
                    Array.Copy(args, 1, targetArgs, 0, targetParams.Length);
            }
            else
            {
                targetArgs = args ?? Array.Empty<object>();
            }

            object returnValue;
            try
            {
                if (targetSlot >= 0)
                {
                    int previous = StaticModHooks.BeginBypassSlot(targetSlot);
                    try { returnValue = target.Invoke(targetInstance, targetArgs); }
                    finally { StaticModHooks.EndBypassSlot(previous); }
                }
                else
                {
                    returnValue = target.Invoke(targetInstance, targetArgs);
                }
            }
            catch (TargetInvocationException ex) when (ex.InnerException != null)
            {
                ExceptionDispatchInfo.Capture(ex.InnerException).Throw();
                throw;
            }
            finally
            {
                if (isInstance && targetParams.Length > 0)
                    Array.Copy(targetArgs, 0, args, 1, targetParams.Length);
            }
            return returnsValue ? returnValue : null;
        };
    }

    private static IEnumerable<Stage> CallbackStages(MethodInfo method)
    {
        if (method.Name == "Prefix" || method.IsDefined(typeof(HarmonyPrefix), false)) yield return Stage.Prefix;
        if (method.Name == "Postfix" || method.IsDefined(typeof(HarmonyPostfix), false)) yield return Stage.Postfix;
        if (method.Name == "Finalizer" || method.IsDefined(typeof(HarmonyFinalizer), false)) yield return Stage.Finalizer;
        if (method.Name == "Transpiler" || method.IsDefined(typeof(HarmonyTranspiler), false)) yield return Stage.Transpiler;
    }

    private static MethodBase[] ResolveTargets(Type patchType, HarmonyMethod patch, MethodInfo[] methods, bool patchAll)
    {
        var single = FindPatchMethod(methods, "TargetMethod", typeof(HarmonyTargetMethod));
        var multiple = FindPatchMethod(methods, "TargetMethods", typeof(HarmonyTargetMethods));
        if (patchAll)
        {
            if (patch.declaringType == null || single != null || multiple != null || patch.methodName != null ||
                patch.methodType != null || patch.argumentTypes != null)
                throw new NotSupportedException("HarmonyPatchAll requires a declaring type without a target selector: " + patchType);
            var type = patch.declaringType;
            // The load-time weaver only marks eligible methods. Exclude constructors and generated helpers.
            if (type.Assembly == patchType.Assembly)
                return type.GetMethods(DeclaredMembers).Where(method =>
                    method.IsDefined(typeof(StaticHookTargetAttribute), false)).Cast<MethodBase>().ToArray();
            return type.GetConstructors(DeclaredMembers).Cast<MethodBase>().Concat(type.GetMethods(DeclaredMembers)).ToArray();
        }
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
            case MethodType.Normal:
                return AccessTools.DeclaredMethod(type, name, args) ?? ResolveShiftedLambda(type, name, args);
            default:
                if (kind >= MethodType.OperatorImplicit && kind <= MethodType.OperatorComma)
                    return AccessTools.DeclaredMethod(type, "op_" + kind.ToString().Substring("Operator".Length), args);
                throw new NotSupportedException("Unsupported Harmony method type: " + kind);
        }
    }

    private static MethodInfo ResolveShiftedLambda(Type type, string name, Type[] args)
    {
        if (type == null || string.IsNullOrEmpty(name)) return null;
        var requested = OrdinalLambdaName.Match(name);
        if (!requested.Success) return null;
        MethodInfo result = null;
        foreach (var candidate in type.GetMethods(DeclaredMembers))
        {
            var actual = OrdinalLambdaName.Match(candidate.Name);
            if (!actual.Success || actual.Groups[1].Value != requested.Groups[1].Value ||
                actual.Groups[2].Value != requested.Groups[2].Value ||
                (args != null && !candidate.GetParameters().Select(parameter => parameter.ParameterType).SequenceEqual(args)))
                continue;
            if (result != null) return null;
            result = candidate;
        }
        return result;
    }

    private static readonly HashSet<string> WovenAssemblyNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "Assembly-CSharp", "Assembly-CSharp-firstpass", "Unity.Localization",
        "Unity.TextMeshPro", "UnityEngine.UI", "QFSW.QC", "QFSW.QC.Extras",
        "Febucci.TextAnimator.Runtime"
    };

    private static void ValidateTarget(MethodBase target, Assembly caller = null)
    {
        var declaringType = target?.DeclaringType;
        var targetAssembly = declaringType?.Assembly;
        bool selfPatch = targetAssembly != null && targetAssembly == caller;
        if (targetAssembly != null && !selfPatch && Scopes.ContainsKey(targetAssembly))
            throw new UnauthorizedAccessException("Harmony cannot patch methods in another mod.");
        if (targetAssembly == null || (!selfPatch && targetAssembly != typeof(IMod).Assembly &&
                !WovenAssemblyNames.Contains(targetAssembly.GetName().Name)) || target.ContainsGenericParameters ||
            (selfPatch && (target.IsGenericMethod || declaringType.IsGenericType)) ||
            IsModRestricted(target))
            throw UnsupportedTarget();
        for (var type = declaringType; type != null; type = type.DeclaringType)
        {
            if (IsModRestricted(type))
                throw UnsupportedTarget();
        }

        NotSupportedException UnsupportedTarget()
        {
            var description = declaringType == null
                ? target?.ToString()
                : $"{declaringType.Assembly.GetName().Name}!{declaringType.FullName}.{target.Name} ({target})";
            return new NotSupportedException("Expected an unrestricted game method or a method in the calling mod: " + description);
        }
    }

    private static bool IsModRestricted(MemberInfo member) => member.CustomAttributes.Any(attribute =>
        attribute.AttributeType.FullName == typeof(ModRestrictedAttribute).FullName);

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

    private static HookCallback FindCallback(MethodBase target, MethodInfo method, Stage stage, string ownerId,
        int priority, string[] before, string[] after, bool debug)
    {
        if (stage == Stage.Transpiler)
        {
            PortTranspilerEngine.ValidateSignature(method);
            return new HookCallback(method, priority, ownerId, before, after, debug);
        }
        // The dispatcher checks accepted injections against the exact target signature.
        foreach (var p in method.GetParameters())
            if (p.Name != "__result" && p.Name != "__instance" && p.Name != "__runOriginal" &&
                p.Name != "__originalMethod" && !(p.Name == "__exception" && stage == Stage.Finalizer) &&
                !p.Name.StartsWith("___", StringComparison.Ordinal) &&
                !(p.Name == "__args" && p.ParameterType == typeof(object[])) &&
                p.Name != "__state" && p.Name.StartsWith("__", StringComparison.Ordinal) &&
                !int.TryParse(p.Name.Substring(2), out _))
                throw new NotSupportedException("Unsupported Harmony callback parameter: " + method + " " + p.Name);
        return new HookCallback(method, priority, ownerId, before, after, debug, GetArgumentAliases(target, method));
    }

    private static string[] GetArgumentAliases(MethodBase target, MethodInfo callback)
    {
        var methodAliases = callback.GetCustomAttributes<HarmonyArgument>(false).ToArray();
        var typeAliases = callback.DeclaringType.GetCustomAttributes<HarmonyArgument>(false).ToArray();
        var parameters = callback.GetParameters();
        string[] aliases = null;
        for (int i = 0; i < parameters.Length; i++)
        {
            var parameter = parameters[i];
            if (parameter.Name.StartsWith("__", StringComparison.Ordinal)) continue;
            var alias = parameter.GetCustomAttribute<HarmonyArgument>(false) ??
                methodAliases.FirstOrDefault(candidate => candidate.NewName == parameter.Name) ??
                typeAliases.FirstOrDefault(candidate => candidate.NewName == parameter.Name);
            if (alias == null) continue;
            var original = target.GetParameters();
            int index = alias.OriginalName == null ? alias.Index : Array.FindIndex(original, p => p.Name == alias.OriginalName);
            if (index < 0 || index >= original.Length)
                throw new NotSupportedException("Missing original argument for HarmonyArgument on " + callback + ": " + parameter.Name);
            if (aliases == null) aliases = new string[parameters.Length];
            aliases[i] = "__" + index.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }
        return aliases;
    }

    private static void ValidateState(IEnumerable<(Stage Stage, MethodInfo Method)> callbacks)
    {
        foreach (var group in callbacks.Where(callback => callback.Stage != Stage.Transpiler && callback.Stage != Stage.ReversePatch)
            .GroupBy(callback => callback.Method.DeclaringType))
        {
            var state = group.Select(callback => (callback.Stage,
                Parameter: callback.Method.GetParameters().SingleOrDefault(p => p.Name == "__state")))
                .Where(callback => callback.Parameter != null).ToArray();
            var writers = state.Where(callback => callback.Stage == Stage.Prefix).Select(callback => callback.Parameter).ToArray();
            if (writers.Any(writer => !writer.ParameterType.IsByRef) ||
                state.Where(callback => callback.Stage != Stage.Prefix).Any(callback =>
                {
                    var readerType = callback.Parameter.ParameterType.IsByRef
                        ? callback.Parameter.ParameterType.GetElementType()
                        : callback.Parameter.ParameterType;
                    return writers.Any(writer => !readerType.IsAssignableFrom(writer.ParameterType.GetElementType()));
                }))
                throw new NotSupportedException("Incompatible Harmony __state on " + group.Key);
        }
    }

    private static void RegisterCallbacks(string owner,
        List<(MethodBase Target, Stage Stage, HookCallback Callback)> pending,
        Dictionary<MethodBase, Func<object, object[], object>> reverseBodies = null)
    {
        EnsureCanMutate();
        var bodies = new Dictionary<MethodBase, Func<object, object[], object>>();
        foreach (var group in pending.GroupBy(entry => entry.Target))
        {
            if (!group.Key.IsDefined(typeof(StaticHookTargetAttribute), false))
                throw new NotSupportedException("No woven callback entry: " + group.Key);
            var existing = StaticModHooks.GetPatchSnapshot(group.Key);
            ValidateState(existing.Where(patch => patch.Owner == owner).Select(patch => (patch.Stage, patch.Method))
                .Concat(group.Select(entry => (entry.Stage, entry.Callback.Method))));
            if (reverseBodies != null && reverseBodies.TryGetValue(group.Key, out var reverseBody))
            {
                bodies.Add(group.Key, reverseBody);
                continue;
            }
            var added = group.Where(entry => entry.Stage == Stage.Transpiler).ToArray();
            if (added.Length != 0)
                bodies.Add(group.Key, CompileBody(group.Key, existing.Concat(added.Select((entry, index) =>
                    new StaticModHooks.PatchSnapshot(Stage.Transpiler, owner, entry.Callback, long.MaxValue - added.Length + index)))));
        }

        StaticModHooks.ApplyChanges(() =>
        {
            var previous = bodies.Keys.ToDictionary(target => target, StaticModHooks.GetTranspiledBody);
            var subscriptions = new List<IDisposable>(pending.Count);
            try
            {
                foreach (var entry in pending)
                    subscriptions.Add(StaticModHooks.Register(owner, entry.Target,
                        entry.Stage == Stage.Prefix ? entry.Callback : null,
                        entry.Stage == Stage.Postfix ? entry.Callback : null,
                        entry.Stage == Stage.Finalizer ? entry.Callback : null,
                        entry.Stage == Stage.Transpiler ? entry.Callback : null,
                        entry.Stage == Stage.ReversePatch ? entry.Callback : null));
                foreach (var body in bodies) StaticModHooks.SetTranspiledBody(body.Key, body.Value);
            }
            catch
            {
                foreach (var subscription in subscriptions) subscription.Dispose();
                foreach (var body in previous) StaticModHooks.SetTranspiledBody(body.Key, body.Value);
                throw;
            }
        });
    }

    private static void RemoveOwners(PatchScope scope, IEnumerable<string> owners)
    {
        var keys = new HashSet<string>(owners.Select(scope.Key));
        RemoveCallbacks(StaticModHooks.GetPatchedMethods(), patch => keys.Contains(patch.Owner), () =>
        {
            foreach (var key in keys) StaticModHooks.RemoveOwner(key);
        });
    }

    private static void RemoveCallbacks(IEnumerable<MethodBase> targets, Predicate<StaticModHooks.PatchSnapshot> remove,
        Action commit)
    {
        EnsureCanMutate();
        var bodies = new Dictionary<MethodBase, Func<object, object[], object>>();
        foreach (var target in targets)
        {
            var transpilers = StaticModHooks.GetPatchSnapshot(target).Where(patch => patch.Stage == Stage.Transpiler).ToArray();
            if (transpilers.Any(patch => remove(patch)))
                bodies.Add(target, CompileBody(target, transpilers.Where(patch => !remove(patch))));
        }
        StaticModHooks.ApplyChanges(() =>
        {
            commit();
            foreach (var body in bodies) StaticModHooks.SetTranspiledBody(body.Key, body.Value);
        });
    }

    private static void EnsureCanMutate()
    {
        if (compilingTranspilers)
            throw new InvalidOperationException("A Harmony transpiler cannot change patch registrations while it is executing.");
    }

    private static Func<object, object[], object> CompileBody(MethodBase target,
        IEnumerable<StaticModHooks.PatchSnapshot> patches)
    {
        var ordered = OrderedTranspilers(patches);
        if (ordered.Count == 0) return null;
        StaticModHooks.EnsureTranspilerTarget(target);
        compilingTranspilers = true;
        try { return PortTranspilerEngine.Compile(target, ordered); }
        finally { compilingTranspilers = false; }
    }

    private static readonly HashSet<MethodBase> InspectingTranspilers = new HashSet<MethodBase>();

    private static List<CodeInstruction> ReadInstructions(MethodBase target, int maxTranspilers, Emit.ILGenerator generator)
    {
        if (maxTranspilers <= 0)
            return PortTranspilerEngine.Inspect(target, Array.Empty<MethodInfo>(), generator);

        lock (Gate)
        {
            var callbacks = OrderedTranspilers(StaticModHooks.GetPatchSnapshot(target)).Take(maxTranspilers).ToArray();
            if (callbacks.Length == 0)
                return PortTranspilerEngine.Inspect(target, callbacks, generator);
            if (!InspectingTranspilers.Add(target))
                throw new InvalidOperationException("Recursive Harmony transpiler inspection for " + target);

            bool wasCompiling = compilingTranspilers;
            compilingTranspilers = true;
            try { return PortTranspilerEngine.Inspect(target, callbacks, generator); }
            finally
            {
                compilingTranspilers = wasCompiling;
                InspectingTranspilers.Remove(target);
            }
        }
    }

    private static List<MethodInfo> OrderedTranspilers(IEnumerable<StaticModHooks.PatchSnapshot> patches)
    {
        var remaining = patches.Where(patch => patch.Stage == Stage.Transpiler)
            .OrderByDescending(patch => patch.Priority).ThenBy(patch => patch.Sequence).ToList();
        var ordered = new List<MethodInfo>(remaining.Count);
        while (remaining.Count != 0)
        {
            int next = remaining.FindIndex(patch => !remaining.Any(other => other.OwnerId != patch.OwnerId &&
                (other.Before.Contains(patch.OwnerId) || patch.After.Contains(other.OwnerId))));
            // Break contradictory constraints by priority and then by registration order.
            if (next < 0) next = 0;
            ordered.Add(remaining[next].Method);
            remaining.RemoveAt(next);
        }
        return ordered;
    }

    internal static void Remove(LoadedMod mod)
    {
        lock (Gate)
        {
            if (mod.Assembly == null || !Scopes.TryGetValue(mod.Assembly, out var scope)) return;
            RemoveOwners(scope, scope.Owners);
            Scopes.Remove(mod.Assembly);
        }
    }

    internal static class PortTranspilerEngine
    {
        private static readonly object SourceGate = new object();
        private static readonly Dictionary<Assembly, ModuleDefinition> Sources = new Dictionary<Assembly, ModuleDefinition>();
        private static readonly Dictionary<short, Emit.OpCode> EmitOpcodes = typeof(Emit.OpCodes).GetFields()
            .Where(field => field.FieldType == typeof(Emit.OpCode))
            .Select(field => (Emit.OpCode)field.GetValue(null))
            .GroupBy(opcode => opcode.Value).ToDictionary(group => group.Key, group => group.First());
        private static readonly Dictionary<short, Cil.OpCode> CecilOpcodes = typeof(Cil.OpCodes).GetFields()
            .Where(field => field.FieldType == typeof(Cil.OpCode))
            .Select(field => (Cil.OpCode)field.GetValue(null))
            .GroupBy(opcode => opcode.Value).ToDictionary(group => group.Key, group => group.First());
        private static Func<Assembly, byte[]> sourceProvider;
        private static long assemblySequence;

        internal static Func<Assembly, byte[]> SourceAssemblyProvider
        {
            get { lock (SourceGate) return sourceProvider; }
            set
            {
                lock (SourceGate)
                {
                    foreach (var module in Sources.Values) module.Dispose();
                    Sources.Clear();
                    sourceProvider = value;
                }
            }
        }

        internal static void ValidateSignature(MethodInfo method)
        {
            if (!method.IsStatic || method.ContainsGenericParameters ||
                !typeof(IEnumerable<CodeInstruction>).IsAssignableFrom(method.ReturnType) ||
                method.GetParameters().Any(parameter =>
                    parameter.ParameterType != typeof(Emit.ILGenerator) &&
                    !typeof(MethodBase).IsAssignableFrom(parameter.ParameterType) &&
                    !IsInstructionParameter(parameter.ParameterType)))
                throw new NotSupportedException("Unsupported Harmony transpiler signature: " + method);
        }

        private static bool IsInstructionParameter(Type type) =>
            typeof(IEnumerable<CodeInstruction>).IsAssignableFrom(type) &&
            (type.IsAssignableFrom(typeof(List<CodeInstruction>)) || type == typeof(CodeInstruction[]));

        internal static Func<object, object[], object> Compile(MethodBase target, IEnumerable<MethodInfo> transpilers,
            MethodInfo reverseStub = null)
        {
            try
            {
                var callbacks = transpilers.ToArray();
                foreach (var callback in callbacks) ValidateSignature(callback);
                var generator = callbacks.Any(callback => callback.GetParameters()
                    .Any(parameter => parameter.ParameterType == typeof(Emit.ILGenerator))) ? CreateLabelGenerator() : null;
                var instructions = ReadOriginal(target, generator, out var locals, requireBody: true);
                foreach (var callback in callbacks)
                    instructions = RunTranspiler(callback, target, generator, instructions);
                var declared = instructions.Select(code => code?.operand).OfType<Emit.LocalBuilder>()
                    .Concat(PortIlInspectionShim.GetDeclaredLocals(generator));
                return EmitBody(target, locals, instructions, declared, callbacks, reverseStub);
            }
            catch (Exception error)
            {
                var failure = new InvalidOperationException("Harmony could not recompile " + target?.DeclaringType +
                    "." + target?.Name + ": " + error.Message, error);
#if UNITY_IOS || UNITY_EDITOR
                UnityEngine.Debug.LogException(failure);
#else
                PortInterpretedMods.Trace(failure.ToString());
#endif
                throw failure;
            }
        }

        internal static List<CodeInstruction> Inspect(MethodBase target, MethodInfo[] transpilers, Emit.ILGenerator generator)
        {
            generator = generator ?? CreateLabelGenerator();
            var instructions = ReadOriginal(target, generator, out _, requireBody: false);
            foreach (var callback in transpilers)
                instructions = RunTranspiler(callback, target, generator, instructions);
            return instructions;
        }

        private static List<CodeInstruction> ReadOriginal(MethodBase target, Emit.ILGenerator generator,
            out (Type Type, bool Pinned)[] locals, bool requireBody)
        {
            var context = new OperandResolver(target);
            lock (SourceGate)
            {
                var module = GetSource(target.Module.Assembly);
                var original = FindOriginal(module, target, context);
                if (original == null)
                    throw new MissingMethodException("Cannot find original IL for " + target + " in " + module.Name);
                if (!original.HasBody)
                {
                    if (requireBody)
                        throw new MissingMethodException("Cannot find original IL for " + target + " in " + module.Name);
                    locals = Array.Empty<(Type, bool)>();
                    return new List<CodeInstruction>();
                }
                locals = original.Body.Variables.Select(local => (context.ResolveType(local.VariableType), local.IsPinned)).ToArray();
                var localBuilders = generator == null ? null :
                    locals.Select(local => PortIlInspectionShim.DeclareLocal(generator, local.Type, local.Pinned)).ToArray();
                return ReadBody(original, context, generator, localBuilders);
            }
        }

        private static ModuleDefinition GetSource(Assembly assembly)
        {
            if (Sources.TryGetValue(assembly, out var module)) return module;
            var bytes = sourceProvider?.Invoke(assembly);
            if (bytes == null)
            {
#if UNITY_IOS || UNITY_EDITOR
                var path = Path.Combine(UnityEngine.Application.streamingAssetsPath, "PortInterpreterMetadata",
                    assembly.GetName().Name + ".dll.bytes");
                if (File.Exists(path)) bytes = File.ReadAllBytes(path);
#endif
                if (bytes == null && File.Exists(assembly.Location)) bytes = File.ReadAllBytes(assembly.Location);
            }
            if (bytes == null) throw new FileNotFoundException("Missing original IL image for " + assembly.FullName);
            var stream = new MemoryStream(bytes, writable: false);
            try
            {
                module = ModuleDefinition.ReadModule(stream);
                Sources.Add(assembly, module);
                return module;
            }
            catch
            {
                stream.Dispose();
                throw;
            }
        }

        internal static MethodDefinition FindOriginal(ModuleDefinition module, MethodBase target, OperandResolver context)
        {
            var declaringType = target.DeclaringType;
            var parameters = target.GetParameters();
            var arity = target.IsGenericMethod ? target.GetGenericArguments().Length : 0;
            if (declaringType == null)
                return module.GetType("<Module>")?.Methods.SingleOrDefault(method => method.Name == target.Name && Matches(method));
            var typeName = MetadataName(declaringType.IsGenericType ? declaringType.GetGenericTypeDefinition() : declaringType);
            var type = module.GetType(typeName);
            if (type == null) return null;
            var marker = target.GetCustomAttribute<StaticHookTargetAttribute>(false);
            var siblings = type.Methods.Where(method => method.Name.StartsWith(target.Name + "__PortOrig_", StringComparison.Ordinal)
                && Matches(method)).ToArray();
            var original = marker != null && marker.SlotId >= 0
                ? siblings.SingleOrDefault(method => method.Name == target.Name + "__PortOrig_" + marker.SlotId)
                : siblings.SingleOrDefault();
            return original ?? type.Methods.SingleOrDefault(method => method.Name == target.Name && Matches(method));

            bool Matches(MethodDefinition method) => method.IsStatic == target.IsStatic &&
                method.GenericParameters.Count == arity && method.Parameters.Count == parameters.Length &&
                method.Parameters.Select(parameter => context.ResolveType(parameter.ParameterType))
                    .SequenceEqual(parameters.Select(parameter => parameter.ParameterType)) &&
                context.ResolveType(method.ReturnType) == ((target as MethodInfo)?.ReturnType ?? typeof(void));
        }

        private static Emit.ILGenerator CreateLabelGenerator()
        {
#if UNITY_IOS && !UNITY_EDITOR
            // The shim only uses the generator as the identity for local and label state.
            return (Emit.ILGenerator)FormatterServices.GetUninitializedObject(typeof(Emit.ILGenerator));
#else
            return new Emit.DynamicMethod("PortTranspilerLabels", typeof(void), Type.EmptyTypes).GetILGenerator();
#endif
        }

        private static List<CodeInstruction> ReadBody(MethodDefinition original, OperandResolver context,
            Emit.ILGenerator generator, Emit.LocalBuilder[] locals)
        {
            var source = original.Body.Instructions;
            var labels = new Dictionary<Cil.Instruction, Emit.Label>();
            var branchIndices = source.Select((instruction, index) => (instruction, index))
                .ToDictionary(pair => pair.instruction, pair => pair.index);
            var output = source.Select(instruction => new CodeInstruction(EmitOpcodes[instruction.OpCode.Value],
                ReadOperand(instruction.Operand))).ToList();
            foreach (var pair in labels) output[branchIndices[pair.Key]].labels.Add(pair.Value);
            ReadExceptionBlocks(original.Body, output, branchIndices, context);
            return output;

            object ReadOperand(object operand)
            {
                switch (operand)
                {
                    case Cil.Instruction destination: return LabelFor(destination);
                    case Cil.Instruction[] destinations: return destinations.Select(LabelFor).ToArray();
                    case Cil.VariableDefinition local: return locals == null ? (object)local.Index : locals[local.Index];
                    case ParameterDefinition parameter: return parameter.Index < 0 ? 0 :
                        parameter.Index + (original.HasThis ? 1 : 0);
                    case MethodReference method: return context.ResolveMethod(method);
                    case FieldReference field: return context.ResolveField(field);
                    case TypeReference type: return context.ResolveType(type);
                    case CallSite signature: return new IndirectCall(signature, context);
                    default: return operand;
                }
            }

            Emit.Label LabelFor(Cil.Instruction destination)
            {
                if (labels.TryGetValue(destination, out var label)) return label;
                label = generator == null ? PortIlInspectionShim.CreateLabel(labels.Count) :
                    PortIlInspectionShim.DefineLabel(generator);
                labels.Add(destination, label);
                return label;
            }
        }

        private static List<CodeInstruction> RunTranspiler(MethodInfo callback, MethodBase target,
            Emit.ILGenerator generator, List<CodeInstruction> instructions)
        {
            try
            {
                var values = callback.GetParameters().Select(parameter => Bind(parameter.ParameterType)).ToArray();
                var result = (IEnumerable<CodeInstruction>)callback.Invoke(null, values);
                if (result == null) throw new InvalidOperationException("A transpiler returned null.");
                return result.ToList();
            }
            catch (Exception error)
            {
                throw new InvalidOperationException("Transpiler " + callback.DeclaringType + "." + callback.Name +
                    " failed.", error is TargetInvocationException invocation ? invocation.InnerException ?? error : error);
            }

            object Bind(Type type)
            {
                if (type == typeof(Emit.ILGenerator)) return generator;
                if (typeof(MethodBase).IsAssignableFrom(type))
                    return type.IsInstanceOfType(target) ? target :
                        throw new ArgumentException("Cannot pass " + target + " as " + type);
                return type == typeof(CodeInstruction[]) ? (object)instructions.ToArray() : instructions;
            }
        }

        internal sealed class OperandResolver
        {
            private readonly Assembly source;
            private readonly Type[] typeArguments;
            private readonly Type[] methodArguments;
            private readonly Dictionary<string, Assembly> assemblies = new Dictionary<string, Assembly>(StringComparer.Ordinal);

            internal OperandResolver(MethodBase target)
                : this(target.Module.Assembly, target.DeclaringType?.GetGenericArguments(),
                    target.IsGenericMethod ? target.GetGenericArguments() : null)
            {
            }

            internal OperandResolver(Assembly source, Type[] typeArguments, Type[] methodArguments)
            {
                this.source = source;
                this.typeArguments = typeArguments ?? Type.EmptyTypes;
                this.methodArguments = methodArguments ?? Type.EmptyTypes;
            }

            internal Type ResolveType(TypeReference type) => ResolveType(type, typeArguments, methodArguments);

            private Type ResolveType(TypeReference type, Type[] declaringArguments, Type[] genericArguments)
            {
                Type Element(TypeSpecification spec) => ResolveType(spec.ElementType, declaringArguments, genericArguments);
                switch (type)
                {
                    case GenericParameter parameter:
                        var arguments = parameter.Type == GenericParameterType.Method ? genericArguments : declaringArguments;
                        if ((uint)parameter.Position >= (uint)arguments.Length)
                            throw new ArgumentException("Missing generic context for " + parameter);
                        return arguments[parameter.Position];
                    case GenericInstanceType instance:
                        return Element(instance).MakeGenericType(instance.GenericArguments.Select(argument =>
                            ResolveType(argument, declaringArguments, genericArguments)).ToArray());
                    case ByReferenceType reference: return Element(reference).MakeByRefType();
                    case PointerType pointer: return Element(pointer).MakePointerType();
                    case ArrayType array: return array.IsVector ? Element(array).MakeArrayType() : Element(array).MakeArrayType(array.Rank);
                    case TypeSpecification specification when !(type is FunctionPointerType):
                        return Element(specification);
                }
                var name = type.FullName.Replace('/', '+');
                if (type.Scope is ModuleDefinition) return source.GetType(name, throwOnError: true);
                if (!(type.Scope is AssemblyNameReference referenceScope))
                    throw new NotSupportedException("Unsupported metadata scope for " + type);
                if (referenceScope.Name == source.GetName().Name) return source.GetType(name, throwOnError: true);
                var key = referenceScope.FullName;
                if (!assemblies.TryGetValue(key, out var assembly))
                {
                    assembly = AppDomain.CurrentDomain.GetAssemblies().FirstOrDefault(candidate =>
                        candidate.FullName == referenceScope.FullName) ?? Assembly.Load(referenceScope.FullName);
                    assemblies.Add(key, assembly);
                }
                return assembly.GetType(name, throwOnError: true);
            }

            internal FieldInfo ResolveField(FieldReference field)
            {
                var owner = ResolveType(field.DeclaringType);
                var fieldType = ResolveType(field.FieldType, owner.GetGenericArguments(), Type.EmptyTypes);
                return owner.GetFields(DeclaredMembers).SingleOrDefault(candidate =>
                    candidate.Name == field.Name && candidate.FieldType == fieldType) ??
                    throw new MissingFieldException(field.FullName);
            }

            internal MethodBase ResolveMethod(MethodReference reference)
            {
                var owner = ResolveType(reference.DeclaringType);
                var ownerArguments = owner.GetGenericArguments();
                var instance = reference as GenericInstanceMethod;
                var method = instance?.ElementMethod ?? reference;
                var closedArguments = instance?.GenericArguments.Select(ResolveType).ToArray();
                IEnumerable<MethodBase> candidates = method.Name == ".ctor" || method.Name == ".cctor"
                    ? owner.GetConstructors(DeclaredMembers).Cast<MethodBase>()
                    : owner.GetMethods(DeclaredMembers);
                foreach (var candidate in candidates)
                {
                    if (candidate.Name != method.Name || candidate.IsStatic == method.HasThis ||
                        candidate.IsGenericMethod != method.HasGenericParameters) continue;
                    var parameters = candidate.GetParameters();
                    var candidateArguments = candidate.IsGenericMethod ? candidate.GetGenericArguments() : Type.EmptyTypes;
                    if (candidateArguments.Length != method.GenericParameters.Count || parameters.Length != method.Parameters.Count)
                        continue;
                    if (candidate is MethodInfo info && info.ReturnType != ResolveType(method.ReturnType, ownerArguments, candidateArguments))
                        continue;
                    if (!method.Parameters.Select(parameter => ResolveType(parameter.ParameterType, ownerArguments, candidateArguments))
                        .SequenceEqual(parameters.Select(parameter => parameter.ParameterType))) continue;
                    return closedArguments == null ? candidate : ((MethodInfo)candidate).MakeGenericMethod(closedArguments);
                }
                throw new MissingMethodException(reference.FullName);
            }
        }

        private sealed class IndirectCall
        {
            private readonly Type returnType;
            private readonly (Type Type, bool IsSentinel)[] parameters;
            private readonly MethodCallingConvention convention;
            private readonly bool hasThis;
            private readonly bool explicitThis;

            internal IndirectCall(CallSite source, OperandResolver context)
            {
                returnType = context.ResolveType(source.ReturnType);
                parameters = source.Parameters.Select(parameter =>
                    (context.ResolveType(parameter.ParameterType), parameter.ParameterType is SentinelType)).ToArray();
                convention = source.CallingConvention;
                hasThis = source.HasThis;
                explicitThis = source.ExplicitThis;
            }

            internal CallSite Import(ModuleDefinition module)
            {
                var signature = new CallSite(module.ImportReference(returnType))
                {
                    CallingConvention = convention, HasThis = hasThis, ExplicitThis = explicitThis
                };
                foreach (var parameter in parameters)
                {
                    var type = module.ImportReference(parameter.Type);
                    signature.Parameters.Add(new ParameterDefinition(parameter.IsSentinel ? new SentinelType(type) : type));
                }
                return signature;
            }
        }

        private static void ReadExceptionBlocks(Cil.MethodBody body, List<CodeInstruction> output,
            Dictionary<Cil.Instruction, int> indices, OperandResolver context)
        {
            var groups = body.ExceptionHandlers.GroupBy(handler => (handler.TryStart, handler.TryEnd))
                .Select(group => group.OrderBy(handler => Index(handler.FilterStart ?? handler.HandlerStart)).ToArray());
            foreach (var handlers in groups.OrderBy(group => Index(group[0].TryStart))
                .ThenByDescending(group => Index(group[group.Length - 1].HandlerEnd)))
            {
                var first = handlers[0];
                output[Index(first.TryStart)].blocks.Add(new ExceptionBlock(ExceptionBlockType.BeginExceptionBlock));
                var end = first.TryEnd;
                foreach (var handler in handlers)
                {
                    var start = handler.FilterStart ?? handler.HandlerStart;
                    if (start != end) throw new NotSupportedException("Noncontiguous exception handlers in " + body.Method);
                    var blockType = HandlerBlock(handler.HandlerType);
                    output[Index(start)].blocks.Add(new ExceptionBlock(blockType,
                        handler.CatchType == null ? null : context.ResolveType(handler.CatchType)));
                    end = handler.HandlerEnd;
                }
                // End markers belong to the last instruction inside a region, as in Harmony.
                output[Index(end) - 1].blocks.Add(new ExceptionBlock(ExceptionBlockType.EndExceptionBlock));
            }

            int Index(Cil.Instruction instruction) => instruction == null ? output.Count : indices[instruction];
        }

        private static ExceptionBlockType HandlerBlock(Cil.ExceptionHandlerType kind)
        {
            switch (kind)
            {
                case Cil.ExceptionHandlerType.Catch: return ExceptionBlockType.BeginCatchBlock;
                case Cil.ExceptionHandlerType.Filter: return ExceptionBlockType.BeginExceptFilterBlock;
                case Cil.ExceptionHandlerType.Finally: return ExceptionBlockType.BeginFinallyBlock;
                case Cil.ExceptionHandlerType.Fault: return ExceptionBlockType.BeginFaultBlock;
                default: throw new NotSupportedException("Unknown exception clause: " + kind);
            }
        }

        private sealed class ExceptionRegion
        {
            internal readonly Cil.Instruction Start;
            internal Cil.Instruction TryEnd;
            internal Cil.ExceptionHandler Handler;
            internal ExceptionRegion(Cil.Instruction start) { Start = start; }
        }

        private static void WriteExceptionBlocks(Cil.MethodBody body, List<CodeInstruction> codes)
        {
            var regions = new Stack<ExceptionRegion>();
            var instructions = body.Instructions;
            for (int i = 0; i < codes.Count; i++)
            {
                var current = instructions[i];
                var next = current.Next;
                var blocks = codes[i].blocks;
                foreach (var block in blocks.Where(block => block.blockType != ExceptionBlockType.EndExceptionBlock))
                {
                    if (block.blockType == ExceptionBlockType.BeginExceptionBlock)
                    {
                        regions.Push(new ExceptionRegion(current));
                        continue;
                    }
                    var region = regions.Peek();
                    CloseHandler(region, current);
                    region.TryEnd = region.TryEnd ?? current;
                    var kind = HandlerKind(block.blockType);
                    region.Handler = new Cil.ExceptionHandler(kind)
                    {
                        TryStart = region.Start, TryEnd = region.TryEnd,
                        HandlerStart = kind == Cil.ExceptionHandlerType.Filter ? null : current,
                        FilterStart = kind == Cil.ExceptionHandlerType.Filter ? current : null,
                        CatchType = kind == Cil.ExceptionHandlerType.Catch
                            ? body.Method.Module.ImportReference(block.catchType ?? typeof(object)) : null
                    };
                }
                if (current.OpCode == Cil.OpCodes.Endfilter)
                {
                    var handler = regions.Peek().Handler;
                    if (handler == null || handler.HandlerType != Cil.ExceptionHandlerType.Filter || handler.HandlerStart != null)
                        throw new InvalidOperationException("Unexpected endfilter instruction.");
                    handler.HandlerStart = next;
                }
                foreach (var block in blocks.Where(block => block.blockType == ExceptionBlockType.EndExceptionBlock))
                {
                    var region = regions.Pop();
                    if (region.Handler == null) throw new InvalidOperationException("Exception region has no handler.");
                    CloseHandler(region, next);
                }
            }
            if (regions.Count != 0) throw new InvalidOperationException("Unclosed transpiled exception region.");

            void CloseHandler(ExceptionRegion region, Cil.Instruction end)
            {
                if (region.Handler == null) return;
                if (region.Handler.HandlerStart == null) throw new InvalidOperationException("Invalid filter handler boundary.");
                region.Handler.HandlerEnd = end;
                body.ExceptionHandlers.Add(region.Handler);
            }

            Cil.ExceptionHandlerType HandlerKind(ExceptionBlockType type)
            {
                switch (type)
                {
                    case ExceptionBlockType.BeginCatchBlock: return Cil.ExceptionHandlerType.Catch;
                    case ExceptionBlockType.BeginExceptFilterBlock: return Cil.ExceptionHandlerType.Filter;
                    case ExceptionBlockType.BeginFinallyBlock: return Cil.ExceptionHandlerType.Finally;
                    case ExceptionBlockType.BeginFaultBlock: return Cil.ExceptionHandlerType.Fault;
                    default: throw new NotSupportedException("Unknown exception marker: " + type);
                }
            }
        }

        private static ModuleParameters CreateTranspilerModuleParameters()
        {
            // DseCecil's constructor queries Assembly.ImageRuntimeVersion, an unsupported IL2CPP icall.
            var parameters = (ModuleParameters)FormatterServices.GetUninitializedObject(typeof(ModuleParameters));
            parameters.Kind = ModuleKind.Dll;
            parameters.Runtime = TargetRuntime.Net_4_0;
            parameters.Architecture = TargetArchitecture.I386;
            parameters.ReflectionImporterProvider = Il2CppSafeReflectionImporterProvider.Instance;
            return parameters;
        }

        private sealed class Il2CppSafeReflectionImporterProvider : IReflectionImporterProvider
        {
            internal static readonly Il2CppSafeReflectionImporterProvider Instance = new Il2CppSafeReflectionImporterProvider();

            public IReflectionImporter GetReflectionImporter(ModuleDefinition module) => new Il2CppSafeReflectionImporter(module);
        }

        private sealed class Il2CppSafeReflectionImporter : DefaultReflectionImporter
        {
            internal Il2CppSafeReflectionImporter(ModuleDefinition module) : base(module) { }

            // The base type importer handles type specifications and imports scope through Assembly.GetName().
            // Only the base member importers query the unsupported reflection custom-modifier APIs.
            public override FieldReference ImportReference(FieldInfo field, IGenericParameterProvider context)
            {
                var declaringType = base.ImportReference(field.DeclaringType, context);
                var definition = GetOpenDeclaringType(field);
                if (definition != null)
                {
                    int token = field.MetadataToken;
                    field = definition.GetFields(DeclaredMembers).SingleOrDefault(candidate => candidate.MetadataToken == token)
                        ?? throw new MissingFieldException(definition.FullName, field.Name);
                }

                return new FieldReference(field.Name, base.ImportReference(field.FieldType, declaringType), declaringType);
            }

            public override MethodReference ImportReference(MethodBase method, IGenericParameterProvider context)
            {
                if (method is MethodInfo info && info.IsGenericMethod && !info.IsGenericMethodDefinition)
                {
                    var instance = new GenericInstanceMethod(ImportReference(info.GetGenericMethodDefinition(), context));
                    foreach (var argument in info.GetGenericArguments())
                        instance.GenericArguments.Add(base.ImportReference(argument, context ?? instance.ElementMethod));
                    return instance;
                }

                var declaringType = base.ImportReference(method.DeclaringType, context);
                var definition = GetOpenDeclaringType(method);
                if (definition != null)
                {
                    // Generic substitution can make distinct overloads appear to have the same signature.
                    int token = method.MetadataToken;
                    IEnumerable<MethodBase> candidates = method is ConstructorInfo
                        ? definition.GetConstructors(DeclaredMembers)
                        : definition.GetMethods(DeclaredMembers);
                    method = candidates.SingleOrDefault(candidate => candidate.MetadataToken == token)
                        ?? throw new MissingMethodException(definition.FullName, method.Name);
                }

                var conventions = method.CallingConvention;
                var reference = new MethodReference(method.Name, module.TypeSystem.Void, declaringType)
                {
                    HasThis = (conventions & CallingConventions.HasThis) != 0,
                    ExplicitThis = (conventions & CallingConventions.ExplicitThis) != 0,
                    CallingConvention = (conventions & CallingConventions.VarArgs) != 0
                        ? MethodCallingConvention.VarArg : MethodCallingConvention.Default
                };
                if (method.IsGenericMethod)
                    foreach (var argument in method.GetGenericArguments())
                        reference.GenericParameters.Add(new GenericParameter(argument.Name, reference));

                if (method is MethodInfo signature)
                    reference.ReturnType = base.ImportReference(signature.ReturnType, reference);
                foreach (var parameter in method.GetParameters())
                    reference.Parameters.Add(new ParameterDefinition(base.ImportReference(parameter.ParameterType, reference)));
                return reference;
            }

            private static Type GetOpenDeclaringType(MemberInfo member)
            {
                var type = member.DeclaringType;
                return type.IsGenericType && !type.IsGenericTypeDefinition ? type.GetGenericTypeDefinition() : null;
            }
        }

        private static Func<object, object[], object> EmitBody(MethodBase target, (Type Type, bool Pinned)[] locals,
            List<CodeInstruction> codes, IEnumerable<Emit.LocalBuilder> declaredLocals, MethodInfo[] callbacks,
            MethodInfo reverseStub = null)
        {
            if (target.ContainsGenericParameters || target.DeclaringType.ContainsGenericParameters)
                throw new NotSupportedException("Transpiling an open generic method is unsupported.");
            if (codes.Count == 0 || codes.Any(code => code == null))
                throw new InvalidOperationException("The transpiler returned an empty or null instruction.");
            var result = reverseStub != null ? reverseStub.ReturnType : ((target as MethodInfo)?.ReturnType ?? typeof(void));
            if (result.IsByRef || result.IsPointer)
                throw new NotSupportedException("The boxed hook dispatcher cannot return " + result);

            string name = "PortTranspiled_" + Interlocked.Increment(ref assemblySequence);
            using (var assembly = AssemblyDefinition.CreateAssembly(new AssemblyNameDefinition(name, new Version(1, 0, 0, 0)),
                name, CreateTranspilerModuleParameters()))
            {
                var module = assembly.MainModule;
                var holder = new TypeDefinition("", "TranspiledHolder", DseCecil.TypeAttributes.Public |
                    DseCecil.TypeAttributes.Abstract | DseCecil.TypeAttributes.Sealed, module.TypeSystem.Object);
                module.Types.Add(holder);
                var method = AddStaticMethod(holder, "Invoke", module.ImportReference(result));
                ParameterInfo[] parameters;
                bool hasReceiver;
                if (reverseStub != null)
                {
                    hasReceiver = false;
                    parameters = reverseStub.GetParameters();
                    var targetParams = target.GetParameters();
                    int offset = target.IsStatic ? 0 : 1;
                    for (int i = 0; i < parameters.Length; i++)
                    {
                        var stubParam = parameters[i];
                        var paramType = stubParam.ParameterType;
                        if (i == 0 && !target.IsStatic && !target.DeclaringType.IsValueType &&
                            !paramType.IsByRef && paramType.IsAssignableFrom(target.DeclaringType))
                            paramType = target.DeclaringType;
                        else if (i >= offset && i - offset < targetParams.Length)
                        {
                            var targetParamType = targetParams[i - offset].ParameterType;
                            if (!paramType.IsByRef && !targetParamType.IsByRef && !targetParamType.IsValueType &&
                                paramType.IsAssignableFrom(targetParamType))
                                paramType = targetParamType;
                        }
                        method.Parameters.Add(new ParameterDefinition(stubParam.Name,
                            (DseCecil.ParameterAttributes)stubParam.Attributes, module.ImportReference(paramType)));
                    }
                }
                else
                {
                    hasReceiver = !target.IsStatic;
                    if (hasReceiver)
                    {
                        var receiver = module.ImportReference(target.DeclaringType);
                        method.Parameters.Add(new ParameterDefinition(target.DeclaringType.IsValueType
                            ? new ByReferenceType(receiver) : receiver));
                    }
                    parameters = target.GetParameters();
                    foreach (var parameter in parameters)
                        method.Parameters.Add(new ParameterDefinition(parameter.Name, (DseCecil.ParameterAttributes)parameter.Attributes,
                            module.ImportReference(parameter.ParameterType)));
                }
                WriteBody(method, locals, codes, declaredLocals);
                var bridge = EmitBoxedInvoker(holder, method, target, parameters, hasReceiver);
                AddVisibilityAttributes(assembly);
                using (var stream = new MemoryStream())
                {
                    assembly.Write(stream);
                    stream.Position = 0;
                    var dependencies = reverseStub == null
                        ? callbacks.Select(callback => callback.Module.Assembly)
                        : callbacks.Select(callback => callback.Module.Assembly).Append(reverseStub.Module.Assembly);
                    var loaded = LoadImage(stream, target.Module.Assembly, dependencies);
                    var invoker = loaded.GetType(holder.Name, throwOnError: true).GetMethod(bridge.Name, DeclaredMembers);
                    return (Func<object, object[], object>)invoker.CreateDelegate(typeof(Func<object, object[], object>));
                }
            }
        }

        private static MethodDefinition AddStaticMethod(TypeDefinition holder, string name, TypeReference result)
        {
            var method = new MethodDefinition(name, DseCecil.MethodAttributes.Public |
                DseCecil.MethodAttributes.Static | DseCecil.MethodAttributes.HideBySig, result);
            holder.Methods.Add(method);
            return method;
        }

        private static void WriteBody(MethodDefinition method, (Type Type, bool Pinned)[] locals,
            List<CodeInstruction> codes, IEnumerable<Emit.LocalBuilder> declaredLocals)
        {
            var body = method.Body;
            var module = method.Module;
            body.InitLocals = true;
            // Cecil recalculates max stack while writing.
            foreach (var local in locals) AddLocal(local.Type, local.Pinned);
            foreach (var local in declaredLocals.OrderBy(local => local.LocalIndex))
            {
                if (local.LocalIndex < body.Variables.Count) continue;
                if (local.LocalIndex != body.Variables.Count)
                    throw new NotSupportedException("Missing type for added transpiler local " + body.Variables.Count);
                AddLocal(local.LocalType, local.IsPinned);
            }
            var processor = body.GetILProcessor();
            var labels = new Dictionary<Emit.Label, Cil.Instruction>();
            foreach (var code in codes)
            {
                var instruction = processor.Create(Cil.OpCodes.Nop);
                processor.Append(instruction);
                foreach (var label in code.labels)
                {
                    if (labels.ContainsKey(label))
                        throw new InvalidOperationException("A branch label is attached to more than one instruction.");
                    labels.Add(label, instruction);
                }
            }
            for (int i = 0; i < codes.Count; i++)
            {
                var code = codes[i];
                var opcode = CecilOpcodes[code.opcode.Value];
                opcode = NormalizeOpcode(opcode);
                var instruction = body.Instructions[i];
                instruction.OpCode = opcode;
                instruction.Operand = WriteOperand(code.operand, opcode);
            }
            var last = codes[codes.Count - 1];
            if (last.opcode == Emit.OpCodes.Nop && last.labels.Count != 0)
                processor.Emit(Cil.OpCodes.Ret);
            WriteExceptionBlocks(body, codes);

            void AddLocal(Type type, bool pinned)
            {
                var reference = module.ImportReference(type);
                body.Variables.Add(new Cil.VariableDefinition(pinned ? new PinnedType(reference) : reference));
            }

            Cil.Instruction Destination(Emit.Label label) => labels.TryGetValue(label, out var destination) ? destination :
                throw new InvalidOperationException("A transpiled branch targets an unmarked label.");

            object WriteOperand(object operand, Cil.OpCode opcode)
            {
                switch (opcode.OperandType)
                {
                    case Cil.OperandType.InlineArg:
                        return method.Parameters[Index(operand)];
                    case Cil.OperandType.InlineVar:
                        int index = operand is Emit.LocalBuilder local ? local.LocalIndex : Index(operand);
                        if ((uint)index >= (uint)body.Variables.Count)
                            throw new NotSupportedException("Declare added transpiler locals with ILGenerator.DeclareLocal: " + index);
                        return body.Variables[index];
                    case Cil.OperandType.InlineNone:
                        if (UsesLocalMacro(opcode.Code))
                        {
                            int macroIndex = opcode.Code >= Cil.Code.Stloc_0
                                ? opcode.Code - Cil.Code.Stloc_0
                                : opcode.Code - Cil.Code.Ldloc_0;
                            if (macroIndex >= body.Variables.Count)
                                throw new NotSupportedException("Missing type for added transpiler local " + macroIndex);
                        }
                        return null;
                    case Cil.OperandType.ShortInlineI when operand != null:
                        return opcode == Cil.OpCodes.Ldc_I4_S ? (object)Convert.ToSByte(operand) : Convert.ToByte(operand);
                    case Cil.OperandType.InlineI when operand != null: return Convert.ToInt32(operand);
                    case Cil.OperandType.InlineI8 when operand != null: return Convert.ToInt64(operand);
                    case Cil.OperandType.ShortInlineR when operand != null: return Convert.ToSingle(operand);
                    case Cil.OperandType.InlineR when operand != null: return Convert.ToDouble(operand);
                    case Cil.OperandType.InlineBrTarget when operand is Emit.Label label: return Destination(label);
                    case Cil.OperandType.InlineSwitch when operand is Emit.Label[] labels: return labels.Select(Destination).ToArray();
                    case Cil.OperandType.InlineString when operand is string literal: return literal;
                    case Cil.OperandType.InlineSig when operand is IndirectCall signature: return signature.Import(module);
                    case Cil.OperandType.InlineMethod:
                    case Cil.OperandType.InlineField:
                    case Cil.OperandType.InlineType:
                    case Cil.OperandType.InlineTok:
                        switch (operand)
                        {
                            case MethodBase member when opcode.OperandType != Cil.OperandType.InlineField &&
                                opcode.OperandType != Cil.OperandType.InlineType: return module.ImportReference(member);
                            case FieldInfo field when opcode.OperandType == Cil.OperandType.InlineField ||
                                opcode.OperandType == Cil.OperandType.InlineTok: return module.ImportReference(field);
                            case Type type when opcode.OperandType == Cil.OperandType.InlineType ||
                                opcode.OperandType == Cil.OperandType.InlineTok: return module.ImportReference(type);
                        }
                        break;
                }
                throw new NotSupportedException("Unsupported operand for " + opcode + ": " + operand);
            }

            int Index(object operand) => operand == null ? throw new InvalidOperationException("Missing IL index.") :
                Convert.ToInt32(operand);

            bool UsesLocalMacro(Cil.Code code) => (code >= Cil.Code.Ldloc_0 && code <= Cil.Code.Ldloc_3) ||
                (code >= Cil.Code.Stloc_0 && code <= Cil.Code.Stloc_3);
        }

        private static Cil.OpCode NormalizeOpcode(Cil.OpCode opcode)
        {
            switch (opcode.Code)
            {
                case Cil.Code.Br_S: return Cil.OpCodes.Br;
                case Cil.Code.Brfalse_S: return Cil.OpCodes.Brfalse;
                case Cil.Code.Brtrue_S: return Cil.OpCodes.Brtrue;
                case Cil.Code.Beq_S: return Cil.OpCodes.Beq;
                case Cil.Code.Bge_S: return Cil.OpCodes.Bge;
                case Cil.Code.Bgt_S: return Cil.OpCodes.Bgt;
                case Cil.Code.Ble_S: return Cil.OpCodes.Ble;
                case Cil.Code.Blt_S: return Cil.OpCodes.Blt;
                case Cil.Code.Bne_Un_S: return Cil.OpCodes.Bne_Un;
                case Cil.Code.Bge_Un_S: return Cil.OpCodes.Bge_Un;
                case Cil.Code.Bgt_Un_S: return Cil.OpCodes.Bgt_Un;
                case Cil.Code.Ble_Un_S: return Cil.OpCodes.Ble_Un;
                case Cil.Code.Blt_Un_S: return Cil.OpCodes.Blt_Un;
                case Cil.Code.Leave_S: return Cil.OpCodes.Leave;
                case Cil.Code.Ldarg_S: return Cil.OpCodes.Ldarg;
                case Cil.Code.Ldarga_S: return Cil.OpCodes.Ldarga;
                case Cil.Code.Starg_S: return Cil.OpCodes.Starg;
                case Cil.Code.Ldloc_S: return Cil.OpCodes.Ldloc;
                case Cil.Code.Ldloca_S: return Cil.OpCodes.Ldloca;
                case Cil.Code.Stloc_S: return Cil.OpCodes.Stloc;
                default: return opcode;
            }
        }

        private static MethodDefinition EmitBoxedInvoker(TypeDefinition holder, MethodDefinition method,
            MethodBase target, ParameterInfo[] parameters, bool hasReceiver)
        {
            var module = holder.Module;
            var bridge = AddStaticMethod(holder, "InvokeBoxed", module.TypeSystem.Object);
            bridge.Parameters.Add(new ParameterDefinition(module.TypeSystem.Object));
            bridge.Parameters.Add(new ParameterDefinition(new ArrayType(module.TypeSystem.Object)));
            bridge.Body.InitLocals = true;
            var il = bridge.Body.GetILProcessor();
            var byrefs = new Cil.VariableDefinition[parameters.Length];
            bool writeBack = false;
            int paramOffset = hasReceiver ? 1 : 0;
            for (int i = 0; i < parameters.Length; i++)
            {
                var parameter = parameters[i];
                if (!parameter.ParameterType.IsByRef) continue;
                var type = module.ImportReference(parameter.ParameterType.GetElementType());
                var local = new Cil.VariableDefinition(type);
                bridge.Body.Variables.Add(local);
                byrefs[i] = local;
                ReadArgument(i, type);
                il.Emit(Cil.OpCodes.Stloc, local);
                writeBack |= !parameter.IsIn || parameter.IsOut;
            }
            var start = il.Create(Cil.OpCodes.Nop);
            il.Append(start);
            if (hasReceiver)
            {
                il.Emit(Cil.OpCodes.Ldarg_0);
                var receiver = module.ImportReference(target.DeclaringType);
                il.Emit(receiver.IsValueType ? Cil.OpCodes.Unbox : Cil.OpCodes.Castclass, receiver);
            }
            for (int i = 0; i < parameters.Length; i++)
            {
                if (byrefs[i] == null) ReadArgument(i, method.Parameters[i + paramOffset].ParameterType);
                else il.Emit(Cil.OpCodes.Ldloca, byrefs[i]);
            }
            il.Emit(Cil.OpCodes.Call, method);
            if (method.ReturnType.MetadataType == MetadataType.Void) il.Emit(Cil.OpCodes.Ldnull);
            else if (method.ReturnType.IsValueType) il.Emit(Cil.OpCodes.Box, method.ReturnType);
            if (writeBack)
            {
                var result = new Cil.VariableDefinition(module.TypeSystem.Object);
                bridge.Body.Variables.Add(result);
                var handler = il.Create(Cil.OpCodes.Nop);
                var end = il.Create(Cil.OpCodes.Ldloc, result);
                il.Emit(Cil.OpCodes.Stloc, result);
                il.Emit(Cil.OpCodes.Leave, end);
                il.Append(handler);
                for (int i = 0; i < byrefs.Length; i++)
                {
                    var local = byrefs[i];
                    if (local == null || (parameters[i].IsIn && !parameters[i].IsOut)) continue;
                    il.Emit(Cil.OpCodes.Ldarg_1);
                    il.Emit(Cil.OpCodes.Ldc_I4, i);
                    il.Emit(Cil.OpCodes.Ldloc, local);
                    if (local.VariableType.IsValueType) il.Emit(Cil.OpCodes.Box, local.VariableType);
                    il.Emit(Cil.OpCodes.Stelem_Ref);
                }
                il.Emit(Cil.OpCodes.Endfinally);
                il.Append(end);
                bridge.Body.ExceptionHandlers.Add(new Cil.ExceptionHandler(Cil.ExceptionHandlerType.Finally)
                {
                    TryStart = start, TryEnd = handler, HandlerStart = handler, HandlerEnd = end
                });
            }
            il.Emit(Cil.OpCodes.Ret);
            return bridge;

            void ReadArgument(int index, TypeReference type)
            {
                il.Emit(Cil.OpCodes.Ldarg_1);
                il.Emit(Cil.OpCodes.Ldc_I4, index);
                il.Emit(Cil.OpCodes.Ldelem_Ref);
                il.Emit(type.IsValueType ? Cil.OpCodes.Unbox_Any : Cil.OpCodes.Castclass, type);
            }
        }

        private static void AddVisibilityAttributes(AssemblyDefinition assembly)
        {
            // A copied method retains access to the nonpublic members used by its original body.
            // CoreCLR recognizes this attribute on the generated assembly.
            var module = assembly.MainModule;
            var references = module.AssemblyReferences.Select(reference => reference.Name).ToArray();
            var attribute = new TypeDefinition("System.Runtime.CompilerServices", "IgnoresAccessChecksToAttribute",
                DseCecil.TypeAttributes.NotPublic | DseCecil.TypeAttributes.Sealed, module.ImportReference(typeof(Attribute)));
            module.Types.Add(attribute);
            var constructor = new MethodDefinition(".ctor", DseCecil.MethodAttributes.Public | DseCecil.MethodAttributes.HideBySig |
                DseCecil.MethodAttributes.SpecialName | DseCecil.MethodAttributes.RTSpecialName, module.TypeSystem.Void);
            constructor.Parameters.Add(new ParameterDefinition(module.TypeSystem.String));
            attribute.Methods.Add(constructor);
            var il = constructor.Body.GetILProcessor();
            il.Emit(Cil.OpCodes.Ldarg_0);
            il.Emit(Cil.OpCodes.Call, module.ImportReference(typeof(Attribute).GetConstructor(
                BindingFlags.NonPublic | BindingFlags.Instance, null, Type.EmptyTypes, null)));
            il.Emit(Cil.OpCodes.Ret);
            foreach (var reference in references)
            {
                var bypass = new CustomAttribute(constructor);
                bypass.ConstructorArguments.Add(new CustomAttributeArgument(module.TypeSystem.String, reference));
                assembly.CustomAttributes.Add(bypass);
            }
        }

        private static Assembly LoadImage(MemoryStream stream, Assembly target, IEnumerable<Assembly> callbacks)
        {
#if NETCOREAPP
            var dependencies = new[] { target }.Concat(callbacks).Distinct().ToArray();
            if (dependencies.Any(assembly => System.Runtime.Loader.AssemblyLoadContext.GetLoadContext(assembly) !=
                System.Runtime.Loader.AssemblyLoadContext.Default))
                return new HostLoadContext(dependencies).LoadFromStream(stream);
#endif
            return Assembly.Load(stream.ToArray());
        }

#if NETCOREAPP
        private sealed class HostLoadContext : System.Runtime.Loader.AssemblyLoadContext
        {
            private readonly Assembly[] dependencies;

            internal HostLoadContext(Assembly[] dependencies) : base(isCollectible: true) =>
                this.dependencies = dependencies;

            protected override Assembly Load(System.Reflection.AssemblyName name) =>
                dependencies.FirstOrDefault(assembly => assembly.FullName == name.FullName);
        }
#endif
    }
}
#endif
