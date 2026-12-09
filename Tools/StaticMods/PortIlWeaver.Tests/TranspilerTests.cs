using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.Loader;
using HarmonyLib;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using ProbablyStolen.Port.Mods;
using Cecil = DseCecil;

internal static class TranspilerTests
{
    private delegate int RefCall(ref int value, out int other, bool fail);
    private delegate void CounterCall<T>(ref T instance, ref int value);

    private const string ModSource = """
        using System.Collections.Generic;
        using System.Reflection;
        using System.Reflection.Emit;
        using HarmonyLib;

        public static class ModFixture
        {
            public static Harmony Create(string id) => new Harmony(id);
            public static void ClassPatch(Harmony harmony, bool withAttributes)
            {
                var processor = harmony.CreateClassProcessor(typeof(Attributed));
                if (withAttributes) processor.PatchWithAttributes();
                else processor.Patch();
            }
            [HarmonyDebug]
            public static bool Override([HarmonyArgument(0)] int renamed, ref int __result)
            { __result = renamed + 12; return false; }
            public static void ProcessorPatch(Harmony harmony, MethodBase target) =>
                harmony.CreateProcessor(target).AddPrefix(typeof(ModFixture).GetMethod(nameof(Override))).Patch();
            public static void Category(Harmony harmony, bool remove)
            {
                if (remove) harmony.UnpatchCategory("test-category");
                else harmony.PatchCategory("test-category");
            }
            private class State { private int count = 2; }
            public static int TraverseField()
            {
                var field = Traverse.Create(new State()).Field<int>("count");
                field.Value += 3;
                return field.Value;
            }
            public static void Patch(Harmony harmony, MethodBase target, HarmonyMethod callback) =>
                harmony.Patch(target, transpiler: callback);
            public static void PatchInvalid(Harmony harmony, MethodBase target) =>
                harmony.Patch(target, postfix: new HarmonyMethod(typeof(ModFixture).GetMethod(nameof(Postfix))),
                    transpiler: new HarmonyMethod(typeof(ModFixture).GetMethod(nameof(Invalid))));
            public static IEnumerable<CodeInstruction> Invalid(IEnumerable<CodeInstruction> instructions) => null;
            public static void Postfix(ref int __result) => __result++;
            public static void PatchAll(Harmony harmony) => harmony.PatchAll(typeof(ModFixture).Assembly);
            public static void RemoveMethod(Harmony harmony, MethodBase target, MethodInfo callback) =>
                harmony.Unpatch(target, callback);
            public static void RemoveStage(Harmony harmony, MethodBase target) =>
                harmony.Unpatch(target, HarmonyPatchType.Transpiler, harmony.Id);
            public static void RemoveOwner(Harmony harmony) => harmony.UnpatchAll(harmony.Id);

            public static IEnumerable<CodeInstruction> Replace(IEnumerable<CodeInstruction> instructions, int from, int to)
            {
                return new CodeMatcher(instructions).MatchStartForward(
                    new CodeMatch(i => i.LoadsConstant((long)from)))
                    .Repeat(m => m.Set(OpCodes.Ldc_I4, to).Advance(1)).InstructionEnumeration();
            }
        }

        [HarmonyPatch("TranspilerDispatchTarget", "Value")]
        [HarmonyPriority(0)]
        public static class Conventional
        {
            public static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions) =>
                ModFixture.Replace(instructions, 5, 8);
        }

        [HarmonyPatch("TranspilerDispatchTarget", "Value")]
        [HarmonyPriority(200)]
        [HarmonyPatchCategory("test-category")]
        public static class Attributed
        {
            [HarmonyTranspiler]
            public static IEnumerable<CodeInstruction> Rewrite(IEnumerable<CodeInstruction> instructions) =>
                ModFixture.Replace(instructions, 5, 13);
        }
        """;

