using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Linq;
using System.Linq.Expressions;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;

[assembly: AssemblyVersion("2.4.2.0")]
[assembly: System.Runtime.CompilerServices.InternalsVisibleTo("Assembly-CSharp")]
[assembly: InternalsVisibleTo("Assembly-CSharp")]

namespace HarmonyLib
{
    public enum MethodType
    {
        Normal, Getter, Setter, Constructor, StaticConstructor, Enumerator, Async, Finalizer,
        EventAdd, EventRemove, OperatorImplicit, OperatorExplicit, OperatorUnaryPlus,
        OperatorUnaryNegation, OperatorLogicalNot, OperatorOnesComplement, OperatorIncrement,
        OperatorDecrement, OperatorTrue, OperatorFalse, OperatorAddition, OperatorSubtraction,
        OperatorMultiply, OperatorDivision, OperatorModulus, OperatorBitwiseAnd, OperatorBitwiseOr,
        OperatorExclusiveOr, OperatorLeftShift, OperatorRightShift, OperatorEquality,
        OperatorInequality, OperatorGreaterThan, OperatorLessThan, OperatorGreaterThanOrEqual,
        OperatorLessThanOrEqual, OperatorComma
    }

    public enum ArgumentType { Normal, Ref, Out, Pointer }
    public enum HarmonyPatchType { All, Prefix, Postfix, Transpiler, Finalizer, ReversePatch, InnerPrefix, InnerPostfix }
    public enum HarmonyReversePatchType { Original, Snapshot }
    public enum MethodDispatchType { VirtualCall, Call }

    public static class Priority
    {
        public const int Last = 0;
        public const int VeryLow = 100;
        public const int Low = 200;
        public const int LowerThanNormal = 300;
        public const int Normal = 400;
        public const int HigherThanNormal = 500;
        public const int High = 600;
        public const int VeryHigh = 700;
        public const int First = 800;
    }

    public class HarmonyAttribute : Attribute
    {
        public HarmonyMethod info = new HarmonyMethod();
    }

    [AttributeUsage(AttributeTargets.Class | AttributeTargets.Struct | AttributeTargets.Method | AttributeTargets.Delegate, AllowMultiple = true)]
    public class HarmonyPatch : HarmonyAttribute
    {
        public HarmonyPatch() { }
        public HarmonyPatch(Type declaringType) => info.declaringType = declaringType;
        public HarmonyPatch(Type declaringType, Type[] argumentTypes) : this(declaringType) => info.argumentTypes = argumentTypes;
        public HarmonyPatch(string methodName) => info.methodName = methodName;
        public HarmonyPatch(string methodName, params Type[] argumentTypes) : this(methodName) => info.argumentTypes = argumentTypes;
        public HarmonyPatch(string methodName, Type[] argumentTypes, ArgumentType[] argumentVariations)
            : this(methodName, ArgumentTypes(argumentTypes, argumentVariations)) { }
        public HarmonyPatch(Type declaringType, string methodName) : this(declaringType) => info.methodName = methodName;
        public HarmonyPatch(Type declaringType, string methodName, params Type[] argumentTypes)
            : this(declaringType, methodName) => info.argumentTypes = argumentTypes;
        public HarmonyPatch(Type declaringType, string methodName, Type[] argumentTypes, ArgumentType[] argumentVariations)
            : this(declaringType, methodName, ArgumentTypes(argumentTypes, argumentVariations)) { }
        public HarmonyPatch(MethodType methodType) => info.methodType = methodType;
        public HarmonyPatch(MethodType methodType, params Type[] argumentTypes) : this(methodType) => info.argumentTypes = argumentTypes;
        public HarmonyPatch(MethodType methodType, Type[] argumentTypes, ArgumentType[] argumentVariations)
            : this(methodType, ArgumentTypes(argumentTypes, argumentVariations)) { }
        public HarmonyPatch(Type declaringType, MethodType methodType) : this(declaringType) => info.methodType = methodType;
        public HarmonyPatch(Type declaringType, MethodType methodType, params Type[] argumentTypes)
            : this(declaringType, methodType) => info.argumentTypes = argumentTypes;
        public HarmonyPatch(Type declaringType, MethodType methodType, Type[] argumentTypes, ArgumentType[] argumentVariations)
            : this(declaringType, methodType, ArgumentTypes(argumentTypes, argumentVariations)) { }
        public HarmonyPatch(Type declaringType, string methodName, MethodType methodType)
            : this(declaringType, methodName) => info.methodType = methodType;
        public HarmonyPatch(string methodName, MethodType methodType) : this(methodName) => info.methodType = methodType;
        public HarmonyPatch(Type[] argumentTypes) => info.argumentTypes = argumentTypes;
        public HarmonyPatch(Type[] argumentTypes, ArgumentType[] argumentVariations)
            : this(ArgumentTypes(argumentTypes, argumentVariations)) { }
        public HarmonyPatch(string typeName, string methodName, MethodType methodType = MethodType.Normal)
            : this(AccessTools.TypeByName(typeName) ?? throw new TypeLoadException(typeName), methodName, methodType) { }

        private static Type[] ArgumentTypes(Type[] types, ArgumentType[] variations)
        {
            if (types == null || variations == null) return types;
            if (variations.Length > types.Length) throw new ArgumentException("More argument variations than argument types.");
            var result = (Type[])types.Clone();
            for (int i = 0; i < variations.Length; i++)
            {
                switch (variations[i])
                {
                    case ArgumentType.Ref:
                    case ArgumentType.Out: result[i] = result[i].MakeByRefType(); break;
                    case ArgumentType.Pointer: result[i] = result[i].MakePointerType(); break;
                }
            }
            return result;
        }
    }

    [AttributeUsage(AttributeTargets.Class | AttributeTargets.Struct)]
    public class HarmonyPatchCategory : HarmonyAttribute
    {
        public HarmonyPatchCategory(string category) => info.category = category;
    }

    [AttributeUsage(AttributeTargets.Class | AttributeTargets.Struct)]
    public class HarmonyPatchAll : HarmonyAttribute { }

    [AttributeUsage(AttributeTargets.Method)]
    public class HarmonyCleanup : Attribute { }

    [AttributeUsage(AttributeTargets.Class | AttributeTargets.Struct | AttributeTargets.Method)]
    public class HarmonyDebug : HarmonyAttribute
    {
        public HarmonyDebug() => info.debug = true;
    }

    [AttributeUsage(AttributeTargets.Parameter | AttributeTargets.Method | AttributeTargets.Class |
        AttributeTargets.Struct, AllowMultiple = true)]
    public class HarmonyArgument : Attribute
    {
        public string OriginalName { get; }
        public int Index { get; }
        public string NewName { get; }

        public HarmonyArgument(string originalName) : this(originalName, null) { }
        public HarmonyArgument(int index) : this(index, null) { }

        public HarmonyArgument(string originalName, string newName)
        {
            OriginalName = originalName;
            NewName = newName;
            Index = -1;
        }

        public HarmonyArgument(int index, string name)
        {
            Index = index;
            NewName = name;
        }
    }

    [AttributeUsage(AttributeTargets.Delegate, AllowMultiple = true)]
    public class HarmonyDelegate : HarmonyPatch
    {
        public HarmonyDelegate(Type declaringType) : base(declaringType) { }
        public HarmonyDelegate(Type declaringType, Type[] argumentTypes) : base(declaringType, argumentTypes) { }
        public HarmonyDelegate(Type declaringType, string methodName) : base(declaringType, methodName) { }
        public HarmonyDelegate(Type declaringType, string methodName, params Type[] argumentTypes)
            : base(declaringType, methodName, argumentTypes) { }
        public HarmonyDelegate(Type declaringType, string methodName, Type[] argumentTypes, ArgumentType[] argumentVariations)
            : base(declaringType, methodName, argumentTypes, argumentVariations) { }
        public HarmonyDelegate(Type declaringType, MethodDispatchType methodDispatchType)
            : base(declaringType, MethodType.Normal) => SetDispatch(methodDispatchType);
        public HarmonyDelegate(Type declaringType, MethodDispatchType methodDispatchType, params Type[] argumentTypes)
            : base(declaringType, MethodType.Normal, argumentTypes) => SetDispatch(methodDispatchType);
        public HarmonyDelegate(Type declaringType, MethodDispatchType methodDispatchType, Type[] argumentTypes,
            ArgumentType[] argumentVariations)
            : base(declaringType, MethodType.Normal, argumentTypes, argumentVariations) => SetDispatch(methodDispatchType);
        public HarmonyDelegate(Type declaringType, string methodName, MethodDispatchType methodDispatchType)
            : base(declaringType, methodName, MethodType.Normal) => SetDispatch(methodDispatchType);
        public HarmonyDelegate(string methodName) : base(methodName) { }
        public HarmonyDelegate(string methodName, params Type[] argumentTypes) : base(methodName, argumentTypes) { }
        public HarmonyDelegate(string methodName, Type[] argumentTypes, ArgumentType[] argumentVariations)
            : base(methodName, argumentTypes, argumentVariations) { }
        public HarmonyDelegate(string methodName, MethodDispatchType methodDispatchType)
            : base(methodName, MethodType.Normal) => SetDispatch(methodDispatchType);
        public HarmonyDelegate(MethodDispatchType methodDispatchType) => SetDispatch(methodDispatchType);
        public HarmonyDelegate(MethodDispatchType methodDispatchType, params Type[] argumentTypes)
            : base(MethodType.Normal, argumentTypes) => SetDispatch(methodDispatchType);
        public HarmonyDelegate(MethodDispatchType methodDispatchType, Type[] argumentTypes, ArgumentType[] argumentVariations)
            : base(MethodType.Normal, argumentTypes, argumentVariations) => SetDispatch(methodDispatchType);
        public HarmonyDelegate(Type[] argumentTypes) : base(argumentTypes) { }
        public HarmonyDelegate(Type[] argumentTypes, ArgumentType[] argumentVariations)
            : base(argumentTypes, argumentVariations) { }

