using System.Buffers.Binary;
using System.Reflection;
using System.Runtime.Loader;
using dnlib.DotNet;
using dnlib.DotNet.Emit;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using ProbablyStolen.Port.Mods;
using MethodBody = System.Reflection.MethodBody;

internal static class IlInspectionTests
{
    private const string RewriteSource = """
        using System;
        using System.IO;
        using System.Reflection;

        namespace Inspection;

        public static class InspectionMod
        {
            public static MethodBody Body(MethodBase method) => method.GetMethodBody();
            public static string String(Module module, int token) => module.ResolveString(token);
            public static MemberInfo Member(Module module, int token) => module.ResolveMember(token);
            public static MemberInfo GenericMember(Module module, int token, Type[] types, Type[] methods) =>
                module.ResolveMember(token, types, methods);
            public static Stream Resource(Assembly assembly, string name) => assembly.GetManifestResourceStream(name);
            public static Stream TypedResource(Assembly assembly, Type type, string name) =>
                assembly.GetManifestResourceStream(type, name);
            public static string[] ResourceNames(Assembly assembly) => assembly.GetManifestResourceNames();
            public static ManifestResourceInfo ResourceInfo(Assembly assembly, string name) =>
                assembly.GetManifestResourceInfo(name);
            public static string Unchanged(MemberInfo member) => member.Name;
            public static string Literal() => "inspection mod";
        }
        """;

    private delegate MemberInfo GenericMemberCall(Module module, int token, Type[] types, Type[] methods);
    private const string ResourceName = "Inspection.payload";

    internal static void RunWoven(Type fixture, byte[] wovenImage)
    {
        var previousProvider = PortIlInspectionShim.SourceProvider;
        PortIlInspectionShim.SourceProvider = assembly => assembly == fixture.Assembly
            ? wovenImage
            : previousProvider?.Invoke(assembly);
        try
        {
            using var module = ModuleDefMD.Load(wovenImage);
            var fixtureDefinition = module.GetTypes().Single(type => type.FullName == fixture.FullName);
            var target = fixture.GetMethod("TryCatch");
            var sibling = OriginalSibling(target);
            var expected = sibling.GetMethodBody();
            var actual = PortIlInspectionShim.GetMethodBody(target);
            byte[] originalIl = expected.GetILAsByteArray();
            byte[] firstRead = actual.GetILAsByteArray();
            Check(firstRead.SequenceEqual(originalIl), "inspection returns the raw woven original IL");
            Check(!firstRead.SequenceEqual(target.GetMethodBody().GetILAsByteArray()), "original IL differs from wrapper");
            firstRead[0] ^= 0xff;
            Check(actual.GetILAsByteArray().SequenceEqual(originalIl), "inspection returns a fresh byte array");
            Check(actual.InitLocals == expected.InitLocals && actual.MaxStackSize == expected.MaxStackSize &&
                actual.LocalSignatureMetadataToken == expected.LocalSignatureMetadataToken, "method header matches woven original");
            Check(expected.LocalVariables.Count > 0 && actual.LocalVariables.Select(Local).SequenceEqual(expected.LocalVariables.Select(Local)),
                "local variable descriptions match woven original");
            Check(expected.ExceptionHandlingClauses.Count > 0 && actual.ExceptionHandlingClauses.Select(Clause)
                .SequenceEqual(expected.ExceptionHandlingClauses.Select(Clause)), "exception clauses match woven original");

            var definition = fixtureDefinition.Methods.Single(method => method.Name == sibling.Name);
            int stringToken = ReadToken(definition, originalIl, Code.Ldstr);
            int constructorToken = ReadToken(definition, originalIl, Code.Newobj);
            Check(PortIlInspectionShim.ResolveString(target.Module, stringToken) == "caught", "resolves original ldstr operand");
            var constructor = typeof(InvalidOperationException).GetConstructor(new[] { typeof(string) });
            Check(Equals(PortIlInspectionShim.ResolveMember(target.Module, constructorToken), constructor),
                "resolves original newobj operand");
            Check(Equals(PortIlInspectionShim.ResolveMethod(target.Module, constructorToken), constructor),
                "resolves original newobj operand as MethodBase");

            var genericTarget = fixture.GetMethod("ReadGeneric");
            var genericSibling = OriginalSibling(genericTarget);
            var genericDefinition = fixtureDefinition.Methods.Single(method => method.Name == genericSibling.Name);
            int methodSpec = ReadToken(genericDefinition, genericSibling.GetMethodBody().GetILAsByteArray(), Code.Call);
            Check((uint)methodSpec >> 24 == 0x2b, "generic test operand is a MethodSpec");
            var genericMethod = (MethodInfo)PortIlInspectionShim.ResolveMember(genericTarget.Module, methodSpec, Type.EmptyTypes, Type.EmptyTypes);
            Check(genericMethod.Name == "First" && genericMethod.GetGenericArguments().SequenceEqual(new[] { typeof(string) }) &&
                genericMethod.DeclaringType.GetGenericArguments().SequenceEqual(new[] { typeof(int) }),
                "resolves closed generic declaring type and method operands");
        }
        finally
        {
            PortIlInspectionShim.SourceProvider = previousProvider;
        }
        Console.WriteLine("IL inspection woven-body and token resolution tests passed.");
    }

