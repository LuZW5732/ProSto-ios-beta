#if PROSTO_INTERP
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Serialization;
using DseCecil;
using HarmonyLib;
using Cil = DseCecil.Cil;
using Op = DseCecil.Cil.OpCodes;
using Emit = System.Reflection.Emit;
using TranspilerEngine = PortHarmonyHooks.PortTranspilerEngine;

namespace ProbablyStolen.Port.Mods
{
    public static class PortIlInspectionShim
    {
        private static readonly ConditionalWeakTable<Emit.ILGenerator, IlGeneratorState> Generators =
            new ConditionalWeakTable<Emit.ILGenerator, IlGeneratorState>();

        private sealed class IlGeneratorState
        {
            public readonly List<Emit.LocalBuilder> Locals = new List<Emit.LocalBuilder>();
            public int NextLabel;
        }

        private static class LocalBuilderLayout
        {
            // Modern .NET exposes an abstract LocalBuilder with an internal concrete implementation.
            internal static readonly Type BuilderType = typeof(Emit.LocalBuilder).IsAbstract
                ? typeof(Emit.LocalBuilder).Assembly.GetType("System.Reflection.Emit.RuntimeLocalBuilder", throwOnError: true)
                : typeof(Emit.LocalBuilder);
            internal static readonly FieldInfo TypeField = FindField(typeof(Type), "type", "m_localType", "_localType");
            internal static readonly FieldInfo IndexField = FindField(typeof(int), "position", "m_localIndex", "_localIndex");
            internal static readonly FieldInfo PinnedField = FindField(typeof(bool), "is_pinned", "m_isPinned", "_isPinned");

            private static FieldInfo FindField(Type fieldType, params string[] names)
            {
                for (var type = BuilderType; type != null && typeof(LocalVariableInfo).IsAssignableFrom(type); type = type.BaseType)
                {
                    var field = type.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic |
                        BindingFlags.DeclaredOnly).FirstOrDefault(candidate => names.Contains(candidate.Name) &&
                        (candidate.FieldType == fieldType ||
                         (fieldType == typeof(int) && candidate.Name == "position" && candidate.FieldType == typeof(ushort))));
                    if (field != null) return field;
                }
                throw new MissingFieldException(BuilderType.FullName, string.Join(" / ", names));
            }
        }

        private static class LabelLayout
        {
            internal static readonly FieldInfo IdField = typeof(Emit.Label).GetFields(
                BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
                .Single(field => field.FieldType == typeof(int));
        }

#if UNITY_IOS || UNITY_EDITOR
        [UnityEngine.Scripting.Preserve]
#endif
        public static Emit.LocalBuilder DeclareLocal(Emit.ILGenerator generator, Type localType) =>
            DeclareLocal(generator, localType, false);

#if UNITY_IOS || UNITY_EDITOR
        [UnityEngine.Scripting.Preserve]
#endif
        public static Emit.LocalBuilder DeclareLocal(Emit.ILGenerator generator, Type localType, bool pinned)
        {
            if (generator == null) throw new ArgumentNullException(nameof(generator));
            if (localType == null) throw new ArgumentNullException(nameof(localType));
            var state = Generators.GetValue(generator, _ => new IlGeneratorState());
            lock (state)
            {
                int index = state.Locals.Count;
                var local = (Emit.LocalBuilder)FormatterServices.GetUninitializedObject(LocalBuilderLayout.BuilderType);
                LocalBuilderLayout.TypeField.SetValue(local, localType);
                LocalBuilderLayout.IndexField.SetValue(local, LocalBuilderLayout.IndexField.FieldType == typeof(ushort)
                    ? (object)checked((ushort)index) : index);
                LocalBuilderLayout.PinnedField.SetValue(local, pinned);
                if (local.LocalType != localType || local.LocalIndex != index || local.IsPinned != pinned)
                    throw new InvalidOperationException("Could not initialize transpiler local " + index);
                state.Locals.Add(local);
                return local;
            }
        }

#if UNITY_IOS || UNITY_EDITOR
        [UnityEngine.Scripting.Preserve]
#endif
        public static Emit.Label DefineLabel(Emit.ILGenerator generator)
        {
            if (generator == null) throw new ArgumentNullException(nameof(generator));
            var state = Generators.GetValue(generator, _ => new IlGeneratorState());
            lock (state)
                return CreateLabel(++state.NextLabel);
        }

        internal static Emit.Label CreateLabel(int id)
        {
            object boxed = default(Emit.Label);
            LabelLayout.IdField.SetValue(boxed, id);
            return (Emit.Label)boxed;
        }

        internal static Emit.LocalBuilder[] GetDeclaredLocals(Emit.ILGenerator generator)
        {
            if (generator == null || !Generators.TryGetValue(generator, out var state))
                return Array.Empty<Emit.LocalBuilder>();
            lock (state)
                return state.Locals.ToArray();
        }

        // Cecil reads method bodies lazily. Serialize access to each image's reader.
        private static readonly ConditionalWeakTable<Assembly, Lazy<PeImage>> LoadedImages =
            new ConditionalWeakTable<Assembly, Lazy<PeImage>>();
        private static ConditionalWeakTable<Assembly, Lazy<PeImage>> fileImages =
            new ConditionalWeakTable<Assembly, Lazy<PeImage>>();
        private static Func<Assembly, byte[]> sourceProvider;

        internal static Func<Assembly, byte[]> SourceProvider
        {
            get => sourceProvider;
            set
            {
                sourceProvider = value;
                fileImages = new ConditionalWeakTable<Assembly, Lazy<PeImage>>();
            }
        }

        internal static void RegisterLoadedImage(Assembly assembly, byte[] bytes) =>
            LoadedImages.GetValue(assembly, _ => new Lazy<PeImage>(() => new PeImage(bytes)));

        private static PeImage GetImage(Assembly assembly)
        {
            if (LoadedImages.TryGetValue(assembly, out var loaded)) return loaded.Value;
            return fileImages.GetValue(assembly, key => new Lazy<PeImage>(() =>
            {
                var bytes = ReadImage(key);
                return bytes == null ? null : new PeImage(bytes);
            })).Value;
        }

        private static byte[] ReadImage(Assembly assembly)
        {
            var bytes = SourceProvider?.Invoke(assembly);
            if (bytes != null) return bytes;
#if UNITY_IOS || UNITY_EDITOR
            var path = Path.Combine(UnityEngine.Application.streamingAssetsPath, "PortInterpreterMetadata",
                assembly.GetName().Name + ".dll.bytes");
            if (File.Exists(path)) return File.ReadAllBytes(path);
#endif
            if (assembly.IsDynamic) return null;
            var location = assembly.Location;
            return File.Exists(location) ? File.ReadAllBytes(location) : null;
        }

#if UNITY_IOS || UNITY_EDITOR
        [UnityEngine.Scripting.Preserve]
#endif
        public static Stream GetManifestResourceStream(Assembly assembly, string name)
        {
            if (assembly == null) throw new NullReferenceException();
            if (LoadedImages.TryGetValue(assembly, out var loaded))
                return ReadResourceStream(loaded.Value, name);
            return assembly.GetManifestResourceStream(name) ?? ReadResourceStream(GetImage(assembly), name);
        }

#if UNITY_IOS || UNITY_EDITOR
        [UnityEngine.Scripting.Preserve]
#endif
        public static Stream GetManifestResourceStream(Assembly assembly, Type type, string name)
        {
            if (assembly == null) throw new NullReferenceException();
            if (LoadedImages.TryGetValue(assembly, out var loaded))
                return ReadResourceStream(loaded.Value, GetResourceName(type, name));
            var nativeStream = assembly.GetManifestResourceStream(type, name);
            return nativeStream ?? ReadResourceStream(GetImage(assembly), GetResourceName(type, name));
        }

#if UNITY_IOS || UNITY_EDITOR
        [UnityEngine.Scripting.Preserve]
#endif
        public static string[] GetManifestResourceNames(Assembly assembly)
        {
            if (assembly == null) throw new NullReferenceException();
            if (LoadedImages.TryGetValue(assembly, out var loaded))
                return loaded.Value.GetResourceNames();
            var names = assembly.GetManifestResourceNames();
            return names?.Length > 0 ? names : GetImage(assembly)?.GetResourceNames() ?? Array.Empty<string>();
        }

#if UNITY_IOS || UNITY_EDITOR
        [UnityEngine.Scripting.Preserve]
#endif
        public static ManifestResourceInfo GetManifestResourceInfo(Assembly assembly, string resourceName)
        {
            if (assembly == null) throw new NullReferenceException();
            if (LoadedImages.TryGetValue(assembly, out var loaded))
                return ReadResourceInfo(loaded.Value, resourceName);
            return assembly.GetManifestResourceInfo(resourceName) ?? ReadResourceInfo(GetImage(assembly), resourceName);
        }

