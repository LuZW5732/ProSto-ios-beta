using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Reflection;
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

    [AttributeUsage(AttributeTargets.Class | AttributeTargets.Method | AttributeTargets.Delegate, AllowMultiple = true)]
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
        public readonly ReadOnlyCollection<Patch> InnerPrefixes;
        public readonly ReadOnlyCollection<Patch> InnerPostfixes;

        public Patches(Patch[] prefixes, Patch[] postfixes, Patch[] transpilers, Patch[] finalizers,
            Patch[] innerprefixes, Patch[] innerpostfixes)
        {
            Prefixes = Freeze(prefixes);
            Postfixes = Freeze(postfixes);
            Transpilers = Freeze(transpilers);
            Finalizers = Freeze(finalizers);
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
        internal static Func<Assembly, string, MethodBase, HarmonyMethod, HarmonyMethod, HarmonyMethod, MethodInfo> PatchSingle;
        internal static Action<Assembly, string, MethodBase, HarmonyPatchType, string> UnpatchSingleByType;
        internal static Action<Assembly, MethodBase, MethodInfo> UnpatchSingleByMethod;
        internal static Action<Assembly, string> RemovePatches;
        internal static Func<Assembly, string, IEnumerable<MethodBase>> QueryPatches;
        internal static Func<MethodBase, Patches> QueryPatchInfo;
        internal static Func<IEnumerable<MethodBase>> QueryAllPatchedMethods;
        public static bool DEBUG;
        public string Id { get; }

        public Harmony(string id)
        {
            if (string.IsNullOrWhiteSpace(id)) throw new ArgumentException("A Harmony ID is required.", nameof(id));
            Id = id;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        public void PatchAll()
        {
            var caller = Assembly.GetCallingAssembly();
            PatchAssembly(caller, Id, caller);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        public void PatchAll(Assembly assembly) => PatchAssembly(Assembly.GetCallingAssembly(), Id, assembly);

        [MethodImpl(MethodImplOptions.NoInlining)]
        public MethodInfo Patch(MethodBase original, HarmonyMethod prefix = null, HarmonyMethod postfix = null,
            HarmonyMethod transpiler = null, HarmonyMethod finalizer = null) =>
            ApplyPatch(Assembly.GetCallingAssembly(), original, prefix, postfix, transpiler, finalizer, null);

        [MethodImpl(MethodImplOptions.NoInlining)]
        public MethodInfo Patch(MethodBase original, HarmonyMethod prefix, HarmonyMethod postfix,
            HarmonyMethod transpiler, HarmonyMethod finalizer, HarmonyMethod ilmanipulator) =>
            ApplyPatch(Assembly.GetCallingAssembly(), original, prefix, postfix, transpiler, finalizer, ilmanipulator);

        private MethodInfo ApplyPatch(Assembly caller, MethodBase original, HarmonyMethod prefix, HarmonyMethod postfix,
            HarmonyMethod transpiler, HarmonyMethod finalizer, HarmonyMethod ilmanipulator)
        {
            if (transpiler != null || ilmanipulator != null)
                throw new NotSupportedException("The static Harmony backend does not support IL rewriting.");
            return PatchSingle(caller, Id, original, prefix, postfix, finalizer);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        public void Unpatch(MethodBase original, HarmonyPatchType type, string harmonyID = "*") =>
            UnpatchSingleByType(Assembly.GetCallingAssembly(), Id, original, type, harmonyID);

        [MethodImpl(MethodImplOptions.NoInlining)]
        public void Unpatch(MethodBase original, MethodInfo patch) =>
            UnpatchSingleByMethod(Assembly.GetCallingAssembly(), original, patch);

        [MethodImpl(MethodImplOptions.NoInlining)]
        public void UnpatchAll(string harmonyID = null) => RemovePatches(Assembly.GetCallingAssembly(), harmonyID);

        [MethodImpl(MethodImplOptions.NoInlining)]
        public IEnumerable<MethodBase> GetPatchedMethods() => QueryPatches(Assembly.GetCallingAssembly(), Id);

        public static Patches GetPatchInfo(MethodBase method) => QueryPatchInfo?.Invoke(method);
        public static IEnumerable<MethodBase> GetAllPatchedMethods() =>
            QueryAllPatchedMethods?.Invoke() ?? Array.Empty<MethodBase>();
    }

    public static class AccessTools
    {
        public delegate ref F FieldRef<in T, F>(T instance);

        internal static Func<Type, string, Type, MethodInfo> FieldRefResolver;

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

        public static Type TypeByName(string name)
        {
            var type = Type.GetType(name, throwOnError: false);
            if (type != null) return type;

            var assemblies = AppDomain.CurrentDomain.GetAssemblies().Where(assembly =>
                !assembly.FullName.StartsWith("Microsoft.VisualStudio", StringComparison.Ordinal)).ToArray();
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

        public static List<FieldInfo> GetDeclaredFields(Type type) =>
            type?.GetFields(Declared).ToList() ?? new List<FieldInfo>();

        public static List<MethodInfo> GetDeclaredMethods(Type type) =>
            type?.GetMethods(Declared).ToList() ?? new List<MethodInfo>();

        public static List<PropertyInfo> GetDeclaredProperties(Type type) =>
            type?.GetProperties(Declared).ToList() ?? new List<PropertyInfo>();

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

        public static DelegateType MethodDelegate<DelegateType>(MethodInfo method, object instance, bool virtualCall)
            where DelegateType : Delegate => MethodDelegate<DelegateType>(method, instance, virtualCall, null);

        public static DelegateType MethodDelegate<DelegateType>(MethodInfo method, object instance = null,
            bool virtualCall = true, Type[] delegateArgs = null) where DelegateType : Delegate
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
    }
}