    internal static void RunRewrite()
    {
        byte[] unchanged = Compile("NoInspectionCalls", "public class NoInspectionCalls {}");
        Check(ReferenceEquals(unchanged, PortIlInspectionShim.RewriteIfNeeded(unchanged)), "no matching calls preserves original image");

        byte[] payload = { 3, 1, 4 };
        byte[] compiled = Compile("InspectionMod", RewriteSource, payload);
        byte[] rewritten = PortIlInspectionShim.RewriteIfNeeded(compiled);
        Check(!ReferenceEquals(compiled, rewritten), "reflection calls trigger image rewrite");
        Check(ReferenceEquals(rewritten, PortIlInspectionShim.RewriteIfNeeded(rewritten)), "image rewrite is idempotent");
        using (var module = ModuleDefMD.Load(rewritten))
        {
            var methods = module.GetTypes().Single(type => type.Name == "InspectionMod").Methods;
            CheckCall("Body", "GetMethodBody", "System.Reflection.MethodBase");
            CheckCall("String", "ResolveString", "System.Reflection.Module", "System.Int32");
            CheckCall("Member", "ResolveMember", "System.Reflection.Module", "System.Int32");
            CheckCall("GenericMember", "ResolveMember", "System.Reflection.Module", "System.Int32", "System.Type[]", "System.Type[]");
            CheckCall("Resource", "GetManifestResourceStream", "System.Reflection.Assembly", "System.String");
            CheckCall("TypedResource", "GetManifestResourceStream", "System.Reflection.Assembly", "System.Type", "System.String");
            CheckCall("ResourceNames", "GetManifestResourceNames", "System.Reflection.Assembly");
            CheckCall("ResourceInfo", "GetManifestResourceInfo", "System.Reflection.Assembly", "System.String");
            var unchangedCall = methods.Single(method => method.Name == "Unchanged").Body.Instructions
                .Single(instruction => instruction.Operand is IMethod);
            Check(unchangedCall.OpCode.Code == Code.Callvirt &&
                ((IMethod)unchangedCall.Operand).FullName == "System.String System.Reflection.MemberInfo::get_Name()",
                "unrelated reflection call retains its original target and opcode");

            void CheckCall(string caller, string targetName, params string[] parameterTypes)
            {
                var instruction = methods.Single(method => method.Name == caller).Body.Instructions
                    .Single(candidate => candidate.Operand is IMethod);
                var target = (IMethod)instruction.Operand;
                Check(instruction.OpCode.Code == Code.Call && !target.MethodSig.HasThis &&
                    target.DeclaringType.FullName == typeof(PortIlInspectionShim).FullName && target.Name == targetName &&
                    target.DeclaringType.DefinitionAssembly.Name == typeof(PortIlInspectionShim).Assembly.GetName().Name &&
                    target.MethodSig.Params.Select(type => type.FullName).SequenceEqual(parameterTypes),
                    "rewrites the exact static shim overload for " + caller);
            }
        }

        using var image = new MemoryStream(rewritten);
        var mod = AssemblyLoadContext.Default.LoadFromStream(image);
        var fixture = mod.GetType("Inspection.InspectionMod", throwOnError: true);
        var resource = fixture.GetMethod("Resource").CreateDelegate<Func<Assembly, string, Stream>>();
        var typedResource = fixture.GetMethod("TypedResource").CreateDelegate<Func<Assembly, Type, string, Stream>>();
        var resourceNames = fixture.GetMethod("ResourceNames").CreateDelegate<Func<Assembly, string[]>>();
        var resourceInfo = fixture.GetMethod("ResourceInfo").CreateDelegate<Func<Assembly, string, ManifestResourceInfo>>();

        var previousProvider = PortIlInspectionShim.SourceProvider;
        using var resourceFreeImage = new MemoryStream(unchanged);
        var resourceFreeAssembly = AssemblyLoadContext.Default.LoadFromStream(resourceFreeImage);
        PortIlInspectionShim.SourceProvider = assembly => assembly == resourceFreeAssembly ? rewritten :
            assembly == mod ? throw new InvalidOperationException("Native resource should win.") : previousProvider?.Invoke(assembly);
        try
        {
            using var native = resource(mod, ResourceName);
            Check(native != null && native.ReadByte() == payload[0] && resourceNames(mod).SequenceEqual(new[] { ResourceName }) &&
                resourceInfo(mod, ResourceName) != null, "native manifest resources win for unregistered assemblies");
            using var fallback = typedResource(resourceFreeAssembly, fixture, "payload");
            Check(fallback != null && fallback.ReadByte() == payload[0] &&
                resourceNames(resourceFreeAssembly).SequenceEqual(new[] { ResourceName }) &&
                resourceInfo(resourceFreeAssembly, ResourceName) != null, "missing native resources use the provided PE image");
        }
        finally
        {
            PortIlInspectionShim.SourceProvider = previousProvider;
        }

        PortIlInspectionShim.RegisterLoadedImage(mod, rewritten);
        // The second assembly has no native resources, so its registered image is the only source.
        PortIlInspectionShim.RegisterLoadedImage(resourceFreeAssembly, rewritten);
        using (var first = resource(resourceFreeAssembly, ResourceName))
        using (var second = typedResource(resourceFreeAssembly, fixture, "payload"))
        using (var copy = new MemoryStream())
        {
            Check(first != null && second != null && !first.CanWrite && !second.CanWrite && !ReferenceEquals(first, second),
                "registered resources return fresh read-only streams");
            Check(first.ReadByte() == payload[0] && second.Position == 0,
                "registered resource streams have independent positions");
            second.CopyTo(copy);
            Check(copy.ToArray().SequenceEqual(payload), "registered image supplies the exact embedded payload");
        }
        var info = resourceInfo(resourceFreeAssembly, ResourceName);
        Check(resourceNames(resourceFreeAssembly).SequenceEqual(new[] { ResourceName }) && info != null &&
            info.ResourceLocation == (ResourceLocation.Embedded | ResourceLocation.ContainedInManifestFile) &&
            info.FileName == null && info.ReferencedAssembly == null, "registered image supplies embedded manifest metadata");
        Check(resource(mod, "missing") == null && typedResource(mod, fixture, "missing") == null &&
            resourceInfo(mod, "missing") == null, "missing registered resources return null");
        var body = fixture.GetMethod("Body").CreateDelegate<Func<MethodBase, MethodBody>>();
        var resolveString = fixture.GetMethod("String").CreateDelegate<Func<Module, int, string>>();
        var resolveMember = fixture.GetMethod("Member").CreateDelegate<Func<Module, int, MemberInfo>>();
        var resolveGenericMember = fixture.GetMethod("GenericMember").CreateDelegate<GenericMemberCall>();
        var target = fixture.GetMethod("Unchanged");
        byte[] actualIl = body(target).GetILAsByteArray();
        Check(actualIl.SequenceEqual(target.GetMethodBody().GetILAsByteArray()), "rewritten method runs against the registered image");
        using var registered = ModuleDefMD.Load(rewritten);
        var methodsAfterRewrite = registered.GetTypes().Single(type => type.Name == "InspectionMod").Methods;
        var definition = methodsAfterRewrite.Single(method => method.Name == "Unchanged");
        int memberToken = ReadToken(definition, actualIl, Code.Callvirt);
        var expectedMember = typeof(MemberInfo).GetProperty("Name").GetMethod;
        Check(Equals(resolveMember(target.Module, memberToken), expectedMember) &&
            Equals(resolveGenericMember(target.Module, memberToken, Type.EmptyTypes, Type.EmptyTypes), expectedMember),
            "both rewritten member resolution overloads execute");
        var literal = fixture.GetMethod("Literal");
        int stringToken = ReadToken(methodsAfterRewrite.Single(method => method.Name == "Literal"),
            body(literal).GetILAsByteArray(), Code.Ldstr);
        Check(resolveString(target.Module, stringToken) == "inspection mod",
            "rewritten string resolution executes");
        Console.WriteLine("IL inspection rewrite and execution tests passed.");
    }