        private static string GetResourceName(Type type, string name)
        {
            if (type == null && name == null) throw new ArgumentNullException(nameof(type));
            string resourceNamespace = type?.Namespace;
            if (string.IsNullOrEmpty(resourceNamespace)) return name;
            return name == null ? resourceNamespace : resourceNamespace + "." + name;
        }

        private static Stream ReadResourceStream(PeImage image, string name)
        {
            var bytes = image?.ReadResource(name);
            return bytes == null ? null : new MemoryStream(bytes, writable: false);
        }

        private static ManifestResourceInfo ReadResourceInfo(PeImage image, string name) =>
            image?.HasResource(name) == true
                ? new ManifestResourceInfo(null, null, ResourceLocation.Embedded | ResourceLocation.ContainedInManifestFile)
                : null;

#if UNITY_IOS || UNITY_EDITOR
        [UnityEngine.Scripting.Preserve]
        public static UnityEngine.Vector3 GetMousePosition() => PortInput.mousePosition;
        [UnityEngine.Scripting.Preserve]
        public static UnityEngine.Vector2 GetMouseScrollDelta() => PortInput.mouseScrollDelta;
        [UnityEngine.Scripting.Preserve]
        public static bool GetMouseButton(int button) => PortInput.GetMouseButton(button);
        [UnityEngine.Scripting.Preserve]
        public static bool GetMouseButtonDown(int button) => PortInput.GetMouseButtonDown(button);
        [UnityEngine.Scripting.Preserve]
        public static bool GetMouseButtonUp(int button) => PortInput.GetMouseButtonUp(button);
        [UnityEngine.Scripting.Preserve]
        public static bool GetKey(UnityEngine.KeyCode key) => PortInput.GetKey(key);
        [UnityEngine.Scripting.Preserve]
        public static bool GetKeyDown(UnityEngine.KeyCode key) => PortInput.GetKeyDown(key);
        [UnityEngine.Scripting.Preserve]
        public static bool GetKeyUp(UnityEngine.KeyCode key) => PortInput.GetKeyUp(key);
        [UnityEngine.Scripting.Preserve]
        public static bool GetKey(string key) => PortInput.GetKey(key);
        [UnityEngine.Scripting.Preserve]
        public static bool GetKeyDown(string key) => PortInput.GetKeyDown(key);
        [UnityEngine.Scripting.Preserve]
        public static bool GetKeyUp(string key) => PortInput.GetKeyUp(key);
        [UnityEngine.Scripting.Preserve]
        public static bool GetAnyKeyDown() => PortInput.anyKeyDown;
#endif

        public static MethodBody GetMethodBody(MethodBase method)
        {
            var module = method.Module;
            var image = GetImage(module.Assembly);
            if (image == null) return method.GetMethodBody();
            lock (image)
            {
                var resolver = new TranspilerEngine.OperandResolver(method);
                var definition = TranspilerEngine.FindOriginal(image.Module, method, resolver);
                if (definition == null || !definition.HasBody || definition.RVA == 0) return null;
                var il = image.ReadMethodIl(definition.RVA, out int localSignature);
                var body = definition.Body;
                var locals = body.Variables.Select(local => (LocalVariableInfo)new PortLocalVariableInfo(
                    local.Index, resolver.ResolveType(local.VariableType), local.IsPinned)).ToArray();
                var clauses = body.ExceptionHandlers.Select(handler => (ExceptionHandlingClause)new PortExceptionHandlingClause(
                    handler, il.Length, handler.CatchType == null ? null : resolver.ResolveType(handler.CatchType))).ToArray();
                return new PortMethodBody(il, body.InitLocals, body.MaxStackSize, localSignature, locals, clauses);
            }
        }

        public static string ResolveString(Module module, int metadataToken)
        {
            var image = GetImage(module.Assembly);
            return image == null ? module.ResolveString(metadataToken) : image.ReadUserString(metadataToken);
        }

        public static MemberInfo ResolveMember(Module module, int metadataToken) =>
            ResolveMember(module, metadataToken, null, null);

        public static MemberInfo ResolveMember(Module module, int metadataToken, Type[] genericTypeArguments, Type[] genericMethodArguments) =>
            ResolveToken(module, metadataToken, genericTypeArguments, genericMethodArguments,
                static (source, token, types, methods) => source.ResolveMember(token, types, methods));

        public static MethodBase ResolveMethod(Module module, int metadataToken) =>
            ResolveMethod(module, metadataToken, null, null);

        public static MethodBase ResolveMethod(Module module, int metadataToken, Type[] genericTypeArguments, Type[] genericMethodArguments) =>
            ResolveToken(module, metadataToken, genericTypeArguments, genericMethodArguments,
                static (source, token, types, methods) => source.ResolveMethod(token, types, methods));

        public static FieldInfo ResolveField(Module module, int metadataToken) =>
            ResolveField(module, metadataToken, null, null);

        public static FieldInfo ResolveField(Module module, int metadataToken, Type[] genericTypeArguments, Type[] genericMethodArguments) =>
            ResolveToken(module, metadataToken, genericTypeArguments, genericMethodArguments,
                static (source, token, types, methods) => source.ResolveField(token, types, methods));

        public static Type ResolveType(Module module, int metadataToken) =>
            ResolveType(module, metadataToken, null, null);

        public static Type ResolveType(Module module, int metadataToken, Type[] genericTypeArguments, Type[] genericMethodArguments) =>
            ResolveToken(module, metadataToken, genericTypeArguments, genericMethodArguments,
                static (source, token, types, methods) => source.ResolveType(token, types, methods));

        private static T ResolveToken<T>(Module module, int metadataToken, Type[] typeArguments, Type[] methodArguments,
            Func<Module, int, Type[], Type[], T> nativeResolve) where T : MemberInfo
        {
            var image = GetImage(module.Assembly);
            if (image == null) return nativeResolve(module, metadataToken, typeArguments, methodArguments);
            lock (image)
            {
                var token = image.Module.LookupToken(metadataToken);
                var resolver = new TranspilerEngine.OperandResolver(module.Assembly, typeArguments, methodArguments);
                if (token is MethodReference method && typeof(T).IsAssignableFrom(typeof(MethodBase)))
                    return (T)(MemberInfo)resolver.ResolveMethod(method);
                if (token is FieldReference field && typeof(T).IsAssignableFrom(typeof(FieldInfo)))
                    return (T)(MemberInfo)resolver.ResolveField(field);
                if (token is TypeReference type && typeof(T).IsAssignableFrom(typeof(Type)))
                    return (T)(MemberInfo)resolver.ResolveType(type);
                throw new ArgumentException("Invalid " + typeof(T).Name + " token 0x" + metadataToken.ToString("X8"), nameof(metadataToken));
            }
        }

