#if PROSTO_INTERP
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using DseCecil;
using Cil = DseCecil.Cil;
using TranspilerEngine = PortHarmonyHooks.PortTranspilerEngine;

namespace ProbablyStolen.Port.Mods
{
    public static class PortIlInspectionShim
    {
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
            if (imports.Count == 0) return imageBytes;
            using var output = new MemoryStream();
            module.Write(output);
            return output.ToArray();
        }

        // Build the MethodReference directly from Cecil metadata to avoid
        // DefaultReflectionImporter -> RuntimeParameterInfo.GetCustomModifiers (unsupported on IL2CPP).
        private static MethodReference ImportShimMethod(ModuleDefinition module, ref TypeReference shimTypeRef,
            MethodReference originalTarget, string shimMethodName)
        {
            if (shimTypeRef == null)
            {
                var shimAssembly = typeof(PortIlInspectionShim).Assembly.GetName();
                var scope = module.AssemblyReferences.FirstOrDefault(r =>
                    string.Equals(r.Name, shimAssembly.Name, StringComparison.OrdinalIgnoreCase));
                if (scope == null)
                {
                    scope = new AssemblyNameReference(shimAssembly.Name, shimAssembly.Version ?? new Version(0, 0, 0, 0))
                    {
                        PublicKeyToken = shimAssembly.GetPublicKeyToken() ?? Array.Empty<byte>()
                    };
                    module.AssemblyReferences.Add(scope);
                }
                var shimType = typeof(PortIlInspectionShim);
                shimTypeRef = new TypeReference(shimType.Namespace, shimType.Name, module, scope, false);
            }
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
            switch (scope.Name)
            {
                case "mscorlib":
                case "netstandard":
                case "System.Private.CoreLib":
                case "System.Runtime":
                case "System.Reflection":
                    break;
                default: return null;
            }

            string owner = target.DeclaringType.FullName;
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
