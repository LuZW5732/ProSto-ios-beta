using System.Buffers.Binary;
using System.Reflection;
using System.Runtime.Loader;
using System.Runtime.Serialization;
using dnlib.DotNet;
using dnlib.DotNet.Emit;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using ProbablyStolen.Port.Mods;
using Emit = System.Reflection.Emit;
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

    private const string SelfPatchSource = """
        using System;
        using System.Reflection;
        using HarmonyLib;

        public static class HomeCloset
        {
            public static bool SlotAccepts(int index, string item) => index > 0 && item == "book";
            public static int Unrelated() => 42;
            public static int ManualTarget() => 12;

            public sealed class Shelf
            {
                public int Offset { get; } = 5;

                public int Put(ref int count, out int written)
                {
                    count += Offset;
                    written = count * 2;
                    return written + 1;
                }

                public int Put(int count, int written) => count + written;
                public int this[int index] => index + Offset;
            }
        }

        [HarmonyPatch(typeof(HomeCloset), nameof(HomeCloset.SlotAccepts), typeof(int), typeof(string))]
        public static class ClosetPatch
        {
            public static void Prefix(ref int index) => index = -index;
            public static void Postfix(ref bool __result) => __result = !__result;
        }

        [HarmonyPatch(typeof(HomeCloset.Shelf))]
        public static class ShelfPatch
        {
            [HarmonyPatch(nameof(HomeCloset.Shelf.Put), new[] { typeof(int), typeof(int) },
                new[] { ArgumentType.Ref, ArgumentType.Out })]
            [HarmonyPrefix]
            public static void BeforePut(HomeCloset.Shelf __instance, ref int count) => count += __instance.Offset;

            [HarmonyPatch(nameof(HomeCloset.Shelf.Put), new[] { typeof(int), typeof(int) },
                new[] { ArgumentType.Ref, ArgumentType.Out })]
            [HarmonyPostfix]
            public static void AfterPut(ref int written, ref int __result)
            {
                written += 7;
                __result += 11;
            }
        }

        [HarmonyPatch(typeof(HomeCloset.Shelf), "Item", MethodType.Getter)]
        [HarmonyPatch(new[] { typeof(int) })]
        public static class ShelfIndexerPatch
        {
            public static void Postfix(ref int __result) => __result *= 2;
        }

        public sealed class BulkTarget
        {
            public int Number => 10;
            public int ReadDay(DayOfWeek day) => (int)day;
            public int ReadSpan(Span<int> values) => values.Length;
            public T Identity<T>(T value) => value;
        }

        [HarmonyPatch(typeof(BulkTarget))]
        [HarmonyPatchAll]
        public static class BulkPatch
        {
            public static void Postfix(ref int __result) => __result += 20;
        }

        public static class PatchEntry
        {
            public static void Apply(Harmony harmony, Assembly target) => harmony.PatchAll(target);
            public static void ApplyOwn(Harmony harmony) => harmony.PatchAll();
            public static void ApplyManual(Harmony harmony, MethodBase target) =>
                harmony.Patch(target, postfix: new HarmonyMethod(typeof(PatchEntry).GetMethod(nameof(AddToResult))));

            [HarmonyPatch(typeof(HomeCloset), nameof(HomeCloset.ManualTarget))]
            public static void AddToResult(ref int __result) => __result += 30;

            public static void Remove(Harmony harmony) => harmony.UnpatchSelf();
        }
        """;

    private const string GeneratorSource = """
        using System;
        using System.Collections.Generic;
        using System.Linq;
        using System.Reflection.Emit;
        using HarmonyLib;

        public static class GeneratorMod
        {
            public static IEnumerable<CodeInstruction> Transpile(IEnumerable<CodeInstruction> instructions, ILGenerator generator)
            {
                var body = instructions.ToList();
                var originalLabel = (Label)body.Single(instruction => instruction.opcode.FlowControl == FlowControl.Cond_Branch).operand;
                var number = generator.DeclareLocal(typeof(int));
                var text = generator.DeclareLocal(typeof(string), true);
                var destination = generator.DefineLabel();
                if (number.LocalIndex != 1 || text.LocalIndex != 2 || !text.IsPinned || destination.Equals(originalLabel))
                    throw new InvalidOperationException("The added locals and label must follow the original body allocations.");

                // Leave the original branch and local in place, and extend the return path.
                var result = body.Single(instruction => instruction.opcode == OpCodes.Ret);
                var load = new CodeInstruction(OpCodes.Ldloc, number.LocalIndex);
                load.labels.Add(destination);
                body.InsertRange(body.IndexOf(result), new[]
                {
                    new CodeInstruction(OpCodes.Ldstr, "extension"),
                    new CodeInstruction(OpCodes.Stloc, text.LocalIndex),
                    new CodeInstruction(OpCodes.Ldloc, text.LocalIndex),
                    new CodeInstruction(OpCodes.Callvirt, typeof(string).GetProperty(nameof(string.Length)).GetMethod),
                    new CodeInstruction(OpCodes.Stloc, number.LocalIndex),
                    new CodeInstruction(OpCodes.Br, destination),
                    new CodeInstruction(OpCodes.Ldc_I4_1),
                    new CodeInstruction(OpCodes.Add),
                    load,
                    new CodeInstruction(OpCodes.Add)
                });
                return body;
            }
        }
        """;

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
        CheckGeneratorAllocations();
        CheckExternalSlotReservation();
        CheckExternalSelfPatches();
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

    private static void CheckExternalSlotReservation()
    {
        const string source = """
            using HarmonyLib;
            using ProbablyStolen.Port.Mods;

            [HarmonyPatch]
            public static class ExternalMod
            {
                [StaticHookTarget(50001)]
                public static int Target() => 10;
            }
            """;
        byte[] compiled = Compile("ReservedSlotMod", source, referencePath: typeof(HarmonyLib.Harmony).Assembly.Location);
        using var image = new MemoryStream(compiled);
        using var module = DseCecil.ModuleDefinition.ReadModule(image);
        try
        {
            PortHarmonyHooks.ValidateImage(module);
        }
        catch (NotSupportedException exception) when (exception.Message == "External Harmony images cannot declare woven hook slots.")
        {
            return;
        }
        throw new InvalidOperationException("Unrewritten external Harmony image declared a reserved woven slot.");
    }

    private static void CheckExternalSelfPatches()
    {
        byte[] compiled = Compile("SelfPatchMod", SelfPatchSource, referencePath: typeof(HarmonyLib.Harmony).Assembly.Location);
        byte[] rewritten = PortIlInspectionShim.RewriteIfNeeded(compiled);
        Check(!ReferenceEquals(compiled, rewritten) && ReferenceEquals(rewritten, PortIlInspectionShim.RewriteIfNeeded(rewritten)),
            "external self-patch targets trigger an idempotent image rewrite");

        using var image = new MemoryStream(rewritten);
        var assembly = AssemblyLoadContext.Default.LoadFromStream(image);
        PortIlInspectionShim.RegisterLoadedImage(assembly, rewritten);
        var closet = assembly.GetType("HomeCloset", throwOnError: true);
        var shelf = closet.GetNestedType("Shelf");
        var shelfInstance = Activator.CreateInstance(shelf);
        var slot = closet.GetMethod("SlotAccepts");
        var byRefInt = typeof(int).MakeByRefType();
        var put = shelf.GetMethod("Put", new[] { byRefInt, byRefInt });
        var otherPut = shelf.GetMethod("Put", new[] { typeof(int), typeof(int) });
        int slotId = slot.GetCustomAttribute<StaticHookTargetAttribute>()?.SlotId ?? 0;
        int putId = put.GetCustomAttribute<StaticHookTargetAttribute>()?.SlotId ?? 0;
        Check(slotId > 50000 && putId > 50000 && slotId != putId, "self-patch targets have distinct external slots");
        Check(closet.GetMethod("Unrelated").GetCustomAttribute<StaticHookTargetAttribute>() == null &&
            otherPut.GetCustomAttribute<StaticHookTargetAttribute>() == null, "unrelated methods and overloads remain unwoven");

        var indexer = shelf.GetProperty("Item", new[] { typeof(int) }).GetMethod;
        var bulkType = assembly.GetType("BulkTarget", throwOnError: true);
        var bulkInstance = Activator.CreateInstance(bulkType);
        var number = bulkType.GetProperty("Number").GetMethod;
        var readDay = bulkType.GetMethod("ReadDay");
        Check(new[] { indexer, number, readDay }.All(method => method.IsDefined(typeof(StaticHookTargetAttribute), false)),
            "named indexer and eligible bulk methods are woven");
        Check(!bulkType.GetMethod("ReadSpan").IsDefined(typeof(StaticHookTargetAttribute), false) &&
            !bulkType.GetMethod("Identity").IsDefined(typeof(StaticHookTargetAttribute), false) &&
            !bulkType.GetConstructor(Type.EmptyTypes).IsDefined(typeof(StaticHookTargetAttribute), false),
            "bulk selector leaves ref-like parameters, generic methods, and constructors unwoven");

        var accepts = slot.CreateDelegate<Func<int, string, bool>>();
        var entry = assembly.GetType("PatchEntry", throwOnError: true);
        var apply = entry.GetMethod("Apply").CreateDelegate<Action<HarmonyLib.Harmony, Assembly>>();
        var applyOwn = entry.GetMethod("ApplyOwn").CreateDelegate<Action<HarmonyLib.Harmony>>();
        var applyManual = entry.GetMethod("ApplyManual").CreateDelegate<Action<HarmonyLib.Harmony, MethodBase>>();
        var remove = entry.GetMethod("Remove").CreateDelegate<Action<HarmonyLib.Harmony>>();
        var harmony = new HarmonyLib.Harmony("self-patch-fixture");
        var mod = new LoadedMod(assembly, "self-patch-fixture");
        Check(accepts(3, "book") && !accepts(3, "other") && !accepts(0, "book"),
            "static self-patch target executes its baseline");
        Check(InvokePut() == (17, 8, 16), "instance self-patch target executes its ref/out baseline");
        Check(InvokeAccessors() == (8, 10, 5), "indexer and bulk targets execute their baselines");
        PortHarmonyHooks.Register(mod);
        try
        {
            apply(harmony, assembly);
            Check(accepts(3, "book") && accepts(0, "book") && !accepts(-3, "book") && accepts(-3, "other"),
                "static prefix and postfix execute together");
            Check(InvokePut() == (38, 13, 33), "nested instance prefix and postfix preserve ref/out writeback");
            Check((int)otherPut.Invoke(shelfInstance, new object[] { 3, 4 }) == 7, "untargeted overload retains its behavior");
            Check(InvokeAccessors() == (16, 30, 25), "named indexer and eligible bulk methods run their postfixes");
            remove(harmony);
            Check(accepts(3, "book") && !accepts(0, "book") && InvokePut() == (17, 8, 16),
                "unpatch restores both original bodies");
            Check(InvokeAccessors() == (8, 10, 5), "unpatch restores indexer and bulk target bodies");
            applyOwn(harmony);
            Check(accepts(0, "book") && InvokePut() == (38, 13, 33), "parameterless PatchAll reapplies the calling mod's patches");
        }
        finally
        {
            PortHarmonyHooks.Remove(mod);
        }

        var manualTarget = closet.GetMethod("ManualTarget");
        byte[] foreignCompiled = Compile("ForeignSelfPatchMod", SelfPatchSource,
            referencePath: typeof(HarmonyLib.Harmony).Assembly.Location);
        byte[] foreignRewritten = PortIlInspectionShim.RewriteIfNeeded(foreignCompiled);
        using var foreignImage = new MemoryStream(foreignRewritten);
        var foreignAssembly = AssemblyLoadContext.Default.LoadFromStream(foreignImage);
        PortIlInspectionShim.RegisterLoadedImage(foreignAssembly, foreignRewritten);
        var foreignMod = new LoadedMod(foreignAssembly, "foreign-self-patch-fixture");
        var foreignTarget = foreignAssembly.GetType("HomeCloset", throwOnError: true).GetMethod("ManualTarget");
        var invokeManual = manualTarget.CreateDelegate<Func<int>>();
        var invokeForeign = foreignTarget.CreateDelegate<Func<int>>();
        Check(new[] { manualTarget, foreignTarget }.All(method => method.IsDefined(typeof(StaticHookTargetAttribute), false)),
            "method-level selectors weave both manual targets");
        PortHarmonyHooks.Register(mod);
        try
        {
            PortHarmonyHooks.Register(foreignMod);
            Check(invokeManual() == 12 && invokeForeign() == 12, "manual targets execute their original bodies");
            applyManual(harmony, manualTarget);
            Check(invokeManual() == 42, "manual patch invokes the nonstandard callback on its own target");
            try
            {
                applyManual(harmony, foreignTarget);
                throw new InvalidOperationException("Manual patch accepted a woven target from another mod.");
            }
            catch (UnauthorizedAccessException)
            {
                Check(invokeManual() == 42 && invokeForeign() == 12, "foreign rejection preserves both manual targets");
            }
            remove(harmony);
            Check(invokeManual() == 12, "manual unpatch restores the original body");
        }
        finally
        {
            PortHarmonyHooks.Remove(mod);
            PortHarmonyHooks.Remove(foreignMod);
        }

        (int Result, int Count, int Written) InvokePut()
        {
            object[] arguments = { 3, 0 };
            int result = (int)put.Invoke(shelfInstance, arguments);
            return (result, (int)arguments[0], (int)arguments[1]);
        }

        (int Indexer, int Number, int Day) InvokeAccessors() =>
            ((int)indexer.Invoke(shelfInstance, new object[] { 3 }), (int)number.Invoke(bulkInstance, null),
                (int)readDay.Invoke(bulkInstance, new object[] { DayOfWeek.Friday }));
    }

    internal static MethodInfo LoadRewrittenGeneratorTranspiler()
    {
        byte[] compiled = Compile("GeneratorMod", GeneratorSource, referencePath: typeof(HarmonyLib.CodeInstruction).Assembly.Location);
        byte[] rewritten = PortIlInspectionShim.RewriteIfNeeded(compiled);
        Check(!ReferenceEquals(compiled, rewritten) && ReferenceEquals(rewritten, PortIlInspectionShim.RewriteIfNeeded(rewritten)),
            "ILGenerator calls trigger an idempotent image rewrite");
        using var module = ModuleDefMD.Load(rewritten);
        var calls = module.Types.Single(type => type.Name == "GeneratorMod").Methods.Single(method => method.Name == "Transpile")
            .Body.Instructions.Where(instruction => instruction.Operand is IMethod method &&
                (method.Name == "DeclareLocal" || method.Name == "DefineLabel")).ToArray();
        Check(calls.Length == 3, "all three ILGenerator calls remain in the rewritten transpiler");
        CheckCall(calls[0], "DeclareLocal", "System.Reflection.Emit.LocalBuilder", "System.Type");
        CheckCall(calls[1], "DeclareLocal", "System.Reflection.Emit.LocalBuilder", "System.Type", "System.Boolean");
        CheckCall(calls[2], "DefineLabel", "System.Reflection.Emit.Label");

        using var image = new MemoryStream(rewritten);
        return AssemblyLoadContext.Default.LoadFromStream(image).GetType("GeneratorMod", throwOnError: true).GetMethod("Transpile");

        static void CheckCall(Instruction instruction, string name, string returnType, params string[] argumentTypes)
        {
            var target = (IMethod)instruction.Operand;
            Check(instruction.OpCode.Code == Code.Call && !target.MethodSig.HasThis && target.Name == name &&
                target.DeclaringType.FullName == typeof(PortIlInspectionShim).FullName &&
                target.DeclaringType.DefinitionAssembly.Name == typeof(PortIlInspectionShim).Assembly.GetName().Name &&
                target.MethodSig.RetType.FullName == returnType &&
                target.MethodSig.Params.Select(type => type.FullName)
                    .SequenceEqual(argumentTypes.Prepend("System.Reflection.Emit.ILGenerator")),
                "rewrites the exact static ILGenerator shim overload for " + name);
        }
    }

    private static void CheckGeneratorAllocations()
    {
        var runtimeType = new Emit.DynamicMethod("GeneratorType", typeof(void), Type.EmptyTypes).GetILGenerator().GetType();
#pragma warning disable SYSLIB0050
        var generator = (Emit.ILGenerator)FormatterServices.GetUninitializedObject(runtimeType);
        var otherGenerator = (Emit.ILGenerator)FormatterServices.GetUninitializedObject(runtimeType);
#pragma warning restore SYSLIB0050
        Check(!PortIlInspectionShim.GetDeclaredLocals(generator).Any(), "uninitialized ILGenerator starts with no shim locals");
        var first = PortIlInspectionShim.DeclareLocal(generator, typeof(int));
        var snapshot = PortIlInspectionShim.GetDeclaredLocals(generator);
        var second = PortIlInspectionShim.DeclareLocal(generator, typeof(string), true);
        var firstLabel = PortIlInspectionShim.DefineLabel(generator);
        var secondLabel = PortIlInspectionShim.DefineLabel(generator);
        Check(Local(first) == (0, typeof(int), false) && Local(second) == (1, typeof(string), true),
            "shim does not require native ILGenerator state to assign local metadata");
        Check(snapshot.SequenceEqual(new[] { first }) &&
            PortIlInspectionShim.GetDeclaredLocals(generator).SequenceEqual(new[] { first, second }) &&
            !PortIlInspectionShim.GetDeclaredLocals(otherGenerator).Any(), "local snapshots preserve order and generator isolation");
        Check(!firstLabel.Equals(secondLabel), "shim assigns distinct labels on an uninitialized ILGenerator");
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

    private static byte[] Compile(string name, string source, byte[] payload = null, string referencePath = null)
    {
        IEnumerable<string> paths = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")).Split(Path.PathSeparator);
        if (referencePath != null) paths = paths.Append(referencePath).Distinct(StringComparer.OrdinalIgnoreCase);
        var references = paths.Select(file => MetadataReference.CreateFromFile(file));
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