        internal static byte[] RewriteIfNeeded(byte[] imageBytes)
        {
            using var input = new MemoryStream(imageBytes, writable: false);
            using var resolver = new PortRewriteAssemblyResolver();
            using var module = ModuleDefinition.ReadModule(input, new ReaderParameters
            {
                ReadingMode = ReadingMode.Deferred,
                InMemory = true,
                AssemblyResolver = resolver
            });
            var imports = new Dictionary<MethodInfo, MethodReference>();
            TypeReference shimTypeRef = null;
            foreach (var type in module.GetTypes())
            foreach (var method in type.Methods)
            {
                if (!method.HasBody) continue;
                foreach (var instruction in method.Body.Instructions)
                {
                    if (instruction.OpCode.Code != Cil.Code.Call && instruction.OpCode.Code != Cil.Code.Callvirt) continue;
                    if (!(instruction.Operand is MethodReference target)) continue;
                    if (instruction.OpCode.Code == Cil.Code.Callvirt && !target.HasThis) continue;
                    var replacement = GetReplacement(target);
                    if (replacement == null) continue;
                    if (!imports.TryGetValue(replacement, out var reference))
                    {
                        reference = ImportShimMethod(module, ref shimTypeRef, target, replacement.Name);
                        imports.Add(replacement, reference);
                    }
                    instruction.OpCode = Cil.OpCodes.Call;
                    instruction.Operand = reference;
                }
            }
            bool changed = imports.Count != 0;
            var selfTargets = FindSelfPatchTargets(module);
            if (selfTargets.Count != 0)
            {
                var runtime = new SelfPatchRuntime(module);
                foreach (var target in selfTargets)
                    WeaveSelfPatch(target, StaticModHooks.AllocateDynamicSlot(), runtime);
                changed = true;
            }
            if (!changed) return imageBytes;
            using var output = new MemoryStream();
            module.Write(output);
            return output.ToArray();
        }

        private const string HarmonyPatchName = "HarmonyLib.HarmonyPatch";
        private const string HarmonyPatchAllName = "HarmonyLib.HarmonyPatchAll";
        private const string HarmonyReversePatchName = "HarmonyLib.HarmonyReversePatch";
        private const string ByRefLikeName = "System.Runtime.CompilerServices.IsByRefLikeAttribute";
        private const string ReadOnlyName = "System.Runtime.CompilerServices.IsReadOnlyAttribute";

        private sealed class SelfPatchSelector
        {
            internal TypeReference Type;
            internal string TypeName;
            internal string Name;
            internal MethodType? Kind;
            internal string[] Arguments;

            internal SelfPatchSelector WithAttributes(IEnumerable<CustomAttribute> attributes)
            {
                var selector = (SelfPatchSelector)MemberwiseClone();
                foreach (var attribute in attributes)
                {
                    if (attribute.AttributeType.FullName != HarmonyPatchName) continue;
                    TypeReference[] arguments = null;
                    CustomAttributeArgument[] variations = null;
                    for (int i = 0; i < attribute.ConstructorArguments.Count; i++)
                    {
                        var argument = attribute.ConstructorArguments[i];
                        switch (argument.Type.FullName)
                        {
                            case "System.Type":
                                if (argument.Value is TypeReference target)
                                {
                                    selector.Type = target;
                                    selector.TypeName = null;
                                }
                                break;
                            case "System.String":
                                if (!(argument.Value is string name)) break;
                                if (attribute.Constructor.Parameters[i].Name == "typeName" ||
                                    (i == 0 && attribute.Constructor.Parameters.Count >= 2 &&
                                    attribute.Constructor.Parameters[1].ParameterType.FullName == "System.String"))
                                {
                                    selector.TypeName = name;
                                    selector.Type = null;
                                }
                                else selector.Name = name;
                                break;
                            case "HarmonyLib.MethodType":
                                selector.Kind = (MethodType)Convert.ToInt32(argument.Value);
                                break;
                            case "System.Type[]":
                                arguments = (argument.Value as CustomAttributeArgument[])?
                                    .Select(item => item.Value as TypeReference).ToArray();
                                break;
                            case "HarmonyLib.ArgumentType[]":
                                variations = argument.Value as CustomAttributeArgument[];
                                break;
                        }
                    }
                    if (arguments == null) continue;
                    selector.Arguments = arguments.Select(type => type?.FullName).ToArray();
                    if (variations == null) continue;
                    for (int i = 0; i < Math.Min(variations.Length, arguments.Length); i++)
                    {
                        switch ((ArgumentType)Convert.ToInt32(variations[i].Value))
                        {
                            case ArgumentType.Ref:
                            case ArgumentType.Out:
                                selector.Arguments[i] += "&";
                                break;
                            case ArgumentType.Pointer:
                                selector.Arguments[i] += "*";
                                break;
                        }
                    }
                }
                return selector;
            }
        }

        private static List<MethodDefinition> FindSelfPatchTargets(ModuleDefinition module)
        {
            var targets = new List<MethodDefinition>();
            if (!module.AssemblyReferences.Any(reference => reference.Name == "0Harmony")) return targets;
            var seen = new HashSet<MethodDefinition>();
            foreach (var patchType in module.GetTypes())
            {
                bool patchAll = HasAttribute(patchType, HarmonyPatchAllName);
                bool classReversePatch = HasAttribute(patchType, HarmonyReversePatchName);
                var classSelector = new SelfPatchSelector().WithAttributes(patchType.CustomAttributes);
                bool needsClassTarget = false;
                bool hasCallback = false;
                foreach (var patch in patchType.Methods)
                {
                    if (HasAttribute(patch, HarmonyReversePatchName) ||
                        (classReversePatch && IsReversePatchStubCandidate(patch)))
                    {
                        if (seen.Add(patch) && CanWeaveSelfPatch(patch)) targets.Add(patch);
                        if (HasAttribute(patch, HarmonyPatchName))
                            Collect(classSelector.WithAttributes(patch.CustomAttributes), patchAll);
                        continue;
                    }
                    bool isCallback = IsPatchCallback(patch);
                    hasCallback |= isCallback;
                    if (HasAttribute(patch, HarmonyPatchName))
                        Collect(classSelector.WithAttributes(patch.CustomAttributes), patchAll);
                    else
                        needsClassTarget |= isCallback;
                }
                if (needsClassTarget || !hasCallback) Collect(classSelector, patchAll);
            }
            return targets;

            void Collect(SelfPatchSelector selector, bool patchAll)
            {
                var type = ResolveSelfPatchType(module, selector);
                if (type == null) return;
                foreach (var target in SelectSelfPatchMethods(type, selector, patchAll))
                    if (seen.Add(target) && CanWeaveSelfPatch(target)) targets.Add(target);
            }
        }

        private static bool IsReversePatchStubCandidate(MethodDefinition method) =>
            method.IsStatic && !method.IsConstructor &&
            !method.Name.StartsWith("<", StringComparison.Ordinal) &&
            !IsPatchCallback(method) &&
            method.Name != "Prepare" && method.Name != "Cleanup" &&
            method.Name != "TargetMethod" && method.Name != "TargetMethods" &&
            method.Name != "ILManipulator" &&
            !HasAttribute(method, "HarmonyLib.HarmonyPrepare") &&
            !HasAttribute(method, "HarmonyLib.HarmonyCleanup") &&
            !HasAttribute(method, "HarmonyLib.HarmonyTargetMethod") &&
            !HasAttribute(method, "HarmonyLib.HarmonyTargetMethods");