        private void SetDispatch(MethodDispatchType dispatch) => info.nonVirtualDelegate = dispatch == MethodDispatchType.Call;
    }

    [AttributeUsage(AttributeTargets.Class | AttributeTargets.Struct | AttributeTargets.Method, AllowMultiple = true)]
    public class HarmonyReversePatch : HarmonyAttribute
    {
        public HarmonyReversePatch(HarmonyReversePatchType type = HarmonyReversePatchType.Original) =>
            info.reversePatchType = type;
    }

    [AttributeUsage(AttributeTargets.Class | AttributeTargets.Method)]
    public class HarmonyPriority : HarmonyAttribute
    {
        public HarmonyPriority(int priority) => info.priority = priority;
    }

    [AttributeUsage(AttributeTargets.Method)]
    public class HarmonyPrepare : Attribute { }

    [AttributeUsage(AttributeTargets.Method)]
    public class HarmonyPrefix : Attribute { }

    [AttributeUsage(AttributeTargets.Method)]
    public class HarmonyPostfix : Attribute { }

    [AttributeUsage(AttributeTargets.Method)]
    public class HarmonyTranspiler : Attribute { }

    [AttributeUsage(AttributeTargets.Method)]
    public class HarmonyFinalizer : Attribute { }

    [AttributeUsage(AttributeTargets.Method)]
    public class HarmonyTargetMethod : Attribute { }

    [AttributeUsage(AttributeTargets.Method)]
    public class HarmonyTargetMethods : Attribute { }

    [AttributeUsage(AttributeTargets.Class | AttributeTargets.Method)]
    public class HarmonyBefore : HarmonyAttribute
    {
        public HarmonyBefore(params string[] before) => info.before = before;
    }

    [AttributeUsage(AttributeTargets.Class | AttributeTargets.Method)]
    public class HarmonyAfter : HarmonyAttribute
    {
        public HarmonyAfter(params string[] after) => info.after = after;
    }

    public class HarmonyMethod
    {
        private static readonly FieldInfo[] MetadataFields = typeof(HarmonyMethod)
            .GetFields(BindingFlags.Public | BindingFlags.Instance)
            .Where(field => field.Name != nameof(method)).ToArray();

        public MethodInfo method;
        public string category;
        public Type declaringType;
        public string methodName;
        public MethodType? methodType;
        public Type[] argumentTypes;
        public int priority = -1;
        public string[] before;
        public string[] after;
        public HarmonyReversePatchType? reversePatchType;
        public bool? debug;
        public bool nonVirtualDelegate;

        public HarmonyMethod() { }
        public HarmonyMethod(MethodInfo method)
        {
            this.method = method ?? throw new ArgumentNullException(nameof(method));
            ApplyMetadata(this, method.GetCustomAttributes<HarmonyAttribute>(true).Select(attribute => attribute.info));
        }

        public HarmonyMethod(Delegate @delegate) : this(@delegate.Method) { }
        public HarmonyMethod(MethodInfo method, int priority = -1, string[] before = null,
            string[] after = null, bool? debug = null) : this(method)
        {
            this.priority = priority;
            this.before = before;
            this.after = after;
            this.debug = debug;
        }

        public HarmonyMethod(Delegate @delegate, int priority = -1, string[] before = null,
            string[] after = null, bool? debug = null) : this(@delegate.Method, priority, before, after, debug) { }

        public HarmonyMethod(Type methodType, string methodName, Type[] argumentTypes = null)
            : this(AccessTools.Method(methodType, methodName, argumentTypes) ??
                throw new ArgumentException("Harmony callback method not found: " + methodType + "." + methodName)) { }

        public static List<string> HarmonyFields() => MetadataFields.Select(field => field.Name).ToList();

        public static HarmonyMethod Merge(List<HarmonyMethod> attributes)
        {
            var result = new HarmonyMethod();
            if (attributes != null) ApplyMetadata(result, attributes);
            return result;
        }

        private static void ApplyMetadata(HarmonyMethod target, IEnumerable<HarmonyMethod> attributes)
        {
            foreach (var attribute in attributes)
            {
                target.category = attribute.category ?? target.category;
                target.declaringType = attribute.declaringType ?? target.declaringType;
                target.methodName = attribute.methodName ?? target.methodName;
                target.methodType = attribute.methodType ?? target.methodType;
                target.argumentTypes = attribute.argumentTypes ?? target.argumentTypes;
                if (attribute.priority != -1) target.priority = attribute.priority;
                target.before = attribute.before ?? target.before;
                target.after = attribute.after ?? target.after;
                target.reversePatchType = attribute.reversePatchType ?? target.reversePatchType;
                target.debug = attribute.debug ?? target.debug;
                target.nonVirtualDelegate = attribute.nonVirtualDelegate;
            }
        }

        public override string ToString() =>
            "HarmonyMethod[" + string.Join(", ", MetadataFields.Select(field => field.Name + "=" + field.GetValue(this))) + "]";

        public static implicit operator HarmonyMethod(MethodInfo method) => new HarmonyMethod(method);
        public static implicit operator HarmonyMethod(Delegate @delegate) => new HarmonyMethod(@delegate);
    }

    public class Patch : IComparable
    {
        public readonly int index;
        public readonly string owner;
        public readonly int priority;
        public readonly string[] before;
        public readonly string[] after;
        public readonly bool debug;
        public MethodInfo PatchMethod { get; set; }

        public Patch(MethodInfo patch, int index, string owner, int priority, string[] before, string[] after, bool debug)
        {
            PatchMethod = patch;
            this.index = index;
            this.owner = owner;
            this.priority = priority == -1 ? Priority.Normal : priority;
            this.before = before?.ToArray() ?? Array.Empty<string>();
            this.after = after?.ToArray() ?? Array.Empty<string>();
            this.debug = debug;
        }

        public Patch(HarmonyMethod method, int index, string owner)
            : this(method.method, index, owner, method.priority, method.before, method.after, method.debug ?? false) { }

        public MethodInfo GetMethod(MethodBase original) => PatchMethod;
        public override bool Equals(object obj) => obj is Patch other && PatchMethod == other.PatchMethod;
        public override int GetHashCode() => PatchMethod?.GetHashCode() ?? 0;

        public int CompareTo(object obj)
        {
            if (obj == null) return 1;
            if (!(obj is Patch other)) throw new ArgumentException("Expected a Harmony patch.", nameof(obj));
            int order = other.priority.CompareTo(priority);
            return order != 0 ? order : index.CompareTo(other.index);
        }
    }

    public class Patches
    {
        public readonly ReadOnlyCollection<Patch> Prefixes;
        public readonly ReadOnlyCollection<Patch> Postfixes;
        public readonly ReadOnlyCollection<Patch> Transpilers;
        public readonly ReadOnlyCollection<Patch> Finalizers;
        public readonly ReadOnlyCollection<Patch> ILManipulators;
        public readonly ReadOnlyCollection<Patch> InnerPrefixes;
        public readonly ReadOnlyCollection<Patch> InnerPostfixes;

        public Patches(Patch[] prefixes, Patch[] postfixes, Patch[] transpilers, Patch[] finalizers,
            Patch[] innerprefixes, Patch[] innerpostfixes)
        {
            Prefixes = Freeze(prefixes);
            Postfixes = Freeze(postfixes);
            Transpilers = Freeze(transpilers);
            Finalizers = Freeze(finalizers);
            ILManipulators = Freeze(null);
            InnerPrefixes = Freeze(innerprefixes);
            InnerPostfixes = Freeze(innerpostfixes);
        }

        public ReadOnlyCollection<string> Owners => Array.AsReadOnly(Prefixes.Concat(Postfixes).Concat(Transpilers)
            .Concat(Finalizers).Concat(InnerPrefixes).Concat(InnerPostfixes).Select(patch => patch.owner).Distinct().ToArray());

        private static ReadOnlyCollection<Patch> Freeze(Patch[] patches) =>
            Array.AsReadOnly(patches?.ToArray() ?? Array.Empty<Patch>());
    }

    public class Harmony
    {
        internal static Action<Assembly, string, Assembly> PatchAssembly;
        internal static Func<Assembly, Harmony, Type, bool, bool, List<MethodInfo>> ProcessClass;
        internal static Action<Assembly, Harmony, Assembly, string, bool> ProcessCategory;
        internal static Func<Assembly, string, MethodBase, HarmonyMethod, HarmonyMethod, HarmonyMethod, HarmonyMethod, MethodInfo> PatchSingle;
        internal static Action<Assembly, string, MethodBase, HarmonyPatchType, string> UnpatchSingleByType;
        internal static Action<Assembly, MethodBase, MethodInfo> UnpatchSingleByMethod;
        internal static Action<Assembly, string> RemovePatches;
        internal static Func<Assembly, string, IEnumerable<MethodBase>> QueryPatches;
        internal static Func<MethodBase, Patches> QueryPatchInfo;
        internal static Func<IEnumerable<MethodBase>> QueryAllPatchedMethods;
        private readonly Assembly ownerAssembly;
        public static bool DEBUG;
        public string Id { get; }