    private static MethodInfo OriginalSibling(MethodInfo target)
    {
        int slot = target.GetCustomAttribute<StaticHookTargetAttribute>().SlotId;
        return target.DeclaringType.GetMethod($"{target.Name}__PortOrig_{slot}", BindingFlags.Static | BindingFlags.NonPublic);
    }

    private static (int, Type, bool) Local(LocalVariableInfo local) => (local.LocalIndex, local.LocalType, local.IsPinned);

    private static (ExceptionHandlingClauseOptions, int, int, int, int, Type, int) Clause(ExceptionHandlingClause clause) =>
        (clause.Flags, clause.TryOffset, clause.TryLength, clause.HandlerOffset, clause.HandlerLength,
            clause.Flags == ExceptionHandlingClauseOptions.Clause ? clause.CatchType : null,
            clause.Flags == ExceptionHandlingClauseOptions.Filter ? clause.FilterOffset : -1);

    private static int ReadToken(MethodDef method, byte[] il, Code opcode)
    {
        int offset = checked((int)method.Body.Instructions.Single(instruction => instruction.OpCode.Code == opcode).Offset);
        return BinaryPrimitives.ReadInt32LittleEndian(il.AsSpan(offset + 1, sizeof(int)));
    }

    private static byte[] Compile(string name, string source, byte[] payload = null)
    {
        var references = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")).Split(Path.PathSeparator)
            .Select(file => MetadataReference.CreateFromFile(file));
        var compilation = CSharpCompilation.Create(name, new[] { CSharpSyntaxTree.ParseText(source) }, references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, optimizationLevel: OptimizationLevel.Release));
        using var image = new MemoryStream();
        var resources = payload == null ? null :
            new[] { new ResourceDescription(ResourceName, () => new MemoryStream(payload, writable: false), isPublic: true) };
        var emitted = compilation.Emit(image, manifestResources: resources);
        Check(emitted.Success, string.Join(Environment.NewLine, emitted.Diagnostics));
        return image.ToArray();
    }

    private static void Check(bool condition, string label)
    {
        if (!condition) throw new InvalidOperationException(label);
    }
}