        private static bool IsPatchCallback(MethodDefinition method) =>
            method.Name == "Prefix" || method.Name == "Postfix" || method.Name == "Finalizer" ||
            method.Name == "Transpiler" || HasAttribute(method, "HarmonyLib.HarmonyPrefix") ||
            HasAttribute(method, "HarmonyLib.HarmonyPostfix") || HasAttribute(method, "HarmonyLib.HarmonyFinalizer") ||
            HasAttribute(method, "HarmonyLib.HarmonyTranspiler");

        private static TypeDefinition ResolveSelfPatchType(ModuleDefinition module, SelfPatchSelector selector)
        {
            if (selector.TypeName != null)
            {
                string name = selector.TypeName.Replace('+', '/');
                return module.GetType(name) ?? module.GetTypes().FirstOrDefault(type => type.Name == name);
            }
            var type = selector.Type;
            if (type == null || type is TypeSpecification) return null;
            if (type is TypeDefinition definition) return definition.Module == module ? definition : null;
            // A serialized typeof can be a reference even when its definition is in this image.
            if (type.Scope == module ||
                (type.Scope is AssemblyNameReference assembly && assembly.FullName == module.Assembly?.Name.FullName))
                return module.GetType(type.FullName);
            return null;
        }

        private static IEnumerable<MethodDefinition> SelectSelfPatchMethods(TypeDefinition type, SelfPatchSelector selector,
            bool patchAll)
        {
            if (patchAll)
            {
                if (selector.Name == null && selector.Kind == null && selector.Arguments == null)
                    foreach (var method in type.Methods) yield return method;
                yield break;
            }
            var kind = selector.Kind ?? MethodType.Normal;
            if (kind == MethodType.Getter || kind == MethodType.Setter)
            {
                foreach (var property in type.Properties)
                {
                    if (property.Name != selector.Name || !MatchesArguments(property.Parameters, selector.Arguments)) continue;
                    var accessor = kind == MethodType.Getter ? property.GetMethod : property.SetMethod;
                    if (accessor != null) yield return accessor;
                }
                yield break;
            }
            if (kind == MethodType.EventAdd || kind == MethodType.EventRemove)
            {
                foreach (var entry in type.Events)
                {
                    if (entry.Name != selector.Name) continue;
                    var accessor = kind == MethodType.EventAdd ? entry.AddMethod : entry.RemoveMethod;
                    if (accessor != null) yield return accessor;
                }
                yield break;
            }
            string name = selector.Name;
            if (kind == MethodType.Finalizer) name = "Finalize";
            else if (kind >= MethodType.OperatorImplicit && kind <= MethodType.OperatorComma)
                name = "op_" + kind.ToString().Substring("Operator".Length);
            else if (kind != MethodType.Normal && kind != MethodType.Async && kind != MethodType.Enumerator) yield break;
            foreach (var method in type.Methods)
            {
                if (method.Name != name || !MatchesArguments(method.Parameters, selector.Arguments)) continue;
                if (kind != MethodType.Async && kind != MethodType.Enumerator)
                {
                    if (kind != MethodType.Finalizer || method.Parameters.Count == 0) yield return method;
                    continue;
                }
                string attributeName = kind == MethodType.Async ? "AsyncStateMachineAttribute" : "IteratorStateMachineAttribute";
                var machine = method.CustomAttributes.FirstOrDefault(attribute =>
                    attribute.AttributeType.FullName == "System.Runtime.CompilerServices." + attributeName);
                if (machine?.ConstructorArguments[0].Value is TypeReference machineType &&
                    method.Module.GetType(machineType.FullName) is TypeDefinition definition)
                    foreach (var moveNext in definition.Methods)
                        if (moveNext.Name == "MoveNext" || moveNext.Name.EndsWith(".MoveNext", StringComparison.Ordinal))
                            yield return moveNext;
            }
        }

        private static bool MatchesArguments(IEnumerable<ParameterDefinition> parameters, string[] arguments) =>
            arguments == null || parameters.Select(parameter => StripModifiers(parameter.ParameterType).FullName)
                .SequenceEqual(arguments);

        private static bool HasAttribute(DseCecil.ICustomAttributeProvider provider, string name) =>
            provider.HasCustomAttributes && provider.CustomAttributes.Any(attribute => attribute.AttributeType.FullName == name);

        private static bool CanWeaveSelfPatch(MethodDefinition method)
        {
            if (!method.HasBody || method.IsAbstract || method.IsConstructor || method.HasGenericParameters ||
                method.CallingConvention == MethodCallingConvention.VarArg || method.ExplicitThis ||
                method.Name.Contains("__PortOrig_") || method.Name.Contains("__PortInvoke_") ||
                HasAttribute(method, typeof(StaticHookTargetAttribute).FullName)) return false;
            for (var type = method.DeclaringType; type != null; type = type.DeclaringType)
                if (type.HasGenericParameters) return false;
            if (method.HasThis && HasAttribute(method.DeclaringType, ByRefLikeName)) return false;
            return IsBoxable(StripModifiers(method.ReturnType)) &&
                method.Parameters.All(parameter => IsBoxable(ParameterValueType(parameter)));
        }

        private static bool IsBoxable(TypeReference type)
        {
            if (type is PointerType || type is FunctionPointerType || type is ByReferenceType ||
                type is GenericParameter || type.MetadataType == MetadataType.TypedByReference ||
                type.FullName == "System.ArgIterator" || type.FullName == "System.RuntimeArgumentHandle" ||
                type.Namespace == "System" && (type.Name == "Span`1" || type.Name == "ReadOnlySpan`1")) return false;
            if (type is ArrayType array) return IsBoxable(array.ElementType);
            if (type is GenericInstanceType generic)
            {
                if (!generic.GenericArguments.All(IsBoxable)) return false;
            }
            else if (type.HasGenericParameters) return false;
            if (!type.IsValueType || type.IsPrimitive || type.MetadataType == MetadataType.Void) return true;
            try
            {
                var definition = type.Resolve();
                return definition != null && !HasAttribute(definition, ByRefLikeName);
            }
            catch (AssemblyResolutionException)
            {
                // An unresolved value type may be a ref struct.
                return false;
            }
        }

        private static TypeReference StripModifiers(TypeReference type)
        {
            while (type is OptionalModifierType || type is RequiredModifierType)
                type = ((TypeSpecification)type).ElementType;
            return type;
        }

        private static TypeReference ParameterValueType(ParameterDefinition parameter)
        {
            var type = StripModifiers(parameter.ParameterType);
            return type is ByReferenceType reference ? StripModifiers(reference.ElementType) : type;
        }

        private static bool NeedsWriteBack(ParameterDefinition parameter) =>
            StripModifiers(parameter.ParameterType) is ByReferenceType && (!parameter.IsIn || parameter.IsOut);

        private sealed class SelfPatchRuntime
        {
            internal readonly TypeReference Object;
            internal readonly ArrayType Arguments;
            internal readonly TypeReference Invoker;
            internal readonly MethodReference Marker;
            internal readonly MethodReference IsSlotActive;
            internal readonly MethodReference Invoke;
            internal readonly MethodReference CreateInvoker;
            internal readonly MethodReference PublishInvoker;