        [MethodImpl(MethodImplOptions.NoInlining)]
        public Harmony(string id)
        {
            if (string.IsNullOrWhiteSpace(id)) throw new ArgumentException("A Harmony ID is required.", nameof(id));
            Id = id;
            ownerAssembly = ResolveCaller(Assembly.GetCallingAssembly(), null);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        internal Assembly ResolveCaller(Assembly direct, Assembly hint = null)
        {
            if (IsCallerAssembly(direct)) return direct;

            var frames = new System.Diagnostics.StackTrace(1, false).GetFrames();
            if (frames != null)
            {
                foreach (var frame in frames)
                {
                    var assembly = frame.GetMethod()?.DeclaringType?.Assembly;
                    if (IsCallerAssembly(assembly)) return assembly;
                }
            }

            if (IsCallerAssembly(ownerAssembly)) return ownerAssembly;
            if (IsCallerAssembly(hint)) return hint;
            return direct;
        }

        private static bool IsCallerAssembly(Assembly assembly)
        {
            if (assembly == null || assembly == typeof(Harmony).Assembly) return false;
            var name = assembly.GetName().Name;
            return name != "mscorlib" && name != "netstandard" && name != "System" &&
                !name.StartsWith("System.", StringComparison.Ordinal);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        public void PatchAll()
        {
            var caller = ResolveCaller(Assembly.GetCallingAssembly());
            PatchAssembly(caller, Id, caller);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        public void PatchAll(Assembly assembly) => PatchAssembly(ResolveCaller(Assembly.GetCallingAssembly(), assembly), Id, assembly);

        [MethodImpl(MethodImplOptions.NoInlining)]
        public PatchClassProcessor CreateClassProcessor(Type type) =>
            new PatchClassProcessor(this, type, false, ResolveCaller(Assembly.GetCallingAssembly(), type?.Assembly));

        [MethodImpl(MethodImplOptions.NoInlining)]
        public PatchClassProcessor CreateClassProcessor(Type type, bool allowUnannotatedType) =>
            new PatchClassProcessor(this, type, allowUnannotatedType, ResolveCaller(Assembly.GetCallingAssembly(), type?.Assembly));

        [MethodImpl(MethodImplOptions.NoInlining)]
        public PatchProcessor CreateProcessor(MethodBase original) =>
            new PatchProcessor(this, original, ResolveCaller(Assembly.GetCallingAssembly()));

        [MethodImpl(MethodImplOptions.NoInlining)]
        public void PatchAllUncategorized() =>
            ProcessAssemblyCategory(Assembly.GetCallingAssembly(), null, string.Empty, false);

        [MethodImpl(MethodImplOptions.NoInlining)]
        public void PatchAllUncategorized(Assembly assembly = null) =>
            ProcessAssemblyCategory(Assembly.GetCallingAssembly(), assembly, string.Empty, false);

        [MethodImpl(MethodImplOptions.NoInlining)]
        public void PatchCategory(string category) =>
            ProcessAssemblyCategory(Assembly.GetCallingAssembly(), null, category, false);

        [MethodImpl(MethodImplOptions.NoInlining)]
        public void PatchCategory(Assembly assembly, string category) =>
            ProcessAssemblyCategory(Assembly.GetCallingAssembly(), assembly, category, false);

        [MethodImpl(MethodImplOptions.NoInlining)]
        public void UnpatchCategory(string category) =>
            ProcessAssemblyCategory(Assembly.GetCallingAssembly(), null, category, true);

        [MethodImpl(MethodImplOptions.NoInlining)]
        public void UnpatchCategory(Assembly assembly, string category) =>
            ProcessAssemblyCategory(Assembly.GetCallingAssembly(), assembly, category, true);

        private void ProcessAssemblyCategory(Assembly direct, Assembly assembly, string category, bool remove)
        {
            if (category == null) throw new ArgumentNullException(nameof(category));
            var caller = ResolveCaller(direct, assembly);
            ProcessCategory(caller, this, assembly ?? caller, category, remove);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        public MethodInfo Patch(MethodBase original, HarmonyMethod prefix = null, HarmonyMethod postfix = null,
            HarmonyMethod transpiler = null, HarmonyMethod finalizer = null) =>
            ApplyPatch(Assembly.GetCallingAssembly(), original, prefix, postfix, transpiler, finalizer, null);

        [MethodImpl(MethodImplOptions.NoInlining)]
        public MethodInfo Patch(MethodBase original, HarmonyMethod prefix, HarmonyMethod postfix,
            HarmonyMethod transpiler, HarmonyMethod finalizer, HarmonyMethod ilmanipulator) =>
            ApplyPatch(Assembly.GetCallingAssembly(), original, prefix, postfix, transpiler, finalizer, ilmanipulator);

        internal MethodInfo ApplyPatch(Assembly caller, MethodBase original, HarmonyMethod prefix, HarmonyMethod postfix,
            HarmonyMethod transpiler, HarmonyMethod finalizer, HarmonyMethod ilmanipulator)
        {
            if (ilmanipulator != null)
                throw new NotSupportedException("The static Harmony backend does not support ILManipulator patches.");
            var hint = prefix?.method?.DeclaringType?.Assembly ?? postfix?.method?.DeclaringType?.Assembly ??
                transpiler?.method?.DeclaringType?.Assembly ?? finalizer?.method?.DeclaringType?.Assembly;
            return PatchSingle(ResolveCaller(caller, hint), Id, original, prefix, postfix, transpiler, finalizer);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        public void Unpatch(MethodBase original, HarmonyPatchType type, string harmonyID = "*") =>
            UnpatchSingleByType(ResolveCaller(Assembly.GetCallingAssembly()), Id, original, type, harmonyID);

        [MethodImpl(MethodImplOptions.NoInlining)]
        public void Unpatch(MethodBase original, MethodInfo patch) =>
            UnpatchSingleByMethod(ResolveCaller(Assembly.GetCallingAssembly(), patch?.DeclaringType?.Assembly), original, patch);

        [MethodImpl(MethodImplOptions.NoInlining)]
        public void UnpatchAll(string harmonyID = null) => UnpatchAll(harmonyID, Assembly.GetCallingAssembly());

        [MethodImpl(MethodImplOptions.NoInlining)]
        public void UnpatchSelf() => UnpatchAll(Id, Assembly.GetCallingAssembly());

        private void UnpatchAll(string harmonyID, Assembly caller) =>
            RemovePatches(ResolveCaller(caller), harmonyID);

        [MethodImpl(MethodImplOptions.NoInlining)]
        public IEnumerable<MethodBase> GetPatchedMethods() => QueryPatches(ResolveCaller(Assembly.GetCallingAssembly()), Id);

        public static Patches GetPatchInfo(MethodBase method) => QueryPatchInfo?.Invoke(method);
        public static IEnumerable<MethodBase> GetAllPatchedMethods() =>
            QueryAllPatchedMethods?.Invoke() ?? Array.Empty<MethodBase>();

        public static bool HasAnyPatches(string harmonyID) =>
            GetAllPatchedMethods().Any(method => GetPatchInfo(method)?.Owners.Contains(harmonyID) == true);

        public static Dictionary<string, Version> VersionInfo(out Version currentVersion)
        {
            currentVersion = typeof(Harmony).Assembly.GetName().Version;
            var versions = new Dictionary<string, Version>(StringComparer.Ordinal);
            foreach (var method in GetAllPatchedMethods())
            {
                var patches = GetPatchInfo(method);
                if (patches == null) continue;
                foreach (var owner in patches.Owners)
                    versions[owner] = currentVersion;
            }
            return versions;
        }

        public static MethodBase GetOriginalMethod(MethodInfo replacement) => null;
    }

    public class PatchClassProcessor
    {
        private readonly Harmony instance;
        private readonly Type type;
        private readonly bool allowUnannotatedType;
        private readonly Assembly caller;

        public string Category { get; set; }

        [MethodImpl(MethodImplOptions.NoInlining)]
        public PatchClassProcessor(Harmony instance, Type type)
            : this(instance, type, false, instance?.ResolveCaller(Assembly.GetCallingAssembly(), type?.Assembly)) { }

        [MethodImpl(MethodImplOptions.NoInlining)]
        public PatchClassProcessor(Harmony instance, Type type, bool allowUnannotatedType)
            : this(instance, type, allowUnannotatedType, instance?.ResolveCaller(Assembly.GetCallingAssembly(), type?.Assembly)) { }

        internal PatchClassProcessor(Harmony instance, Type type, bool allowUnannotatedType, Assembly caller)
        {
            this.instance = instance ?? throw new ArgumentNullException(nameof(instance));
            this.type = type ?? throw new ArgumentNullException(nameof(type));
            this.allowUnannotatedType = allowUnannotatedType;
            this.caller = caller;
            Category = type.GetCustomAttribute<HarmonyPatchCategory>(false)?.info.category;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        public List<MethodInfo> Patch() => Process(Assembly.GetCallingAssembly(), false);

        [MethodImpl(MethodImplOptions.NoInlining)]
        public List<MethodInfo> PatchWithAttributes() => Process(Assembly.GetCallingAssembly(), false);

        [MethodImpl(MethodImplOptions.NoInlining)]
        public void Unpatch() => Process(Assembly.GetCallingAssembly(), true);

        private List<MethodInfo> Process(Assembly direct, bool remove) =>
            Harmony.ProcessClass(instance.ResolveCaller(direct, caller), instance, type, allowUnannotatedType, remove);
    }

    public class PatchProcessor
    {
        internal static Func<MethodBase, int, ILGenerator, List<CodeInstruction>> ReadInstructions;

        public static IEnumerable<KeyValuePair<OpCode, object>> ReadMethodBody(MethodBase method) =>
            ReadMethodBody(method, null);

        public static IEnumerable<KeyValuePair<OpCode, object>> ReadMethodBody(MethodBase method, ILGenerator generator) =>
            GetOriginalInstructions(method, generator)
                .Select(instruction => new KeyValuePair<OpCode, object>(instruction.opcode, instruction.operand)).ToList();

        public static List<CodeInstruction> GetOriginalInstructions(MethodBase original, ILGenerator generator = null) =>
            GetCurrentInstructions(original, 0, generator);

        public static List<CodeInstruction> GetCurrentInstructions(MethodBase original, int maxTranspilers = int.MaxValue,
            ILGenerator generator = null)
        {
            if (original == null) throw new ArgumentNullException(nameof(original));
            var read = ReadInstructions ?? throw new InvalidOperationException("The static Harmony IL reader is unavailable.");
            return read(original, maxTranspilers, generator);
        }

        private readonly Harmony instance;
        private readonly MethodBase original;
        private readonly Assembly caller;
        private HarmonyMethod prefix;
        private HarmonyMethod postfix;
        private HarmonyMethod transpiler;
        private HarmonyMethod finalizer;

        [MethodImpl(MethodImplOptions.NoInlining)]
        public PatchProcessor(Harmony instance, MethodBase original)
            : this(instance, original, instance?.ResolveCaller(Assembly.GetCallingAssembly())) { }

        internal PatchProcessor(Harmony instance, MethodBase original, Assembly caller)
        {
            this.instance = instance ?? throw new ArgumentNullException(nameof(instance));
            this.original = original ?? throw new ArgumentNullException(nameof(original));
            this.caller = caller;
        }

        public PatchProcessor AddPrefix(HarmonyMethod prefix)
        {
            this.prefix = prefix;
            return this;
        }

        public PatchProcessor AddPrefix(MethodInfo fixMethod) => AddPrefix(new HarmonyMethod(fixMethod));

        public PatchProcessor AddPostfix(HarmonyMethod postfix)
        {
            this.postfix = postfix;
            return this;
        }

        public PatchProcessor AddPostfix(MethodInfo fixMethod) => AddPostfix(new HarmonyMethod(fixMethod));

        public PatchProcessor AddTranspiler(HarmonyMethod transpiler)
        {
            this.transpiler = transpiler;
            return this;
        }

        public PatchProcessor AddTranspiler(MethodInfo fixMethod) => AddTranspiler(new HarmonyMethod(fixMethod));

        public PatchProcessor AddFinalizer(HarmonyMethod finalizer)
        {
            this.finalizer = finalizer;
            return this;
        }

        public PatchProcessor AddFinalizer(MethodInfo fixMethod) => AddFinalizer(new HarmonyMethod(fixMethod));

        [MethodImpl(MethodImplOptions.NoInlining)]
        public MethodInfo Patch() => instance.ApplyPatch(instance.ResolveCaller(Assembly.GetCallingAssembly(), caller),
            original, prefix, postfix, transpiler, finalizer, null);

        [MethodImpl(MethodImplOptions.NoInlining)]
        public PatchProcessor Unpatch(HarmonyPatchType type, string harmonyID)
        {
            Harmony.UnpatchSingleByType(instance.ResolveCaller(Assembly.GetCallingAssembly(), caller),
                instance.Id, original, type, harmonyID);
            return this;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        public PatchProcessor Unpatch(MethodInfo patch)
        {
            Harmony.UnpatchSingleByMethod(instance.ResolveCaller(Assembly.GetCallingAssembly(), caller), original, patch);
            return this;
        }

        public static Patches GetPatchInfo(MethodBase method) => Harmony.GetPatchInfo(method);
        public static IEnumerable<MethodBase> GetAllPatchedMethods() => Harmony.GetAllPatchedMethods();
    }

    public enum ExceptionBlockType
    {
        BeginExceptionBlock,
        BeginCatchBlock,
        BeginExceptFilterBlock,
        BeginFaultBlock,
        BeginFinallyBlock,
        EndExceptionBlock
    }

    public class ExceptionBlock
    {
        public ExceptionBlockType blockType;
        public Type catchType;

        public ExceptionBlock(ExceptionBlockType blockType, Type catchType = null)
        {
            this.blockType = blockType;
            this.catchType = catchType ?? typeof(object);
        }

        public override bool Equals(object obj) => obj is ExceptionBlock other &&
            blockType == other.blockType && catchType == other.catchType;

        public override int GetHashCode() => ((int)blockType * 397) ^ (catchType?.GetHashCode() ?? 0);

        public override string ToString() => blockType == ExceptionBlockType.BeginCatchBlock
            ? blockType + "(" + catchType + ")"
            : blockType.ToString();
    }

    public class CodeInstruction
    {
        public OpCode opcode;
        public object operand;
        public List<Label> labels = new List<Label>();
        public List<ExceptionBlock> blocks = new List<ExceptionBlock>();

        public CodeInstruction(OpCode opcode, object operand = null)
        {
            this.opcode = opcode;
            this.operand = operand;
        }

        public CodeInstruction(CodeInstruction instruction) : this(instruction.opcode, instruction.operand)
        {
            labels.AddRange(instruction.labels);
            blocks.AddRange(instruction.blocks);
        }

        public CodeInstruction Clone() => new CodeInstruction(opcode, operand);
        public CodeInstruction Clone(OpCode opcode) => new CodeInstruction(opcode, operand);
        public CodeInstruction Clone(object operand) => new CodeInstruction(opcode, operand);

        public static CodeInstruction Call(Type type, string name, Type[] parameters = null, Type[] generics = null) =>
            new CodeInstruction(OpCodes.Call, AccessTools.Method(type, name, parameters, generics) ??
                throw new ArgumentException("Harmony call target not found: " + type + "." + name));

        public static CodeInstruction Call(string typeColonMethodname, Type[] parameters = null, Type[] generics = null)
        {
            if (typeColonMethodname == null) throw new ArgumentNullException(nameof(typeColonMethodname));
            int separator = typeColonMethodname.IndexOf(':');
            if (separator <= 0 || separator == typeColonMethodname.Length - 1)
                throw new ArgumentException("Expected TypeName:MethodName.", nameof(typeColonMethodname));
            var type = AccessTools.TypeByName(typeColonMethodname.Substring(0, separator));
            return Call(type, typeColonMethodname.Substring(separator + 1), parameters, generics);
        }

        public static CodeInstruction Call(Expression<Action> expression) => Call((LambdaExpression)expression);
        public static CodeInstruction Call<T>(Expression<Action<T>> expression) => Call((LambdaExpression)expression);
        public static CodeInstruction Call<T, TResult>(Expression<Func<T, TResult>> expression) =>
            Call((LambdaExpression)expression);

        public static CodeInstruction Call(LambdaExpression expression)
        {
            if (!(expression?.Body is MethodCallExpression call))
                throw new ArgumentException("Expected a method call expression.", nameof(expression));
            return new CodeInstruction(OpCodes.Call, call.Method);
        }

        public static CodeInstruction CallClosure<T>(T closure) where T : Delegate
        {
            if (closure == null) throw new ArgumentNullException(nameof(closure));
            if (!closure.Method.IsStatic || closure.Target != null || closure.GetInvocationList().Length != 1)
                throw new NotSupportedException("Only a single unbound static delegate can become an IL call.");
            return new CodeInstruction(OpCodes.Call, closure.Method);
        }

        public static CodeInstruction LoadField(Type type, string name, bool useAddress = false)
        {
            var field = GetField(type, name);
            if (useAddress)
                return new CodeInstruction(field.IsStatic ? OpCodes.Ldsflda : OpCodes.Ldflda, field);
            return new CodeInstruction(field.IsStatic ? OpCodes.Ldsfld : OpCodes.Ldfld, field);
        }

        public static CodeInstruction StoreField(Type type, string name)
        {
            var field = GetField(type, name);
            return new CodeInstruction(field.IsStatic ? OpCodes.Stsfld : OpCodes.Stfld, field);
        }

        private static FieldInfo GetField(Type type, string name) =>
            AccessTools.Field(type, name) ?? throw new ArgumentException("Harmony field not found: " + type + "." + name);

        public static CodeInstruction LoadLocal(int index, bool useAddress = false)
        {
            if (useAddress) return Indexed(index, OpCodes.Ldloca_S, OpCodes.Ldloca);
            switch (index)
            {
                case 0: return new CodeInstruction(OpCodes.Ldloc_0);
                case 1: return new CodeInstruction(OpCodes.Ldloc_1);
                case 2: return new CodeInstruction(OpCodes.Ldloc_2);
                case 3: return new CodeInstruction(OpCodes.Ldloc_3);
                default: return Indexed(index, OpCodes.Ldloc_S, OpCodes.Ldloc);
            }
        }

        public static CodeInstruction StoreLocal(int index)
        {
            switch (index)
            {
                case 0: return new CodeInstruction(OpCodes.Stloc_0);
                case 1: return new CodeInstruction(OpCodes.Stloc_1);
                case 2: return new CodeInstruction(OpCodes.Stloc_2);
                case 3: return new CodeInstruction(OpCodes.Stloc_3);
                default: return Indexed(index, OpCodes.Stloc_S, OpCodes.Stloc);
            }
        }

        public static CodeInstruction LoadArgument(int index, bool useAddress = false)
        {
            if (useAddress) return Indexed(index, OpCodes.Ldarga_S, OpCodes.Ldarga);
            switch (index)
            {
                case 0: return new CodeInstruction(OpCodes.Ldarg_0);
                case 1: return new CodeInstruction(OpCodes.Ldarg_1);
                case 2: return new CodeInstruction(OpCodes.Ldarg_2);
                case 3: return new CodeInstruction(OpCodes.Ldarg_3);
                default: return Indexed(index, OpCodes.Ldarg_S, OpCodes.Ldarg);
            }
        }

        public static CodeInstruction StoreArgument(int index) => Indexed(index, OpCodes.Starg_S, OpCodes.Starg);

        private static CodeInstruction Indexed(int index, OpCode shortForm, OpCode longForm) =>
            index <= byte.MaxValue
                ? new CodeInstruction(shortForm, checked((byte)index))
                : new CodeInstruction(longForm, index);

        public bool HasBlock(ExceptionBlockType type) => blocks.Any(block => block.blockType == type);

        public override string ToString()
        {
            string formattedOperand;
            if (operand is string str) formattedOperand = "\"" + str.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";
            else if (operand is Label label) formattedOperand = FormatLabel(label);
            else if (operand is Label[] targets) formattedOperand = string.Join(", ", targets.Select(FormatLabel));
            else formattedOperand = Convert.ToString(operand, CultureInfo.InvariantCulture);

            var metadata = labels.Select(FormatLabel).Concat(blocks.Select(block => block.ToString())).ToArray();
            return opcode + " " + (operand == null ? "NULL" : formattedOperand) +
                (metadata.Length == 0 ? "" : " [" + string.Join(", ", metadata) + "]");
        }

        private static string FormatLabel(Label label) => "Label" + label.GetHashCode();
    }

    public static class CodeInstructionExtensions
    {
        public static bool IsValid(this OpCode code) => code.Size != 0;
        public static bool OpcodeIs(this CodeInstruction code, OpCode opcode) => code.opcode == opcode;
        public static bool Is(this CodeInstruction code, OpCode opcode) => code.OpcodeIs(opcode);
        public static bool Is(this CodeInstruction code, OpCode opcode, object operand) =>
            code.OpcodeIs(opcode) && code.OperandIs(operand);
        public static bool Is(this CodeInstruction code, OpCode opcode, MemberInfo operand) =>
            code.OpcodeIs(opcode) && code.OperandIs(operand);

        public static bool OperandIs(this CodeInstruction code, object value)
        {
            if (value == null) throw new ArgumentNullException(nameof(value));
            if (code.operand == null) return false;
            var valueType = Type.GetTypeCode(value.GetType());
            var operandType = Type.GetTypeCode(code.operand.GetType());
            if (operandType >= TypeCode.SByte && operandType <= TypeCode.Decimal)
            {
                if (valueType >= TypeCode.SByte && valueType <= TypeCode.UInt64)
                    return Convert.ToInt64(code.operand) == Convert.ToInt64(value);
                if (valueType >= TypeCode.Single && valueType <= TypeCode.Decimal)
                    return Convert.ToDouble(code.operand) == Convert.ToDouble(value);
            }
            return Equals(code.operand, value);
        }

        public static bool OperandIs(this CodeInstruction code, MemberInfo value)
        {
            if (value == null) throw new ArgumentNullException(nameof(value));
            return Equals(code.operand, value);
        }

        public static bool IsLdarg(this CodeInstruction code, int? n = null) =>
            (code.opcode == OpCodes.Ldarg || code.opcode == OpCodes.Ldarg_S ||
                code.opcode == OpCodes.Ldarg_0 || code.opcode == OpCodes.Ldarg_1 ||
                code.opcode == OpCodes.Ldarg_2 || code.opcode == OpCodes.Ldarg_3) &&
            (!n.HasValue || code.ArgumentIndex() == n.Value);

        public static bool IsLdarga(this CodeInstruction code, int? n = null) =>
            (code.opcode == OpCodes.Ldarga || code.opcode == OpCodes.Ldarga_S) &&
            (!n.HasValue || code.ArgumentIndex() == n.Value);

        public static bool IsStarg(this CodeInstruction code, int? n = null) =>
            (code.opcode == OpCodes.Starg || code.opcode == OpCodes.Starg_S) &&
            (!n.HasValue || code.ArgumentIndex() == n.Value);

        public static bool IsLdloc(this CodeInstruction code, LocalBuilder variable = null) =>
            (code.opcode == OpCodes.Ldloc || code.opcode == OpCodes.Ldloc_S ||
                code.opcode == OpCodes.Ldloca || code.opcode == OpCodes.Ldloca_S ||
                code.opcode == OpCodes.Ldloc_0 || code.opcode == OpCodes.Ldloc_1 ||
                code.opcode == OpCodes.Ldloc_2 || code.opcode == OpCodes.Ldloc_3) &&
            (variable == null || code.LocalIndex() == variable.LocalIndex);

        public static bool IsStloc(this CodeInstruction code, LocalBuilder variable = null) =>
            (code.opcode == OpCodes.Stloc || code.opcode == OpCodes.Stloc_S ||
                code.opcode == OpCodes.Stloc_0 || code.opcode == OpCodes.Stloc_1 ||
                code.opcode == OpCodes.Stloc_2 || code.opcode == OpCodes.Stloc_3) &&
            (variable == null || code.LocalIndex() == variable.LocalIndex);

        public static bool LoadsConstant(this CodeInstruction code) =>
            code.LoadsInteger() || code.opcode == OpCodes.Ldc_R4 || code.opcode == OpCodes.Ldc_R8 ||
            code.opcode == OpCodes.Ldstr || code.opcode == OpCodes.Ldnull;

        private static bool LoadsInteger(this CodeInstruction code) =>
            (code.opcode.Value >= OpCodes.Ldc_I4_M1.Value && code.opcode.Value <= OpCodes.Ldc_I4_8.Value) ||
            code.opcode == OpCodes.Ldc_I4 || code.opcode == OpCodes.Ldc_I4_S || code.opcode == OpCodes.Ldc_I8;

        public static bool LoadsConstant(this CodeInstruction code, long number)
        {
            if (!code.LoadsInteger()) return false;
            if (code.opcode.Value <= OpCodes.Ldc_I4_8.Value)
                return number == code.opcode.Value - OpCodes.Ldc_I4_0.Value;
            if (code.opcode == OpCodes.Ldc_I4_S && code.operand is byte encoded)
                return number == unchecked((sbyte)encoded);
            return number == Convert.ToInt64(code.operand);
        }

        public static bool LoadsConstant(this CodeInstruction code, double number) =>
            (code.opcode == OpCodes.Ldc_R4 || code.opcode == OpCodes.Ldc_R8) && number == Convert.ToDouble(code.operand);

        public static bool LoadsConstant(this CodeInstruction code, Enum e) =>
            code.LoadsConstant(Convert.ToInt64(e));

        public static bool LoadsConstant(this CodeInstruction code, string str) =>
            code.opcode == OpCodes.Ldstr && Equals(code.operand, str);

        public static bool LoadsField(this CodeInstruction code, FieldInfo field, bool byAddress = false)
        {
            if (field == null) throw new ArgumentNullException(nameof(field));
            var opcode = byAddress ? (field.IsStatic ? OpCodes.Ldsflda : OpCodes.Ldflda) :
                (field.IsStatic ? OpCodes.Ldsfld : OpCodes.Ldfld);
            return code.Is(opcode, field);
        }

        public static bool StoresField(this CodeInstruction code, FieldInfo field)
        {
            if (field == null) throw new ArgumentNullException(nameof(field));
            return code.Is(field.IsStatic ? OpCodes.Stsfld : OpCodes.Stfld, field);
        }

        public static bool Calls(this CodeInstruction code, MethodInfo method) =>
            (code.opcode == OpCodes.Call || code.opcode == OpCodes.Callvirt) && code.OperandIs(method);

        public static bool Branches(this CodeInstruction code, out Label? label)
        {
            var opcode = code.opcode;
            if ((opcode.OperandType == OperandType.InlineBrTarget || opcode.OperandType == OperandType.ShortInlineBrTarget) &&
                opcode != OpCodes.Leave && opcode != OpCodes.Leave_S)
            {
                label = (Label)code.operand;
                return true;
            }
            label = null;
            return false;
        }

        public static int LocalIndex(this CodeInstruction code)
        {
            if (code.opcode == OpCodes.Ldloc_0 || code.opcode == OpCodes.Stloc_0) return 0;
            if (code.opcode == OpCodes.Ldloc_1 || code.opcode == OpCodes.Stloc_1) return 1;
            if (code.opcode == OpCodes.Ldloc_2 || code.opcode == OpCodes.Stloc_2) return 2;
            if (code.opcode == OpCodes.Ldloc_3 || code.opcode == OpCodes.Stloc_3) return 3;
            if (!code.IsLdloc() && !code.IsStloc())
                throw new ArgumentException("The instruction does not access a local.", nameof(code));
            return code.operand is LocalBuilder local ? local.LocalIndex : Convert.ToInt32(code.operand);
        }

        public static int ArgumentIndex(this CodeInstruction code)
        {
            if (code.opcode == OpCodes.Ldarg_0) return 0;
            if (code.opcode == OpCodes.Ldarg_1) return 1;
            if (code.opcode == OpCodes.Ldarg_2) return 2;
            if (code.opcode == OpCodes.Ldarg_3) return 3;
            if (!code.IsLdarg() && !code.IsLdarga() && !code.IsStarg())
                throw new ArgumentException("The instruction does not access an argument.", nameof(code));
            return Convert.ToInt32(code.operand);
        }

        public static List<Label> Labels(this CodeInstruction code) => code.labels;
        public static List<ExceptionBlock> Blocks(this CodeInstruction code) => code.blocks;

        public static CodeInstruction WithLabels(this CodeInstruction code, params Label[] labels) =>
            code.WithLabels((IEnumerable<Label>)labels);

        public static CodeInstruction WithLabels(this CodeInstruction code, IEnumerable<Label> labels)
        {
            code.labels.AddRange(labels);
            return code;
        }

        public static List<Label> ExtractLabels(this CodeInstruction code)
        {
            var result = new List<Label>(code.labels);
            code.labels.Clear();
            return result;
        }

        public static CodeInstruction MoveLabelsTo(this CodeInstruction code, CodeInstruction other)
        {
            other.MoveLabelsFrom(code);
            return code;
        }

        public static CodeInstruction MoveLabelsFrom(this CodeInstruction code, CodeInstruction other) =>
            code.WithLabels(other.ExtractLabels());

        public static CodeInstruction WithBlocks(this CodeInstruction code, params ExceptionBlock[] blocks) =>
            code.WithBlocks((IEnumerable<ExceptionBlock>)blocks);

        public static CodeInstruction WithBlocks(this CodeInstruction code, IEnumerable<ExceptionBlock> blocks)
        {
            code.blocks.AddRange(blocks);
            return code;
        }

        public static List<ExceptionBlock> ExtractBlocks(this CodeInstruction code)
        {
            var result = new List<ExceptionBlock>(code.blocks);
            code.blocks.Clear();
            return result;
        }

        public static CodeInstruction MoveBlocksTo(this CodeInstruction code, CodeInstruction other)
        {
            other.MoveBlocksFrom(code);
            return code;
        }

        public static CodeInstruction MoveBlocksFrom(this CodeInstruction code, CodeInstruction other) =>
            code.WithBlocks(other.ExtractBlocks());
    }

    public static class Transpilers
    {
        public static IEnumerable<CodeInstruction> MethodReplacer(this IEnumerable<CodeInstruction> instructions,
            MethodBase from, MethodBase to)
        {
            if (from == null) throw new ArgumentNullException(nameof(from));
            if (to == null) throw new ArgumentNullException(nameof(to));
            foreach (var instruction in instructions)
            {
                if (instruction.operand is MethodBase method && method == from)
                {
                    instruction.opcode = to is ConstructorInfo ? OpCodes.Newobj : OpCodes.Call;
                    instruction.operand = to;
                }
                yield return instruction;
            }
        }

        public static IEnumerable<CodeInstruction> Manipulator(this IEnumerable<CodeInstruction> instructions,
            Func<CodeInstruction, bool> predicate, Action<CodeInstruction> action)
        {
            foreach (var instruction in instructions)
            {
                if (predicate(instruction)) action(instruction);
                yield return instruction;
            }
        }

        public static IEnumerable<CodeInstruction> DebugLogger(this IEnumerable<CodeInstruction> instructions,
            string text)
        {
            yield return new CodeInstruction(OpCodes.Ldstr, text);
            yield return CodeInstruction.Call(typeof(Console), nameof(Console.WriteLine), new[] { typeof(string) });
            foreach (var instruction in instructions) yield return instruction;
        }
    }

    public static class AccessTools
    {
        public delegate ref F FieldRef<in T, F>(T instance);
        public delegate ref F FieldRef<F>();

        internal static Func<Type, string, Type, MethodInfo> FieldRefResolver;
        internal static Func<FieldInfo, Type, MethodInfo> StaticFieldRefResolver;

        public static FieldRef<T, F> FieldRefAccess<T, F>(string fieldName)
        {
            var resolve = FieldRefResolver ?? throw new InvalidOperationException("The static FieldRef backend is unavailable.");
            var accessor = resolve(typeof(T), fieldName, typeof(F));
            return (FieldRef<T, F>)Delegate.CreateDelegate(typeof(FieldRef<T, F>), accessor);
        }

        private const BindingFlags AnyMember = BindingFlags.Public | BindingFlags.NonPublic |
            BindingFlags.Instance | BindingFlags.Static | BindingFlags.GetField | BindingFlags.SetField |
            BindingFlags.GetProperty | BindingFlags.SetProperty;
        private const BindingFlags Declared = AnyMember | BindingFlags.DeclaredOnly;

        public static IEnumerable<Assembly> AllAssemblies() =>
            AppDomain.CurrentDomain.GetAssemblies().Where(assembly =>
                !assembly.FullName.StartsWith("Microsoft.VisualStudio", StringComparison.Ordinal));

        public static IEnumerable<Type> AllTypes() => AllAssemblies().SelectMany(GetTypesFromAssembly);

        public static Type TypeByName(string name)
        {
            var type = Type.GetType(name, throwOnError: false);
            if (type != null) return type;

            var assemblies = AllAssemblies().ToArray();
            foreach (var assembly in assemblies)
            {
                type = assembly.GetType(name, throwOnError: false);
                if (type != null) return type;
            }

            var types = assemblies.SelectMany(GetTypesFromAssembly).ToArray();
            return types.FirstOrDefault(candidate => candidate.FullName == name) ??
                types.FirstOrDefault(candidate => candidate.Name == name);
        }

        public static Type[] GetTypesFromAssembly(Assembly assembly)
        {
            try { return assembly.GetTypes(); }
            catch (ReflectionTypeLoadException error)
            {
                return error.Types.Where(type => type != null).ToArray();
            }
        }

        public static Type Inner(Type type, string name)
        {
            if (string.IsNullOrEmpty(name)) return null;
            for (var declaring = type; declaring != null; declaring = declaring.BaseType)
            {
                var inner = declaring.GetNestedType(name, AnyMember);
                if (inner != null) return inner;
            }
            return null;
        }

        public static IEnumerable<Type> InnerTypes(Type type) => type.GetNestedTypes(AnyMember);

        public static FieldInfo DeclaredField(Type type, string name) =>
            string.IsNullOrEmpty(name) ? null : type?.GetField(name, Declared);

        public static FieldInfo Field(Type type, string name)
        {
            if (string.IsNullOrEmpty(name)) return null;
            for (var declaring = type; declaring != null; declaring = declaring.BaseType)
            {
                var field = declaring.GetField(name, Declared);
                if (field != null) return field;
            }
            return null;
        }

        public static MethodInfo Method(Type type, string name, Type[] parameters = null, Type[] generics = null)
        {
            for (var declaring = type; declaring != null; declaring = declaring.BaseType)
            {
                var method = DeclaredMethod(declaring, name, parameters, generics);
                if (method != null) return method;
            }
            return null;
        }

        public static MethodInfo DeclaredMethod(Type type, string name, Type[] parameters = null, Type[] generics = null)
        {
            if (type == null || string.IsNullOrEmpty(name)) return null;
            var methods = type.GetMethods(Declared).Where(method => method.Name == name);
            if (parameters != null)
                methods = methods.Where(method => method.GetParameters().Select(p => p.ParameterType).SequenceEqual(parameters));
            var candidates = methods.ToArray();
            if (candidates.Length == 0) return null;
            if (candidates.Length != 1) throw new AmbiguousMatchException(type.FullName + "." + name);
            return generics == null ? candidates[0] : candidates[0].MakeGenericMethod(generics);
        }

        public static MethodInfo PropertyGetter(Type type, string name) => Property(type, name)?.GetGetMethod(true);
        public static MethodInfo PropertySetter(Type type, string name) => Property(type, name)?.GetSetMethod(true);

        public static PropertyInfo DeclaredProperty(Type type, string name) =>
            string.IsNullOrEmpty(name) ? null : type?.GetProperty(name, Declared);

        public static PropertyInfo Property(Type type, string name)
        {
            if (string.IsNullOrEmpty(name)) return null;
            for (var declaring = type; declaring != null; declaring = declaring.BaseType)
            {
                var property = declaring.GetProperty(name, AnyMember);
                if (property != null) return property;
            }
            return null;
        }

        public static object CreateInstance(Type type)
        {
            if (type == null) throw new ArgumentNullException(nameof(type));
            var constructor = type.GetConstructor(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
                null, CallingConventions.Any, Type.EmptyTypes, null);
            if (constructor != null) return constructor.Invoke(null);
#if NET8_0_OR_GREATER
            return RuntimeHelpers.GetUninitializedObject(type);
#else
            return System.Runtime.Serialization.FormatterServices.GetUninitializedObject(type);
#endif
        }

        public static T CreateInstance<T>() => CreateInstance(typeof(T)) is T instance ? instance : default(T);

        public static List<ConstructorInfo> GetDeclaredConstructors(Type type, bool? searchForStatic = null)
        {
            var flags = Declared;
            if (searchForStatic.HasValue)
                flags &= searchForStatic.Value ? ~BindingFlags.Instance : ~BindingFlags.Static;
            return type?.GetConstructors(flags).ToList() ?? new List<ConstructorInfo>();
        }

        public static List<FieldInfo> GetDeclaredFields(Type type) =>
            type?.GetFields(Declared).ToList() ?? new List<FieldInfo>();

        public static List<MethodInfo> GetDeclaredMethods(Type type) =>
            type?.GetMethods(Declared).ToList() ?? new List<MethodInfo>();

        public static List<PropertyInfo> GetDeclaredProperties(Type type) =>
            type?.GetProperties(Declared).ToList() ?? new List<PropertyInfo>();

        public static List<string> FieldNames(Type type) => GetDeclaredFields(type).Select(field => field.Name).ToList();
        public static List<string> PropertyNames(Type type) => GetDeclaredProperties(type).Select(property => property.Name).ToList();
        public static List<string> MethodNames(Type type) => GetDeclaredMethods(type).Select(method => method.Name).ToList();

        public static List<string> GetFieldNames(Type type) => FieldNames(type);
        public static List<string> GetPropertyNames(Type type) => PropertyNames(type);
        public static List<string> GetMethodNames(Type type) => MethodNames(type);

        public static List<FieldInfo> AllFields(Type type) => AllMembers(type, GetDeclaredFields);
        public static List<MethodInfo> AllMethods(Type type) => AllMembers(type, GetDeclaredMethods);
        public static List<PropertyInfo> AllProperties(Type type) => AllMembers(type, GetDeclaredProperties);

        private static List<T> AllMembers<T>(Type type, Func<Type, List<T>> getDeclaredMembers)
        {
            var members = new List<T>();
            for (var declaring = type; declaring != null; declaring = declaring.BaseType)
                members.AddRange(getDeclaredMembers(declaring));
            return members;
        }

        public static MethodInfo FirstMethod(Type type, Func<MethodInfo, bool> predicate) =>
            predicate == null ? null : type?.GetMethods(Declared).FirstOrDefault(predicate);

        public static ConstructorInfo FirstConstructor(Type type, Func<ConstructorInfo, bool> predicate) =>
            predicate == null ? null : type?.GetConstructors(Declared).FirstOrDefault(predicate);

        public static PropertyInfo FirstProperty(Type type, Func<PropertyInfo, bool> predicate) =>
            predicate == null ? null : type?.GetProperties(Declared).FirstOrDefault(predicate);

        public static Type FirstInner(Type type, Func<Type, bool> predicate) =>
            predicate == null ? null : type?.GetNestedTypes(AnyMember).FirstOrDefault(predicate);

        public static TDelegate HarmonyDelegate<TDelegate>(object instance = null) where TDelegate : Delegate
        {
            // HarmonyDelegate derives from HarmonyPatch, which can also supply MethodType.
            var attributes = typeof(TDelegate).GetCustomAttributes<HarmonyPatch>(false)
                .Select(attribute => attribute.info).ToList();
            var info = HarmonyMethod.Merge(attributes);
            var method = ResolveDelegateMethod(info, typeof(TDelegate), instance == null);
            if (method == null)
                throw new ArgumentException("Delegate target not found for " + typeof(TDelegate).FullName);
            return MethodDelegate<TDelegate>(method, instance, !info.nonVirtualDelegate, info.argumentTypes);
        }

        private static MethodInfo ResolveDelegateMethod(HarmonyMethod info, Type delegateType, bool unbound)
        {
            var type = info.declaringType;
            if (type == null) return null;
            var name = info.methodName;
            var kind = info.methodType ?? MethodType.Normal;
            switch (kind)
            {
                case MethodType.Normal: break;
                case MethodType.Getter:
                case MethodType.Setter:
                    if (!string.IsNullOrEmpty(name))
                        return kind == MethodType.Getter ? PropertyGetter(type, name) : PropertySetter(type, name);
                    var indices = info.argumentTypes;
                    if (indices == null)
                    {
                        var parameters = delegateType.GetMethod("Invoke").GetParameters().Skip(unbound ? 1 : 0);
                        if (kind == MethodType.Setter) parameters = parameters.SkipLast(1);
                        indices = parameters.Select(p => p.ParameterType).ToArray();
                    }
                    return kind == MethodType.Getter ? IndexerGetter(type, indices) : IndexerSetter(type, indices);
                case MethodType.EventAdd: return EventAdder(type, name);
                case MethodType.EventRemove: return EventRemover(type, name);
                case MethodType.Finalizer: return Finalizer(type);
                case MethodType.Enumerator:
                case MethodType.Async:
                    var original = Method(type, name, info.argumentTypes);
                    if (original == null) return null;
                    return kind == MethodType.Async ? AsyncMoveNext(original) : EnumeratorMoveNext(original);
                default:
                    if (kind < MethodType.OperatorImplicit || kind > MethodType.OperatorComma) return null;
                    name = "op_" + kind.ToString().Substring("Operator".Length);
                    break;
            }

            if (info.argumentTypes != null) return Method(type, name, info.argumentTypes);

            var signature = delegateType.GetMethod("Invoke").GetParameters().Select(p => p.ParameterType).ToArray();
            // Only an open instance target consumes the first parameter as its receiver.
            var method = Method(type, name, signature);
            if (!unbound || method?.IsStatic == true) return method;
            if (signature.Length == 0) return null;
            var open = Method(type, name, signature.Skip(1).ToArray());
            return open?.IsStatic == false ? open : null;
        }

        public static DelegateType MethodDelegate<DelegateType>(MethodInfo method, object instance = null, bool virtualCall = true)
            where DelegateType : Delegate => MethodDelegate<DelegateType>(method, instance, virtualCall, null);

        public static DelegateType MethodDelegate<DelegateType>(MethodInfo method, object instance = null,
            bool virtualCall = true, params Type[] delegateArgs) where DelegateType : Delegate
        {
            if (method == null) throw new ArgumentNullException(nameof(method));
            var delegateType = typeof(DelegateType);
            if (method.IsStatic) return (DelegateType)Delegate.CreateDelegate(delegateType, method);

            var declaring = method.DeclaringType;
            if (!virtualCall && declaring?.IsInterface == true)
                throw new ArgumentException("Interface methods must be called virtually.", nameof(virtualCall));
            if (!virtualCall && method.IsVirtual && !method.IsFinal && declaring?.IsSealed != true &&
                (instance == null || instance.GetType() != declaring))
                throw new NotSupportedException("A nonvirtual delegate for this method requires generated code.");

            if (instance != null)
                return (DelegateType)Delegate.CreateDelegate(delegateType, instance,
                    virtualCall ? method.GetBaseDefinition() : method);
            if (virtualCall && declaring != null)
            {
                var receiver = delegateType.GetMethod("Invoke").GetParameters().FirstOrDefault()?.ParameterType;
                if (!declaring.IsInterface && receiver?.IsInterface == true && receiver.IsAssignableFrom(declaring))
                {
                    var mapping = declaring.GetInterfaceMap(receiver);
                    var index = Array.IndexOf(mapping.TargetMethods, method);
                    if (index >= 0) method = mapping.InterfaceMethods[index];
                }
                else if (!declaring.IsInterface && !declaring.IsValueType)
                {
                    method = method.GetBaseDefinition();
                }
                else if (declaring.IsInterface && receiver?.IsByRef == true && receiver.GetElementType().IsValueType)
                {
                    var mapping = receiver.GetElementType().GetInterfaceMap(declaring);
                    var index = Array.IndexOf(mapping.InterfaceMethods, method);
                    if (index >= 0) method = mapping.TargetMethods[index];
                }
            }

            return (DelegateType)Delegate.CreateDelegate(delegateType, method);
        }

        public static ConstructorInfo Constructor(Type type, Type[] parameters = null, bool searchForStatic = false)
        {
            var flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly | BindingFlags.ExactBinding |
                (searchForStatic ? BindingFlags.Static : BindingFlags.Instance);
            return type?.GetConstructor(flags, null, parameters ?? Type.EmptyTypes, null);
        }

        public static MethodInfo Method(string typeColonName, Type[] parameters = null, Type[] generics = null)
        {
            var (type, name) = ParseMemberName(typeColonName);
            if (type == null || string.IsNullOrEmpty(name)) return null;

            MethodInfo method;
            try
            {
                method = parameters == null
                    ? FindIncludingBaseTypes(type, declaring => declaring.GetMethod(name, AnyMember))
                    : FindIncludingBaseTypes(type, declaring => declaring.GetMethod(name, AnyMember, null, parameters, null));
            }
            catch (AmbiguousMatchException) when (parameters == null)
            {
                method = FindIncludingBaseTypes(type,
                    declaring => declaring.GetMethod(name, AnyMember, null, Type.EmptyTypes, null));
                if (method == null) throw;
            }
            return generics == null ? method : method?.MakeGenericMethod(generics);
        }

        public static FieldInfo Field(string typeColonName)
        {
            var (type, name) = ParseMemberName(typeColonName);
            return FindIncludingBaseTypes(type, declaring => declaring.GetField(name, AnyMember));
        }

        public static PropertyInfo Property(string typeColonName)
        {
            var (type, name) = ParseMemberName(typeColonName);
            return FindIncludingBaseTypes(type, declaring => declaring.GetProperty(name, AnyMember));
        }

        public static PropertyInfo DeclaredProperty(string typeColonName)
        {
            var (type, name) = ParseMemberName(typeColonName);
            return type.GetProperty(name, Declared);
        }

        public static MethodInfo PropertyGetter(string typeColonName) => Property(typeColonName)?.GetGetMethod(true);
        public static MethodInfo PropertySetter(string typeColonName) => Property(typeColonName)?.GetSetMethod(true);
        public static MethodInfo DeclaredPropertyGetter(Type type, string name) => DeclaredProperty(type, name)?.GetGetMethod(true);
        public static MethodInfo DeclaredPropertyGetter(string typeColonName) => DeclaredProperty(typeColonName)?.GetGetMethod(true);
        public static MethodInfo DeclaredPropertySetter(Type type, string name) => DeclaredProperty(type, name)?.GetSetMethod(true);
        public static MethodInfo DeclaredPropertySetter(string typeColonName) => DeclaredProperty(typeColonName)?.GetSetMethod(true);

        public static ConstructorInfo Constructor(string typeColonName, Type[] parameters = null, bool searchForStatic = false)
        {
            if (typeColonName == null) throw new ArgumentNullException(nameof(typeColonName));
            var type = typeColonName.IndexOf(':') < 0 ? TypeByName(typeColonName) : ParseMemberName(typeColonName).type;
            return type == null ? null : FindIncludingBaseTypes(type,
                declaring => DeclaredConstructor(declaring, parameters, searchForStatic));
        }

        public static ConstructorInfo DeclaredConstructor(Type type, Type[] parameters = null, bool searchForStatic = false)
        {
            var flags = Declared & ~(searchForStatic ? BindingFlags.Instance : BindingFlags.Static);
            return type?.GetConstructor(flags, null, parameters ?? Type.EmptyTypes, null);
        }

        public static PropertyInfo Indexer(Type type, Type[] parameters = null) =>
            type == null ? null : FindIncludingBaseTypes(type, declaring => FindIndexer(declaring, parameters, AnyMember));

        public static PropertyInfo DeclaredIndexer(Type type, Type[] parameters = null) =>
            type == null ? null : FindIndexer(type, parameters, Declared);

        private static PropertyInfo FindIndexer(Type type, Type[] parameters, BindingFlags flags)
        {
            var properties = type.GetProperties(flags);
            if (parameters != null)
                return properties.FirstOrDefault(property => property.GetIndexParameters()
                    .Select(parameter => parameter.ParameterType).SequenceEqual(parameters));

            try
            {
                return properties.SingleOrDefault(property => property.GetIndexParameters().Length > 0);
            }
            catch (InvalidOperationException error)
            {
                throw new AmbiguousMatchException("Multiple possible indexers were found.", error);
            }
        }

        public static MethodInfo IndexerGetter(Type type, Type[] parameters = null) => Indexer(type, parameters)?.GetGetMethod(true);
        public static MethodInfo IndexerSetter(Type type, Type[] parameters = null) => Indexer(type, parameters)?.GetSetMethod(true);
        public static MethodInfo DeclaredIndexerGetter(Type type, Type[] parameters = null) => DeclaredIndexer(type, parameters)?.GetGetMethod(true);
        public static MethodInfo DeclaredIndexerSetter(Type type, Type[] parameters) => DeclaredIndexer(type, parameters)?.GetSetMethod(true);

        public static EventInfo Event(Type type, string name) =>
            type == null || string.IsNullOrEmpty(name) ? null :
                FindIncludingBaseTypes(type, declaring => declaring.GetEvent(name, AnyMember));

        public static EventInfo Event(string typeColonName)
        {
            var (type, name) = ParseMemberName(typeColonName);
            return FindIncludingBaseTypes(type, declaring => declaring.GetEvent(name, AnyMember));
        }

        public static EventInfo DeclaredEvent(Type type, string name) =>
            string.IsNullOrEmpty(name) ? null : type?.GetEvent(name, Declared);

        public static EventInfo DeclaredEvent(string typeColonName)
        {
            var (type, name) = ParseMemberName(typeColonName);
            return type.GetEvent(name, Declared);
        }

        public static MethodInfo EventAdder(Type type, string name) => Event(type, name)?.GetAddMethod(true);
        public static MethodInfo EventAdder(string typeColonName) => Event(typeColonName)?.GetAddMethod(true);
        public static MethodInfo EventRemover(Type type, string name) => Event(type, name)?.GetRemoveMethod(true);
        public static MethodInfo EventRemover(string typeColonName) => Event(typeColonName)?.GetRemoveMethod(true);
        public static MethodInfo DeclaredEventAdder(Type type, string name) => DeclaredEvent(type, name)?.GetAddMethod(true);
        public static MethodInfo DeclaredEventAdder(string typeColonName) => DeclaredEvent(typeColonName)?.GetAddMethod(true);
        public static MethodInfo DeclaredEventRemover(Type type, string name) => DeclaredEvent(type, name)?.GetRemoveMethod(true);
        public static MethodInfo DeclaredEventRemover(string typeColonName) => DeclaredEvent(typeColonName)?.GetRemoveMethod(true);

        public static MethodInfo Finalizer(Type type) => Method(type, "Finalize");
        public static MethodInfo DeclaredFinalizer(Type type) => DeclaredMethod(type, "Finalize");

        public static MethodInfo EnumeratorMoveNext(MethodBase method)
        {
            if (method == null) return null;
            var stateMachine = method.GetCustomAttribute<IteratorStateMachineAttribute>()?.StateMachineType;
            if (stateMachine != null)
                return Method(stateMachine, nameof(System.Collections.IEnumerator.MoveNext));

            var constructors = PatchProcessor.ReadMethodBody(method).Where(instruction => instruction.Key == OpCodes.Newobj)
                .Take(2).ToArray();
            if (constructors.Length != 1) return null;
            var constructor = constructors[0].Value as ConstructorInfo;
            return Method(constructor?.DeclaringType, nameof(System.Collections.IEnumerator.MoveNext));
        }

        public static MethodInfo AsyncMoveNext(MethodBase method) =>
            DeclaredMethod(method?.GetCustomAttribute<AsyncStateMachineAttribute>()?.StateMachineType,
                nameof(IAsyncStateMachine.MoveNext));

        public static T FindIncludingBaseTypes<T>(Type type, Func<Type, T> func) where T : class
        {
            do
            {
                var result = func(type);
                if (result != null) return result;
                type = type.BaseType;
            } while (type != null);
            return null;
        }

        public static T FindIncludingInnerTypes<T>(Type type, Func<Type, T> func) where T : class
        {
            var result = func(type);
            if (result != null) return result;
            foreach (var inner in InnerTypes(type))
            {
                result = FindIncludingInnerTypes(inner, func);
                if (result != null) return result;
            }
            return null;
        }

        public static Type GetReturnedType(MethodBase methodOrConstructor) =>
            methodOrConstructor is ConstructorInfo ? typeof(void) : ((MethodInfo)methodOrConstructor)?.ReturnType;

        public static Type GetUnderlyingType(this MemberInfo member)
        {
            switch (member.MemberType)
            {
                case MemberTypes.Event: return ((EventInfo)member).EventHandlerType;
                case MemberTypes.Field: return ((FieldInfo)member).FieldType;
                case MemberTypes.Method: return ((MethodInfo)member).ReturnType;
                case MemberTypes.Property: return ((PropertyInfo)member).PropertyType;
                default: throw new ArgumentException("Member must be an event, field, method or property.", nameof(member));
            }
        }

        public static object GetDefaultValue(Type type) => type?.IsValueType == true && !IsVoid(type)
            ? Activator.CreateInstance(type)
            : null;

        public static bool IsClass(Type type) => type != null && !type.IsValueType;
        public static bool IsStruct(Type type) => type?.IsValueType == true && !IsValue(type) && !IsVoid(type);
        public static bool IsValue(Type type) => type != null && (type.IsPrimitive || type.IsEnum);
        public static bool IsVoid(Type type) => type == typeof(void);
        public static bool IsStatic(Type type) => type != null && type.IsAbstract && type.IsSealed;
        public static bool IsOfNullableType<T>(T instance) => Nullable.GetUnderlyingType(typeof(T)) != null;
        public static bool IsDeclaredMember<T>(this T member) where T : MemberInfo => member.DeclaringType == member.ReflectedType;

        public static bool IsInteger(Type type)
        {
            var code = Type.GetTypeCode(type);
            return code == TypeCode.Byte || code == TypeCode.SByte || code == TypeCode.UInt16 || code == TypeCode.Int16 ||
                code == TypeCode.UInt32 || code == TypeCode.Int32 || code == TypeCode.UInt64 || code == TypeCode.Int64;
        }

        public static bool IsFloatingPoint(Type type)
        {
            var code = Type.GetTypeCode(type);
            return code == TypeCode.Decimal || code == TypeCode.Double || code == TypeCode.Single;
        }

        public static bool IsNumber(Type type) => IsInteger(type) || IsFloatingPoint(type);

        public static ref F StaticFieldRefAccess<T, F>(string fieldName) => ref StaticFieldRefAccess<F>(typeof(T), fieldName);

        public static ref F StaticFieldRefAccess<F>(string typeColonName)
        {
            var (type, name) = ParseMemberName(typeColonName);
            return ref StaticFieldRefAccess<F>(type, name);
        }

        public static ref F StaticFieldRefAccess<F>(Type type, string fieldName)
        {
            try
            {
                var field = Field(type, fieldName) ?? throw new MissingFieldException(type?.Name, fieldName);
                return ref BindStaticFieldRef<F>(field)();
            }
            catch (Exception error)
            {
                throw new ArgumentException($"Cannot bind static field {type}.{fieldName} as {typeof(F)}.", error);
            }
        }

        public static ref F StaticFieldRefAccess<T, F>(FieldInfo fieldInfo)
        {
            if (fieldInfo == null) throw new ArgumentNullException(nameof(fieldInfo));
            try
            {
                return ref BindStaticFieldRef<F>(fieldInfo)();
            }
            catch (Exception error)
            {
                throw new ArgumentException($"Cannot bind static field {fieldInfo} as {typeof(T)}, {typeof(F)}.", error);
            }
        }

        public static FieldRef<F> StaticFieldRefAccess<F>(FieldInfo fieldInfo)
        {
            if (fieldInfo == null) throw new ArgumentNullException(nameof(fieldInfo));
            try
            {
                return BindStaticFieldRef<F>(fieldInfo);
            }
            catch (Exception error)
            {
                throw new ArgumentException($"Cannot bind static field {fieldInfo} as {typeof(F)}.", error);
            }
        }

        private static FieldRef<F> BindStaticFieldRef<F>(FieldInfo field)
        {
            if (!field.IsStatic) throw new ArgumentException("The field must be static.", nameof(field));
            var resolve = StaticFieldRefResolver ?? throw new InvalidOperationException("The static FieldRef backend is unavailable.");
            var accessor = resolve(field, typeof(F));
            return (FieldRef<F>)Delegate.CreateDelegate(typeof(FieldRef<F>), accessor);
        }

        private static (Type type, string name) ParseMemberName(string typeColonName)
        {
            if (typeColonName == null) throw new ArgumentNullException(nameof(typeColonName));
            var parts = typeColonName.Split(':');
            if (parts.Length != 2)
                throw new ArgumentException("Use the format Namespace.Type:MemberName.", nameof(typeColonName));
            return (TypeByName(parts[0]), parts[1]);
        }
    }
}