    internal static void Run()
    {
        var references = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES"))
            .Split(Path.PathSeparator)
            .Append(typeof(Harmony).Assembly.Location)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Select(file => MetadataReference.CreateFromFile(file));
        var compilation = CSharpCompilation.Create("TranspilerModFixture", new[] { CSharpSyntaxTree.ParseText(ModSource) },
            references, new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, optimizationLevel: OptimizationLevel.Release));
        using var image = new MemoryStream();
        var emit = compilation.Emit(image);
        Check(emit.Success, string.Join(Environment.NewLine, emit.Diagnostics));
        using (var validationImage = new MemoryStream(image.ToArray()))
        using (var module = DseCecil.ModuleDefinition.ReadModule(validationImage))
            Check(PortHarmonyHooks.ValidateImage(module), "Metadata validator accepts an external mod using manual transpiler APIs");
        image.Position = 0;
        var assembly = AssemblyLoadContext.Default.LoadFromStream(image);

        var fixture = assembly.GetType("ModFixture", throwOnError: true);
        var create = Bind<Func<string, Harmony>>("Create");
        var patch = Bind<Action<Harmony, MethodBase, HarmonyMethod>>("Patch");
        var patchInvalid = Bind<Action<Harmony, MethodBase>>("PatchInvalid");
        var patchAll = Bind<Action<Harmony>>("PatchAll");
        var removeMethod = Bind<Action<Harmony, MethodBase, MethodInfo>>("RemoveMethod");
        var removeStage = Bind<Action<Harmony, MethodBase>>("RemoveStage");
        var removeOwner = Bind<Action<Harmony>>("RemoveOwner");
        var mod = new LoadedMod(assembly, "transpiler-fixture");
        var target = typeof(TranspilerDispatchTarget).GetMethod(nameof(TranspilerDispatchTarget.Value));
        var first = assembly.GetType("Conventional", throwOnError: true).GetMethod("Transpiler");
        var second = assembly.GetType("Attributed", throwOnError: true).GetMethod("Rewrite");

        PortHarmonyHooks.Register(mod);
        try
        {
            Check(Bind<Func<int>>("TraverseField")() == 5, "External mod reads and writes a typed private field");
            var processorOwner = create("processor");
            var classPatch = Bind<Action<Harmony, bool>>("ClassPatch");
            foreach (bool withAttributes in new[] { false, true })
            {
                classPatch(processorOwner, withAttributes);
                Check(TranspilerDispatchTarget.Value() == 13, "Class processor applies the selected transpiler");
                removeOwner(processorOwner);
            }
            var category = Bind<Action<Harmony, bool>>("Category");
            var categoryOwner = create("category");
            classPatch(processorOwner, true);
            category(categoryOwner, false);
            category(categoryOwner, true);
            Check(Harmony.GetPatchInfo(target).Transpilers.Select(p => p.owner).SequenceEqual(new[] { processorOwner.Id }),
                "Category removal preserves another owner's identical callback");
            removeOwner(processorOwner);
            var parameterizedTarget = typeof(TranspilerDispatchTarget).GetMethod(nameof(TranspilerDispatchTarget.Echo));
            Bind<Action<Harmony, MethodBase>>("ProcessorPatch")(processorOwner, parameterizedTarget);
            Check(TranspilerDispatchTarget.Echo(7) == 19 && TranspilerDispatchTarget.Echo(9) == 21,
                "Manual processor binds a renamed argument to its original index on a HarmonyDebug callback");
            removeOwner(processorOwner);
            var early = create("early");
            var late = create("late");
            patch(late, target, new HarmonyMethod(second, priority: 800));
            Check(TranspilerDispatchTarget.Value() == 13, "Manual Harmony.Patch activates a transpiler");
            patch(early, target, new HarmonyMethod(first, priority: 0, before: new[] { "late" }));
            Check(TranspilerDispatchTarget.Value() == 8, "HarmonyBefore overrides the transpiler stage priority");
            Check(Harmony.GetPatchInfo(target).Transpilers.Count == 2, "Harmony patch info includes both transpilers");
            try
            {
                patchInvalid(create("invalid"), target);
                throw new InvalidOperationException("Expected invalid transpiler registration to fail");
            }
            catch (InvalidOperationException error) when (error.InnerException != null &&
                error.ToString().Contains("A transpiler returned null", StringComparison.Ordinal))
            {
                Check(TranspilerDispatchTarget.Value() == 8 && Harmony.GetPatchInfo(target).Postfixes.Count == 0 &&
                    Harmony.GetPatchInfo(target).Transpilers.Count == 2,
                    "Failed registration preserves the previous body and callback list");
            }

            removeMethod(early, target, first);
            Check(TranspilerDispatchTarget.Value() == 13, "Removing a transpiler by method rebuilds the remaining body");
            removeStage(late, target);
            Check(TranspilerDispatchTarget.Value() == 5, "Removing the last transpiler restores the original body");

            var scan = create("scan");
            patchAll(scan);
            Check(TranspilerDispatchTarget.Value() == 13, "PatchAll applies attribute and convention with priority ordering");
            Check(Harmony.GetPatchInfo(target).Transpilers.Select(patch => patch.PatchMethod)
                .ToHashSet().SetEquals(new[] { first, second }), "PatchAll records convention and attribute callbacks");
            removeOwner(scan);
            Check(TranspilerDispatchTarget.Value() == 5 && !Harmony.GetAllPatchedMethods().Contains(target),
                "Harmony.UnpatchAll removes scanned transpilers for its owner");
            patchAll(scan);
            Check(TranspilerDispatchTarget.Value() == 13, "PatchAll can register again after Harmony.UnpatchAll");
        }
        finally
        {
            PortHarmonyHooks.Remove(mod);
        }
        Check(TranspilerDispatchTarget.Value() == 5 && !Harmony.GetAllPatchedMethods().Contains(target),
            "Unloading the mod restores the original and removes the target from the patch registry");
        Console.WriteLine("Transpiler Harmony registration and removal fixtures passed.");