            internal SelfPatchRuntime(ModuleDefinition module)
            {
                var hooks = ImportCecilType(module, typeof(StaticModHooks));
                var marker = ImportCecilType(module, typeof(StaticHookTargetAttribute));
                var types = module.TypeSystem;
                Object = types.Object;
                Arguments = new ArrayType(Object);
                Invoker = new TypeReference(string.Empty, nameof(StaticModHooks.WovenOriginalInvoker), module, hooks.Scope)
                {
                    DeclaringType = hooks
                };
                Marker = Reference(marker, ".ctor", types.Void, true, types.Int32);
                IsSlotActive = Reference(hooks, nameof(StaticModHooks.IsSlotActive), types.Boolean, false, types.Int32);
                Invoke = Reference(hooks, nameof(StaticModHooks.Invoke), Object, false, types.Int32,
                    Object, Arguments, Invoker);
                CreateInvoker = Reference(Invoker, ".ctor", types.Void, true, Object, types.IntPtr);
                PublishInvoker = Reference(hooks, nameof(StaticModHooks.PublishWovenInvoker), Invoker, false,
                    new ByReferenceType(Invoker), Invoker);
            }

            private static MethodReference Reference(TypeReference owner, string name, TypeReference result, bool instance,
                params TypeReference[] parameters)
            {
                var method = new MethodReference(name, result, owner) { HasThis = instance };
                foreach (var parameter in parameters) method.Parameters.Add(new ParameterDefinition(parameter));
                return method;
            }
        }

        private static void WeaveSelfPatch(MethodDefinition method, int slot, SelfPatchRuntime runtime)
        {
            var type = method.DeclaringType;
            var marker = new CustomAttribute(runtime.Marker);
            marker.ConstructorArguments.Add(new CustomAttributeArgument(method.Module.TypeSystem.Int32, slot));
            method.CustomAttributes.Add(marker);

            var original = new MethodDefinition(method.Name + "__PortOrig_" + slot,
                DseCecil.MethodAttributes.Private | (method.IsStatic ? DseCecil.MethodAttributes.Static : 0),
                method.ReturnType)
            {
                HasThis = method.HasThis,
                CallingConvention = method.CallingConvention
            };
            foreach (var parameter in method.Parameters)
            {
                var attributes = parameter.Attributes & (DseCecil.ParameterAttributes.In | DseCecil.ParameterAttributes.Out);
                original.Parameters.Add(new ParameterDefinition(parameter.Name, attributes, parameter.ParameterType));
            }
            type.Methods.Add(original);
            var sourceBody = method.Body;
            // Cecil binds a body to its method. Keep its instruction, local and EH identities.
            var originalBody = new Cil.MethodBody(original) { InitLocals = sourceBody.InitLocals };
            original.Body = originalBody;
            foreach (var variable in sourceBody.Variables) originalBody.Variables.Add(variable);
            foreach (var handler in sourceBody.ExceptionHandlers) originalBody.ExceptionHandlers.Add(handler);
            foreach (var instruction in sourceBody.Instructions)
            {
                if (instruction.Operand is ParameterDefinition parameter)
                    instruction.Operand = parameter.Index < 0 ? originalBody.ThisParameter : original.Parameters[parameter.Index];
                originalBody.Instructions.Add(instruction);
            }

            var invoker = new MethodDefinition(method.Name + "__PortInvoke_" + slot,
                DseCecil.MethodAttributes.Private | DseCecil.MethodAttributes.Static, runtime.Object);
            invoker.Parameters.Add(new ParameterDefinition("instance", DseCecil.ParameterAttributes.None, runtime.Object));
            invoker.Parameters.Add(new ParameterDefinition("args", DseCecil.ParameterAttributes.None, runtime.Arguments));
            type.Methods.Add(invoker);
            var cache = new FieldDefinition(method.Name + "__PortInvoker_" + slot,
                DseCecil.FieldAttributes.Private | DseCecil.FieldAttributes.Static, runtime.Invoker);
            type.Fields.Add(cache);
            EmitSelfPatchInvoker(invoker, original, runtime);
            EmitSelfPatchWrapper(method, original, invoker, cache, slot, runtime);
        }

        private static void EmitSelfPatchInvoker(MethodDefinition invoker, MethodDefinition original, SelfPatchRuntime runtime)
        {
            invoker.Body = new Cil.MethodBody(invoker) { InitLocals = true };
            var il = invoker.Body.GetILProcessor();
            var byRefs = new Cil.VariableDefinition[original.Parameters.Count];
            for (int i = 0; i < byRefs.Length; i++)
            {
                var parameter = original.Parameters[i];
                if (!(StripModifiers(parameter.ParameterType) is ByReferenceType)) continue;
                var local = byRefs[i] = AddLocal(il, ParameterValueType(parameter));
                il.Emit(Op.Ldarg_1);
                EmitArrayElement(il, i, local.VariableType);
                il.Emit(Op.Stloc, local);
            }

            var result = AddLocal(il, runtime.Object);
            var start = il.Create(Op.Nop);
            il.Append(start);
            if (original.HasThis)
            {
                il.Emit(Op.Ldarg_0);
                var type = original.DeclaringType;
                il.Emit(type.IsValueType ? Op.Unbox : Op.Castclass, type);
            }
            for (int i = 0; i < byRefs.Length; i++)
            {
                if (byRefs[i] != null) il.Emit(Op.Ldloca, byRefs[i]);
                else
                {
                    il.Emit(Op.Ldarg_1);
                    EmitArrayElement(il, i, ParameterValueType(original.Parameters[i]));
                }
            }
            il.Emit(Op.Call, original);
            var returnType = StripModifiers(original.ReturnType);
            if (returnType.MetadataType == MetadataType.Void) il.Emit(Op.Ldnull);
            else EmitBox(il, returnType);
            il.Emit(Op.Stloc, result);
            if (original.Parameters.Any(NeedsWriteBack))
            {
                EmitFinally(il, start, () =>
                {
                    for (int i = 0; i < byRefs.Length; i++)
                    {
                        if (!NeedsWriteBack(original.Parameters[i])) continue;
                        il.Emit(Op.Ldarg_1);
                        il.Emit(Op.Ldc_I4, i);
                        il.Emit(Op.Ldloc, byRefs[i]);
                        EmitBox(il, byRefs[i].VariableType);
                        il.Emit(Op.Stelem_Ref);
                    }
                });
            }
            il.Emit(Op.Ldloc, result);
            il.Emit(Op.Ret);
        }

        private static void EmitSelfPatchWrapper(MethodDefinition method, MethodDefinition original, MethodDefinition invoker,
            FieldDefinition cache, int slot, SelfPatchRuntime runtime)
        {
            method.Body = new Cil.MethodBody(method) { InitLocals = true };
            var il = method.Body.GetILProcessor();
            var slow = il.Create(Op.Nop);
            il.Emit(Op.Ldc_I4, slot);
            il.Emit(Op.Call, runtime.IsSlotActive);
            il.Emit(Op.Brtrue, slow);
            if (method.HasThis) il.Emit(Op.Ldarg_0);
            foreach (var parameter in method.Parameters) il.Emit(Op.Ldarg, parameter);
            il.Emit(Op.Call, original);
            il.Emit(Op.Ret);
            il.Append(slow);

            var args = AddLocal(il, runtime.Arguments);
            il.Emit(Op.Ldc_I4, method.Parameters.Count);
            il.Emit(Op.Newarr, runtime.Object);
            il.Emit(Op.Stloc, args);
            for (int i = 0; i < method.Parameters.Count; i++)
            {
                var parameter = method.Parameters[i];
                var valueType = ParameterValueType(parameter);
                il.Emit(Op.Ldloc, args);
                il.Emit(Op.Ldc_I4, i);
                if (StripModifiers(parameter.ParameterType) is ByReferenceType)
                {
                    if (parameter.IsOut && !parameter.IsIn)
                    {
                        if (valueType.IsValueType)
                        {
                            il.Emit(Op.Ldloc, AddLocal(il, valueType));
                            EmitBox(il, valueType);
                        }
                        else il.Emit(Op.Ldnull);
                    }
                    else
                    {
                        il.Emit(Op.Ldarg, parameter);
                        il.Emit(Op.Ldobj, valueType);
                        EmitBox(il, valueType);
                    }
                }
                else
                {
                    il.Emit(Op.Ldarg, parameter);
                    EmitBox(il, valueType);
                }
                il.Emit(Op.Stelem_Ref);
            }

            var type = method.DeclaringType;
            Cil.VariableDefinition receiver = null;
            if (method.HasThis && type.IsValueType)
            {
                receiver = AddLocal(il, runtime.Object);
                il.Emit(Op.Ldarg_0);
                il.Emit(Op.Ldobj, type);
                il.Emit(Op.Box, type);
                il.Emit(Op.Stloc, receiver);
            }

            var candidate = AddLocal(il, runtime.Invoker);
            var ready = il.Create(Op.Nop);
            il.Emit(Op.Volatile);
            il.Emit(Op.Ldsfld, cache);
            il.Emit(Op.Stloc, candidate);
            il.Emit(Op.Ldloc, candidate);
            il.Emit(Op.Brtrue, ready);
            il.Emit(Op.Ldsflda, cache);
            il.Emit(Op.Ldnull);
            il.Emit(Op.Ldftn, invoker);
            il.Emit(Op.Newobj, runtime.CreateInvoker);
            il.Emit(Op.Call, runtime.PublishInvoker);
            il.Emit(Op.Stloc, candidate);
            il.Append(ready);

            var result = AddLocal(il, runtime.Object);
            var start = il.Create(Op.Nop);
            il.Append(start);
            il.Emit(Op.Ldc_I4, slot);
            if (receiver != null) il.Emit(Op.Ldloc, receiver);
            else il.Emit(method.HasThis ? Op.Ldarg_0 : Op.Ldnull);
            il.Emit(Op.Ldloc, args);
            il.Emit(Op.Ldloc, candidate);
            il.Emit(Op.Call, runtime.Invoke);
            il.Emit(Op.Stloc, result);
            bool writeBackReceiver = receiver != null && !HasAttribute(type, ReadOnlyName) && !HasAttribute(method, ReadOnlyName);
            if (writeBackReceiver || method.Parameters.Any(NeedsWriteBack))
            {
                EmitFinally(il, start, () =>
                {
                    if (writeBackReceiver)
                    {
                        il.Emit(Op.Ldarg_0);
                        il.Emit(Op.Ldloc, receiver);
                        il.Emit(Op.Unbox_Any, type);
                        il.Emit(Op.Stobj, type);
                    }
                    for (int i = 0; i < method.Parameters.Count; i++)
                    {
                        var parameter = method.Parameters[i];
                        if (!NeedsWriteBack(parameter)) continue;
                        var valueType = ParameterValueType(parameter);
                        il.Emit(Op.Ldarg, parameter);
                        il.Emit(Op.Ldloc, args);
                        EmitArrayElement(il, i, valueType);
                        il.Emit(Op.Stobj, valueType);
                    }
                });
            }
            var returnType = StripModifiers(method.ReturnType);
            if (returnType.MetadataType != MetadataType.Void)
            {
                il.Emit(Op.Ldloc, result);
                EmitCast(il, returnType);
            }
            il.Emit(Op.Ret);
        }

        private static Cil.VariableDefinition AddLocal(Cil.ILProcessor il, TypeReference type)
        {
            var local = new Cil.VariableDefinition(type);
            il.Body.Variables.Add(local);
            return local;
        }

        private static void EmitArrayElement(Cil.ILProcessor il, int index, TypeReference type)
        {
            il.Emit(Op.Ldc_I4, index);
            il.Emit(Op.Ldelem_Ref);
            EmitCast(il, type);
        }

        private static void EmitCast(Cil.ILProcessor il, TypeReference type) =>
            il.Emit(type.IsValueType ? Op.Unbox_Any : Op.Castclass, type);

        private static void EmitBox(Cil.ILProcessor il, TypeReference type)
        {
            if (type.IsValueType) il.Emit(Op.Box, type);
        }

        private static void EmitFinally(Cil.ILProcessor il, Cil.Instruction start, Action body)
        {
            var handler = il.Create(Op.Nop);
            var end = il.Create(Op.Nop);
            il.Emit(Op.Leave, end);
            il.Append(handler);
            body();
            il.Emit(Op.Endfinally);
            il.Append(end);
            il.Body.ExceptionHandlers.Add(new Cil.ExceptionHandler(Cil.ExceptionHandlerType.Finally)
            {
                TryStart = start,
                TryEnd = handler,
                HandlerStart = handler,
                HandlerEnd = end
            });
        }

        // Reuse the caller's Cecil types and scopes, including ILGenerator, LocalBuilder, and Label, to avoid
        // DefaultReflectionImporter -> RuntimeParameterInfo.GetCustomModifiers (unsupported on IL2CPP).
        private static MethodReference ImportShimMethod(ModuleDefinition module, ref TypeReference shimTypeRef,
            MethodReference originalTarget, string shimMethodName)
        {
            if (shimTypeRef == null) shimTypeRef = ImportCecilType(module, typeof(PortIlInspectionShim));
            var methodRef = new MethodReference(shimMethodName, originalTarget.ReturnType, shimTypeRef)
            {
                HasThis = false
            };
            if (originalTarget.HasThis)
                methodRef.Parameters.Add(new ParameterDefinition(originalTarget.DeclaringType));
            foreach (var parameter in originalTarget.Parameters)
                methodRef.Parameters.Add(new ParameterDefinition(parameter.ParameterType));
            return methodRef;
        }

        private static TypeReference ImportCecilType(ModuleDefinition module, Type type)
        {
            var assembly = type.Assembly.GetName();
            var scope = module.AssemblyReferences.FirstOrDefault(reference =>
                string.Equals(reference.Name, assembly.Name, StringComparison.OrdinalIgnoreCase));
            if (scope == null)
            {
                scope = new AssemblyNameReference(assembly.Name, assembly.Version ?? new Version(0, 0, 0, 0))
                {
                    PublicKeyToken = assembly.GetPublicKeyToken() ?? Array.Empty<byte>()
                };
                module.AssemblyReferences.Add(scope);
            }
            return new TypeReference(type.Namespace, type.Name, module, scope, type.IsValueType);
        }

        private sealed class PortRewriteAssemblyResolver : DefaultAssemblyResolver
        {
            private readonly Dictionary<string, AssemblyDefinition> cache =
                new Dictionary<string, AssemblyDefinition>(StringComparer.OrdinalIgnoreCase);

            public override AssemblyDefinition Resolve(AssemblyNameReference name, ReaderParameters parameters)
            {
                if (name == null || string.IsNullOrEmpty(name.Name)) return base.Resolve(name, parameters);
                if (cache.TryGetValue(name.Name, out var cached)) return cached;
                try
                {
                    return base.Resolve(name, parameters);
                }
                catch (AssemblyResolutionException)
                {
                    var resolved = TryLoadMetadataAssembly(name.Name);
                    if (resolved != null)
                    {
                        cache[name.Name] = resolved;
                        return resolved;
                    }
                    throw;
                }
            }