        T Bind<T>(string name) where T : Delegate => fixture.GetMethod(name).CreateDelegate<T>();
    }

    internal static void RunWoven(Type fixture, byte[] image)
    {
        var previousProvider = PortHarmonyHooks.SourceAssemblyProvider;
        PortHarmonyHooks.SourceAssemblyProvider = assembly => assembly == fixture.Assembly
            ? image
            : previousProvider?.Invoke(assembly);
        try
        {
            CheckReflectionImporter(fixture);

            var transform = fixture.GetMethod("Transform");
            var invoke = transform.CreateDelegate<Func<int, int>>();
            Check(invoke(4) == 21, "Original woven method");
            WithBody(transform, nameof(ReplaceCallAndConstant), () =>
            {
                using var observer = StaticModHooks.Register("body-pipeline", transform,
                    new HookCallback(Callback(nameof(Prefix))), new HookCallback(Callback(nameof(Postfix))),
                    new HookCallback(Callback(nameof(Finalizer))));
                Check(invoke(4) == 16, "Prefix argument flows into replaced call and postfix/finalizer see its result");
                Check(invoke(-4) == 41, "Prefix result cancellation skips the transformed body");
            });
            Check(invoke(4) == 21, "Removing a replacement restores woven fast path");
            WithBody(transform, nameof(EmitImportedOperands), () =>
                Check(invoke(4) == 11 && invoke(-9) == 16,
                    "Transformed body executes imported constructor, field, and method operands"));

            var instance = Activator.CreateInstance(fixture);
            var readField = fixture.GetMethod("ReadField");
            var fieldCall = readField.CreateDelegate<Func<int>>(instance);
            WithBody(readField, nameof(ReplaceFieldLoad), () =>
                Check(fieldCall() == 51, "A field operand can be replaced with a static method call receiving this"));

            var generic = fixture.GetMethod("ReadGeneric");
            var genericCall = generic.CreateDelegate<Func<int>>();
            Check(genericCall() == 15, "Original closed generic call");
            WithBody(generic, nameof(ChangeGenericArgument), () =>
                Check(genericCall() == 6, "Closed generic call receives an argument from an added string local"));

            var @switch = fixture.GetMethod("Switch");
            var switchCall = @switch.CreateDelegate<Func<int, int>>();
            WithBody(@switch, nameof(ChangeSwitchCase), () =>
            {
                int[] expected = { 7, 47, 13, 79, 26, 53, 7 };
                Check(Enumerable.Range(-1, expected.Length).Select(switchCall).SequenceEqual(expected),
                    "Switch label array preserves all case targets and the default");
            });

            var counterType = fixture.Assembly.GetType("Counter", throwOnError: true);
            var counterCheck = typeof(TranspilerTests).GetMethod(nameof(CheckStructReceiver), BindingFlags.Static | BindingFlags.NonPublic)
                .MakeGenericMethod(counterType).CreateDelegate<Action>();
            counterCheck();

            var branch = fixture.GetMethod("Branch");
            var branchCall = branch.CreateDelegate<Func<bool, int>>();
            WithBody(branch, nameof(ExpandShortBranch), () =>
            {
                Check(branchCall(true) == 3, "Expanded short branch reaches its target label");
                Check(branchCall(false) == 11, "Expanded short branch retains fallthrough");
            });
            WithBody(branch, IlInspectionTests.LoadRewrittenGeneratorTranspiler(), () =>
                Check(branchCall(true) == 12 && branchCall(false) == 20,
                    "Rewritten external transpiler uses numeric added locals and a new branch without colliding with original allocations"));

            var handlers = fixture.GetMethod("TryCatch");
            var handlerCall = handlers.CreateDelegate<Func<bool, int>>();
            WithBody(handlers, nameof(ChangeTryConstant), () =>
            {
                Check(handlerCall(false) == 29, "Rewritten try region returns its new constant");
                Check(handlerCall(true) == 31, "Transformed method preserves its catch region");
            });

            var throwing = fixture.GetMethod("Throwing");
            var throwingCall = throwing.CreateDelegate<RefCall>(instance);
            WithBody(throwing, nameof(ChangeRefConstants), () =>
            {
                var value = 2;
                Check(throwingCall(ref value, out var other, false) == 9 && value == 9 && other == 27,
                    "Instance replacement writes ref/out arguments on success");
                value = 3;
                other = -1;
                try
                {
                    throwingCall(ref value, out other, true);
                    throw new InvalidOperationException("Expected the transformed body to throw");
                }
                catch (InvalidOperationException error) when (error.Message == "original")
                {
                    Check(value == 10 && other == 27, "Instance replacement writes ref/out arguments on failure");
                }
            });
        }
        finally
        {
            PortHarmonyHooks.SourceAssemblyProvider = previousProvider;
        }

        Console.WriteLine("Transpiler woven-body fixtures passed.");
    }

    private static void CheckReflectionImporter(Type fixture)
    {
        var parametersFactory = typeof(PortHarmonyHooks.PortTranspilerEngine).GetMethod(
            "CreateTranspilerModuleParameters", BindingFlags.Static | BindingFlags.NonPublic);
        Check(parametersFactory != null, "Transpiler module parameter factory is available");
        var parameters = (Cecil.ModuleParameters)parametersFactory.Invoke(null, null);
        Check(parameters.Kind == Cecil.ModuleKind.Dll && parameters.Runtime == Cecil.TargetRuntime.Net_4_0 &&
            parameters.Architecture == Cecil.TargetArchitecture.I386,
            "Transpiler module parameters retain the DLL kind, CLR runtime, and architecture");
        Check(parameters.ReflectionImporterProvider?.GetType().Name == "Il2CppSafeReflectionImporterProvider",
            "Transpiler module parameters install the IL2CPP-safe reflection importer provider");

        using var module = Cecil.ModuleDefinition.CreateModule("TranspilerImporterFixture", parameters);
        Check(parameters.ReflectionImporterProvider.GetReflectionImporter(module).GetType().Name ==
            "Il2CppSafeReflectionImporter", "The transpiler provider creates the IL2CPP-safe reflection importer");

        var listType = typeof(List<int>);
        var add = module.ImportReference(listType.GetMethod(nameof(List<int>.Add)));
        var listElement = (Cecil.GenericParameter)add.Parameters[0].ParameterType;
        var addOwner = (Cecil.GenericInstanceType)add.DeclaringType;
        Check(add.HasThis && !add.ExplicitThis && add.CallingConvention == Cecil.MethodCallingConvention.Default &&
            addOwner.GenericArguments[0].MetadataType == Cecil.MetadataType.Int32 &&
            listElement.Position == 0 && ReferenceEquals(listElement.Owner, addOwner.ElementType),
            "Closed List<int>.Add references the declaring type parameter in its definition signature");

        var genericHolder = fixture.Assembly.GetType("GenericHolder`1", throwOnError: true).MakeGenericType(typeof(int));
        var first = (Cecil.GenericInstanceMethod)module.ImportReference(
            genericHolder.GetMethod("First").MakeGenericMethod(typeof(string)));
        var firstOwner = (Cecil.GenericInstanceType)first.ElementMethod.DeclaringType;
        var firstParameter = (Cecil.GenericParameter)first.ElementMethod.ReturnType;
        var secondParameter = (Cecil.GenericParameter)first.ElementMethod.Parameters[1].ParameterType;
        Check(!first.HasThis && firstOwner.GenericArguments[0].MetadataType == Cecil.MetadataType.Int32 &&
            first.GenericArguments[0].MetadataType == Cecil.MetadataType.String &&
            firstParameter.Position == 0 && ReferenceEquals(firstParameter.Owner, firstOwner.ElementType) &&
            secondParameter.Position == 0 && ReferenceEquals(secondParameter.Owner, first.ElementMethod),
            "Closed generic method distinguishes declaring type parameters from method parameters");

        var tupleField = module.ImportReference(typeof(ValueTuple<string, int>).GetField("Item2"));
        var tupleOwner = (Cecil.GenericInstanceType)tupleField.DeclaringType;
        var fieldParameter = (Cecil.GenericParameter)tupleField.FieldType;
        Check(tupleOwner.GenericArguments[1].MetadataType == Cecil.MetadataType.Int32 && fieldParameter.Position == 1 &&
            ReferenceEquals(fieldParameter.Owner, tupleOwner.ElementType),
            "Constructed generic field retains the open type parameter in its definition signature");

        var holder = fixture.Assembly.GetType("OperandHolder", throwOnError: true);
        var constructor = module.ImportReference(holder.GetConstructor(new[] { typeof(int) }));
        Check(constructor.Name == ".ctor" && constructor.HasThis && !constructor.ExplicitThis &&
            constructor.ReturnType.MetadataType == Cecil.MetadataType.Void &&
            constructor.Parameters[0].ParameterType.MetadataType == Cecil.MetadataType.Int32,
            "Imported constructor preserves instance calling convention and signature");
        var counter = fixture.Assembly.GetType("Counter", throwOnError: true);
        var bump = module.ImportReference(counter.GetMethod("Bump"));
        var reference = module.ImportReference(fixture.GetMethod("Reference"));
        Check(bump.Parameters[0].ParameterType is Cecil.ByReferenceType { ElementType.MetadataType: Cecil.MetadataType.Int32 } &&
            reference.ReturnType is Cecil.ByReferenceType { ElementType.MetadataType: Cecil.MetadataType.Int32 },
            "Imported by-reference parameters and return types preserve their element type");
    }

    private static IEnumerable<CodeInstruction> EmitImportedOperands(IEnumerable<CodeInstruction> instructions,
        MethodBase __originalMethod)
    {
        var holder = __originalMethod.DeclaringType.Assembly.GetType("OperandHolder", throwOnError: true);
        var list = typeof(List<int>);
        var tuple = typeof(ValueTuple<int, string>);
        var single = typeof(Enumerable).GetMethods().Single(method => method.Name == nameof(Enumerable.Single) &&
            method.GetParameters().Length == 1).MakeGenericMethod(typeof(int));
        return new[]
        {
            new CodeInstruction(OpCodes.Newobj, list.GetConstructor(Type.EmptyTypes)),
            new CodeInstruction(OpCodes.Dup),
            new CodeInstruction(OpCodes.Ldarg_0),
            new CodeInstruction(OpCodes.Callvirt, list.GetMethod(nameof(List<int>.Add))),
            new CodeInstruction(OpCodes.Call, single),
            new CodeInstruction(OpCodes.Call, typeof(Math).GetMethod(nameof(Math.Abs), new[] { typeof(int) })),
            new CodeInstruction(OpCodes.Newobj, holder.GetConstructor(new[] { typeof(int) })),
            new CodeInstruction(OpCodes.Ldfld, holder.GetField("Value")),
            new CodeInstruction(OpCodes.Ldsfld, holder.GetField("Offset")),
            new CodeInstruction(OpCodes.Add),
            new CodeInstruction(OpCodes.Ldstr, nameof(EmitImportedOperands)),
            new CodeInstruction(OpCodes.Newobj, tuple.GetConstructor(new[] { typeof(int), typeof(string) })),
            new CodeInstruction(OpCodes.Ldfld, tuple.GetField("Item1")),
            new CodeInstruction(OpCodes.Ret)
        };
    }

    private static void WithBody(MethodInfo target, string callback, Action verify) => WithBody(target, Callback(callback), verify);

    private static void WithBody(MethodInfo target, MethodInfo callback, Action verify)
    {
        var slot = target.GetCustomAttribute<StaticHookTargetAttribute>().SlotId;
        var body = PortHarmonyHooks.PortTranspilerEngine.Compile(target, new[] { callback });
        try
        {
            StaticModHooks.SetTranspiledBody(target, body);
            Check(StaticModHooks.IsSlotActive(slot), "A replacement alone activates the woven slot");
            verify();
        }
        finally
        {
            StaticModHooks.SetTranspiledBody(target, null);
        }
        Check(!StaticModHooks.IsSlotActive(slot), "Clearing the replacement deactivates an otherwise unused slot");
    }

    private static void CheckStructReceiver<T>() where T : struct
    {
        var target = typeof(T).GetMethod("Bump");
        var bump = target.CreateDelegate<CounterCall<T>>();
        var total = typeof(T).GetField("Total");
        WithBody(target, nameof(ChangeCounterStep), () =>
        {
            T counter = default;
            int value = 2;
            bump(ref counter, ref value);
            Check(value == 6 && (int)total.GetValue(counter) == 6, "Replacement writes back struct receiver and ref argument");
            bump(ref counter, ref value);
            Check(value == 10 && (int)total.GetValue(counter) == 16, "Replacement sees the previous receiver writeback");
        });
    }

    private static IEnumerable<CodeInstruction> ChangeCounterStep(IEnumerable<CodeInstruction> instructions)
    {
        foreach (var instruction in instructions)
        {
            if (instruction.LoadsConstant(1L)) WriteInteger(instruction, 4);
            yield return instruction;
        }
    }

    private static IEnumerable<CodeInstruction> ChangeGenericArgument(IEnumerable<CodeInstruction> instructions, ILGenerator generator)
    {
        var list = instructions.ToList();
        var operand = (MethodInfo)list.Single(instruction => instruction.opcode == OpCodes.Call).operand;
        Check(operand.GetGenericArguments().SequenceEqual(new[] { typeof(string) }) &&
            operand.DeclaringType.GetGenericArguments().SequenceEqual(new[] { typeof(int) }) &&
            !operand.ContainsGenericParameters, "Transpiler sees the closed method on a closed generic declaring type");
        var local = PortIlInspectionShim.DeclareLocal(generator, typeof(string));
        var index = list.FindIndex(instruction => instruction.LoadsConstant(15L));
        Check(index >= 0, "Fixture pushes the original generic argument");
        list[index].opcode = OpCodes.Ldstr;
        list[index].operand = "length";
        list.InsertRange(index + 1, new[]
        {
            new CodeInstruction(OpCodes.Stloc, local),
            new CodeInstruction(OpCodes.Ldloc, local),
            new CodeInstruction(OpCodes.Callvirt, typeof(string).GetProperty(nameof(string.Length)).GetMethod)
        });
        return list;
    }

    private static IEnumerable<CodeInstruction> ChangeSwitchCase(IEnumerable<CodeInstruction> instructions)
    {
        var list = instructions.ToList();
        var branch = list.Single(instruction => instruction.opcode == OpCodes.Switch);
        Check(branch.operand is Label[] { Length: 5 }, "Transpiler receives a switch label array");
        WriteInteger(list.Single(instruction => instruction.LoadsConstant(71L)), 79);
        return list;
    }

    private static bool Prefix(ref int value, ref int __result)
    {
        if (value >= 0)
        {
            value++;
            return true;
        }
        __result = 35;
        return false;
    }

    private static void Postfix(ref int __result) => __result += 2;
    private static void Finalizer(ref int __result) => __result += 4;

    private static IEnumerable<CodeInstruction> ReplaceCallAndConstant(
        IEnumerable<CodeInstruction> instructions, MethodBase __originalMethod)
    {
        Check(__originalMethod.Name == "Transform", "Transpiler receives the wrapper method identity");
        var apply = __originalMethod.DeclaringType.GetMethod("Apply");
        foreach (var instruction in instructions)
        {
            if (instruction.LoadsConstant(17L))
                WriteInteger(instruction, 2);
            if (instruction.Calls(apply))
                instruction.operand = __originalMethod.DeclaringType.GetMethod("Multiply");
            yield return instruction;
        }
    }

    private static IEnumerable<CodeInstruction> ReplaceFieldLoad(
        IEnumerable<CodeInstruction> instructions, MethodBase __originalMethod)
    {
        var storage = __originalMethod.DeclaringType.GetField("stored", BindingFlags.NonPublic | BindingFlags.Instance);
        foreach (var instruction in instructions)
        {
            if (instruction.opcode == OpCodes.Ldfld && Equals(storage, instruction.operand))
            {
                instruction.opcode = OpCodes.Call;
                instruction.operand = __originalMethod.DeclaringType.GetMethod("ReadModifiedField");
            }
            yield return instruction;
        }
    }

    private static IEnumerable<CodeInstruction> ExpandShortBranch(IEnumerable<CodeInstruction> instructions, ILGenerator generator)
    {
        var list = instructions.ToList();
        var branch = list.Single(instruction => instruction.opcode.FlowControl == FlowControl.Cond_Branch);
        Check(branch.operand is Label, "Transpiler sees a Harmony branch label");
        var label = (Label)branch.operand;
        var destination = list.Single(instruction => instruction.labels.Contains(label));
        var index = list.IndexOf(destination);
        Check(index > list.IndexOf(branch), "Fixture uses a forward conditional branch");
        if (branch.opcode == OpCodes.Brtrue) branch.opcode = OpCodes.Brtrue_S;
        if (branch.opcode == OpCodes.Brfalse) branch.opcode = OpCodes.Brfalse_S;
        Check(branch.opcode == OpCodes.Brtrue_S || branch.opcode == OpCodes.Brfalse_S,
            "Fixture uses a boolean branch");
        var replacement = PortIlInspectionShim.DefineLabel(generator);
        destination.labels.Add(replacement);
        branch.operand = replacement;
        list.InsertRange(index, Enumerable.Range(0, 160).Select(_ => new CodeInstruction(OpCodes.Nop)));
        return list;
    }

    private static IEnumerable<CodeInstruction> ChangeTryConstant(IEnumerable<CodeInstruction> instructions)
    {
        var changed = false;
        foreach (var instruction in instructions)
        {
            if (instruction.LoadsConstant(23L))
            {
                WriteInteger(instruction, 29);
                changed = true;
            }
            yield return instruction;
        }
        Check(changed, "Transpiler visited the try body");
    }

    private static IEnumerable<CodeInstruction> ChangeRefConstants(IEnumerable<CodeInstruction> instructions)
    {
        foreach (var instruction in instructions)
        {
            if (instruction.LoadsConstant(3L)) WriteInteger(instruction, 7);
            if (instruction.LoadsConstant(19L)) WriteInteger(instruction, 27);
            yield return instruction;
        }
    }

    private static void WriteInteger(CodeInstruction instruction, int value)
    {
        instruction.opcode = OpCodes.Ldc_I4;
        instruction.operand = value;
    }

    private static MethodInfo Callback(string name) =>
        typeof(TranspilerTests).GetMethod(name, BindingFlags.NonPublic | BindingFlags.Static);

    private static void Check(bool condition, string label)
    {
        if (!condition) throw new InvalidOperationException(label);
    }
}

// Mirrors the weaver's wrapper/original method layout in the harness assembly so
// Harmony's production scope check still permits only game-assembly targets.
public static class TranspilerDispatchTarget
{
    private const int Slot = 512;
    private static readonly MethodInfo Target = typeof(TranspilerDispatchTarget).GetMethod(nameof(Value));

    [StaticHookTarget(Slot)]
    public static int Value() => StaticModHooks.IsSlotActive(Slot)
        ? StaticModHooks.Invoke<int>(Target, null, Array.Empty<object>(), _ => Value__PortOrig_512())
        : Value__PortOrig_512();

    private static int Value__PortOrig_512() => 5;

    private const int EchoSlot = 513;
    private static readonly MethodInfo EchoTarget = typeof(TranspilerDispatchTarget).GetMethod(nameof(Echo));
    [StaticHookTarget(EchoSlot)]
    public static int Echo(int value) => StaticModHooks.IsSlotActive(EchoSlot)
        ? StaticModHooks.Invoke<int>(EchoTarget, null, new object[] { value }, args => Echo__PortOrig_513((int)args[0]))
        : Echo__PortOrig_513(value);
    private static int Echo__PortOrig_513(int value) => value;
}