            private AssemblyDefinition TryLoadMetadataAssembly(string simpleName)
            {
                byte[] bytes = null;
#if UNITY_IOS || UNITY_EDITOR
                var metadataPath = Path.Combine(UnityEngine.Application.streamingAssetsPath, "PortInterpreterMetadata",
                    simpleName + ".dll.bytes");
                if (File.Exists(metadataPath)) bytes = File.ReadAllBytes(metadataPath);
#endif
                if (bytes == null)
                {
                    foreach (var loaded in AppDomain.CurrentDomain.GetAssemblies())
                    {
                        if (!string.Equals(loaded.GetName().Name, simpleName, StringComparison.OrdinalIgnoreCase)) continue;
                        bytes = ReadImage(loaded);
                        if (bytes != null) break;
                    }
                }
                if (bytes == null) return null;
                return AssemblyDefinition.ReadAssembly(new MemoryStream(bytes, writable: false), new ReaderParameters
                {
                    ReadingMode = ReadingMode.Deferred,
                    InMemory = true,
                    AssemblyResolver = this
                });
            }

            protected override void Dispose(bool disposing)
            {
                if (disposing)
                {
                    foreach (var assembly in cache.Values) assembly?.Dispose();
                    cache.Clear();
                }
                base.Dispose(disposing);
            }
        }

        private static MethodInfo GetReplacement(MethodReference target)
        {
            if (target.HasGenericParameters || target is GenericInstanceMethod ||
                !(target.DeclaringType.Scope is AssemblyNameReference scope)) return null;
#if UNITY_IOS || UNITY_EDITOR
            if (!target.HasThis && target.DeclaringType.FullName == "UnityEngine.Input" &&
                (scope.Name == "UnityEngine.InputLegacyModule" || scope.Name == "UnityEngine"))
                return GetInputReplacement(target);
#endif
            if (!target.HasThis) return null;
            string owner = target.DeclaringType.FullName;
            switch (scope.Name)
            {
                case "mscorlib":
                case "netstandard":
                case "System.Private.CoreLib":
                case "System.Runtime":
                    if (owner == "System.Reflection.Emit.ILGenerator")
                        return GetGeneratorReplacement(target);
                    break;
                case "System.Reflection.Emit.ILGeneration":
                    return owner == "System.Reflection.Emit.ILGenerator" ? GetGeneratorReplacement(target) : null;
                case "System.Reflection":
                    break;
                default: return null;
            }

            if (owner == "System.Reflection.MethodBase" && target.Name == nameof(GetMethodBody) &&
                target.Parameters.Count == 0 && target.ReturnType.FullName == "System.Reflection.MethodBody")
                return typeof(PortIlInspectionShim).GetMethod(nameof(GetMethodBody), new[] { typeof(MethodBase) });
            if (owner == "System.Reflection.Assembly") return GetResourceReplacement(target);
            if (owner != "System.Reflection.Module") return null;
            switch (target.Name)
            {
                case nameof(ResolveString):
                case nameof(ResolveMember):
                case nameof(ResolveMethod):
                case nameof(ResolveField):
                case nameof(ResolveType):
                    break;
                default: return null;
            }

            int count = target.Parameters.Count;
            if ((count != 1 && count != 3) || target.Parameters[0].ParameterType.FullName != "System.Int32")
                return null;
            if (count == 3 && (target.Name == nameof(ResolveString) ||
                target.Parameters[1].ParameterType.FullName != "System.Type[]" ||
                target.Parameters[2].ParameterType.FullName != "System.Type[]")) return null;
            var signature = count == 1 ? new[] { typeof(Module), typeof(int) } :
                new[] { typeof(Module), typeof(int), typeof(Type[]), typeof(Type[]) };
            var replacement = typeof(PortIlInspectionShim).GetMethod(target.Name, signature);
            return replacement?.ReturnType.FullName == target.ReturnType.FullName ? replacement : null;
        }

        private static MethodInfo GetGeneratorReplacement(MethodReference target)
        {
            switch (target.Name)
            {
                case nameof(DeclareLocal):
                case nameof(DefineLabel):
                    return GetExactReplacement(target, target.Name, typeof(Emit.ILGenerator));
                default:
                    return null;
            }
        }

        private static MethodInfo GetResourceReplacement(MethodReference target)
        {
            switch (target.Name)
            {
                case nameof(GetManifestResourceNames):
                case nameof(GetManifestResourceInfo):
                case nameof(GetManifestResourceStream):
                    return GetExactReplacement(target, target.Name, typeof(Assembly));
                default:
                    return null;
            }
        }

#if UNITY_IOS || UNITY_EDITOR
        private static MethodInfo GetInputReplacement(MethodReference target)
        {
            switch (target.Name)
            {
                case "get_mousePosition":
                    return GetExactReplacement(target, nameof(GetMousePosition));
                case "get_mouseScrollDelta":
                    return GetExactReplacement(target, nameof(GetMouseScrollDelta));
                case "get_anyKeyDown":
                    return GetExactReplacement(target, nameof(GetAnyKeyDown));
                case nameof(GetMouseButton):
                case nameof(GetMouseButtonDown):
                case nameof(GetMouseButtonUp):
                case nameof(GetKey):
                case nameof(GetKeyDown):
                case nameof(GetKeyUp):
                    return GetExactReplacement(target, target.Name);
                default:
                    return null;
            }
        }
#endif

        private static MethodInfo GetExactReplacement(MethodReference target, string replacementName, Type receiver = null)
        {
            foreach (var candidate in typeof(PortIlInspectionShim).GetMethods(BindingFlags.Public | BindingFlags.Static))
            {
                if (candidate.Name != replacementName || candidate.ReturnType.FullName != target.ReturnType.FullName)
                    continue;
                var parameters = candidate.GetParameters();
                int firstParameter = receiver == null ? 0 : 1;
                if (parameters.Length != target.Parameters.Count + firstParameter ||
                    (receiver != null && parameters[0].ParameterType != receiver))
                    continue;
                if (target.Parameters.Select(parameter => parameter.ParameterType.FullName)
                    .SequenceEqual(parameters.Skip(firstParameter).Select(parameter => parameter.ParameterType.FullName)))
                    return candidate;
            }
            return null;
        }

        private sealed class PeImage
        {
            private readonly byte[] bytes;
            private readonly int sectionTable;
            private readonly int sectionCount;
            private readonly Lazy<(int Offset, int Size)> userStrings;
            internal ModuleDefinition Module { get; }

            internal PeImage(byte[] bytes)
            {
                this.bytes = bytes;
                int pe = ReadInt32(0x3c);
                if (ReadInt32(pe) != 0x4550) throw new BadImageFormatException("Invalid PE signature.");
                sectionCount = ReadUInt16(pe + 6);
                sectionTable = checked(pe + 24 + ReadUInt16(pe + 20));
                userStrings = new Lazy<(int, int)>(() => FindUserStrings(pe + 24));
                Module = ModuleDefinition.ReadModule(new MemoryStream(bytes, writable: false));
            }

            internal string[] GetResourceNames()
            {
                lock (this) return Module.Resources.OfType<EmbeddedResource>().Select(resource => resource.Name).ToArray();
            }

            internal bool HasResource(string name)
            {
                lock (this) return FindResource(name) != null;
            }

            internal byte[] ReadResource(string name)
            {
                lock (this) return FindResource(name)?.GetResourceData();
            }

            private EmbeddedResource FindResource(string name)
            {
                if (name == null) throw new ArgumentNullException(nameof(name));
                if (name.Length == 0) throw new ArgumentException("Resource name cannot be empty.", nameof(name));
                return Module.Resources.OfType<EmbeddedResource>().FirstOrDefault(resource => resource.Name == name);
            }

            internal byte[] ReadMethodIl(int rva, out int localSignature)
            {
                int offset = RvaToFileOffset(rva);
                int flags = bytes[offset];
                int size;
                localSignature = 0;
                switch (flags & 3)
                {
                    case 2: size = flags >> 2; offset++; break;
                    case 3:
                        int headerSize = (ReadUInt16(offset) >> 12) * 4;
                        if (headerSize < 12) throw new BadImageFormatException("Invalid fat IL header.");
                        size = ReadInt32(offset + 4);
                        localSignature = ReadInt32(offset + 8);
                        offset += headerSize;
                        break;
                    default: throw new BadImageFormatException("Unknown IL method header.");
                }
                CheckRange(offset, size);
                var il = new byte[size];
                Buffer.BlockCopy(bytes, offset, il, 0, size);
                return il;
            }

            internal string ReadUserString(int token)
            {
                if ((uint)token >> 24 != 0x70) throw InvalidStringToken();
                int index = token & 0x00ffffff;
                var (heapOffset, heapSize) = userStrings.Value;
                // Index zero is the reserved null entry, not a string literal.
                if (index == 0 || index >= heapSize) throw InvalidStringToken();
                int cursor = heapOffset + index;
                int limit = heapOffset + heapSize;
                int length = ReadByte();
                if ((length & 0xc0) == 0x80)
                    length = ((length & 0x3f) << 8) | ReadByte();
                else if ((length & 0xe0) == 0xc0)
                    length = ((length & 0x1f) << 24) | (ReadByte() << 16) | (ReadByte() << 8) | ReadByte();
                else if ((length & 0x80) != 0)
                    throw InvalidStringToken();
                if ((length & 1) == 0 || length > limit - cursor) throw InvalidStringToken();
                var chars = new char[length / 2];
                for (int i = 0; i < chars.Length; i++, cursor += 2)
                    chars[i] = (char)ReadUInt16(cursor);
                return new string(chars);

                int ReadByte() => cursor < limit ? bytes[cursor++] : throw InvalidStringToken();
            }

            private static ArgumentException InvalidStringToken() =>
                new ArgumentException("Invalid user string metadata token.", "metadataToken");

            private (int Offset, int Size) FindUserStrings(int optionalHeader)
            {
                int directories;
                switch (ReadUInt16(optionalHeader))
                {
                    case 0x10b: directories = optionalHeader + 96; break;
                    case 0x20b: directories = optionalHeader + 112; break;
                    default: throw new BadImageFormatException("Unknown PE optional header.");
                }
                int cli = RvaToFileOffset(ReadInt32(directories + 14 * 8));
                int root = RvaToFileOffset(ReadInt32(cli + 8));
                int size = ReadInt32(cli + 12);
                CheckRange(root, size);
                if (ReadInt32(root) != 0x424a5342) throw new BadImageFormatException("Invalid CLR metadata signature.");
                int end = root + size;
                int header = checked(root + 16 + ReadInt32(root + 12));
                int streams = ReadUInt16(header + 2);
                header += 4;
                for (int i = 0; i < streams; i++)
                {
                    int relativeOffset = ReadInt32(header);
                    int length = ReadInt32(header + 4);
                    int name = header + 8;
                    int terminator = name;
                    while (terminator < end && bytes[terminator] != 0) terminator++;
                    if (terminator >= end) throw new BadImageFormatException("Invalid metadata stream name.");
                    if (terminator - name == 3 && bytes[name] == '#' && bytes[name + 1] == 'U' && bytes[name + 2] == 'S')
                    {
                        if (relativeOffset < 0 || length < 0 || relativeOffset > size - length)
                            throw new BadImageFormatException("Invalid user string heap.");
                        return (root + relativeOffset, length);
                    }
                    header = (terminator + 4) & ~3;
                }
                return (0, 0);
            }

            private int RvaToFileOffset(int rva)
            {
                for (int i = 0; i < sectionCount; i++)
                {
                    int section = sectionTable + i * 40;
                    long delta = (long)rva - ReadInt32(section + 12);
                    if (delta < 0 || delta >= ReadInt32(section + 16)) continue;
                    int offset = checked(ReadInt32(section + 20) + (int)delta);
                    CheckRange(offset, 1);
                    return offset;
                }
                throw new BadImageFormatException("RVA lies outside the PE section data.");
            }

            private int ReadUInt16(int offset)
            {
                CheckRange(offset, 2);
                return bytes[offset] | (bytes[offset + 1] << 8);
            }

            private int ReadInt32(int offset)
            {
                CheckRange(offset, 4);
                return bytes[offset] | (bytes[offset + 1] << 8) | (bytes[offset + 2] << 16) | (bytes[offset + 3] << 24);
            }

            private void CheckRange(int offset, int size)
            {
                if (offset < 0 || size < 0 || offset > bytes.Length - size)
                    throw new BadImageFormatException("Unexpected end of PE image.");
            }
        }

        private sealed class PortMethodBody : MethodBody
        {
            private readonly byte[] il;
            public override bool InitLocals { get; }
            public override int MaxStackSize { get; }
            public override int LocalSignatureMetadataToken { get; }
            public override IList<LocalVariableInfo> LocalVariables { get; }
            public override IList<ExceptionHandlingClause> ExceptionHandlingClauses { get; }

            internal PortMethodBody(byte[] il, bool initLocals, int maxStack, int localSignature,
                LocalVariableInfo[] locals, ExceptionHandlingClause[] clauses)
            {
                this.il = il;
                InitLocals = initLocals;
                MaxStackSize = maxStack;
                LocalSignatureMetadataToken = localSignature;
                LocalVariables = Array.AsReadOnly(locals);
                ExceptionHandlingClauses = Array.AsReadOnly(clauses);
            }

            public override byte[] GetILAsByteArray() => (byte[])il.Clone();
        }

        private sealed class PortLocalVariableInfo : LocalVariableInfo
        {
            public override int LocalIndex { get; }
            public override Type LocalType { get; }
            public override bool IsPinned { get; }

            internal PortLocalVariableInfo(int localIndex, Type localType, bool isPinned)
            {
                LocalIndex = localIndex;
                LocalType = localType;
                IsPinned = isPinned;
            }
        }

        private sealed class PortExceptionHandlingClause : ExceptionHandlingClause
        {
            private readonly int filterOffset;
            private readonly Type catchType;
            public override ExceptionHandlingClauseOptions Flags { get; }
            public override int TryOffset { get; }
            public override int TryLength { get; }
            public override int HandlerOffset { get; }
            public override int HandlerLength { get; }
            public override int FilterOffset => Flags == ExceptionHandlingClauseOptions.Filter ? filterOffset :
                throw new InvalidOperationException("This exception clause has no filter.");
            public override Type CatchType => Flags == ExceptionHandlingClauseOptions.Clause ? catchType :
                throw new InvalidOperationException("This exception clause has no catch type.");

            internal PortExceptionHandlingClause(Cil.ExceptionHandler handler, int codeSize, Type catchType)
            {
                Flags = (ExceptionHandlingClauseOptions)handler.HandlerType;
                TryOffset = handler.TryStart.Offset;
                TryLength = (handler.TryEnd?.Offset ?? codeSize) - TryOffset;
                HandlerOffset = handler.HandlerStart.Offset;
                HandlerLength = (handler.HandlerEnd?.Offset ?? codeSize) - HandlerOffset;
                filterOffset = handler.FilterStart?.Offset ?? 0;
                this.catchType = catchType;
            }
        }
    }
}
#endif
