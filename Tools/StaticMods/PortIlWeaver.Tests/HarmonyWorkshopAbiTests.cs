using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.Loader;
using HarmonyLib;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using ProbablyStolen.Port.Mods;

internal static class HarmonyWorkshopAbiTests
{
    private const string ModSource = """
        using System;
        using System.Collections.Generic;
        using System.Linq;
        using System.Reflection;
        using System.Reflection.Emit;
        using HarmonyLib;

        public static class WorkshopAbiFixture
        {
            private sealed class State
            {
                private int count = 2;
                private int Doubled { get => count * 2; set => count = value / 2; }
                private int Add(int delta) => count + delta;
                private int Add() => count;
                private static int Scale(State state, int factor) => state.count * factor;
            }

            [HarmonyDelegate(typeof(State))]
            [HarmonyDelegate("Scale")]
            private delegate int StaticScale(State state, int factor);

            [HarmonyDelegate(typeof(State), "Add")]
            private delegate int ClosedAdd(int delta);

            [HarmonyDelegate(typeof(State), "Add")]
            private delegate int OpenAdd(State state, int delta);

            [HarmonyDelegate(typeof(State), "Add", new Type[] { })]
            private delegate int OpenRead(State state);

            public static int StaticBinding() => AccessTools.HarmonyDelegate<StaticScale>()(new State(), 4);
            public static int ClosedBinding() => AccessTools.HarmonyDelegate<ClosedAdd>(new State())(3);
            public static int OpenBinding() => AccessTools.HarmonyDelegate<OpenAdd>()(new State(), 5);
            public static int ExplicitBinding() => AccessTools.HarmonyDelegate<OpenRead>()(new State());

            public static bool LookUp()
            {
                var stateType = typeof(State);
                const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
                var name = stateType.AssemblyQualifiedName + ":Add";
                return AccessTools.Method(name, new[] { typeof(int) }) ==
                    stateType.GetMethod("Add", flags, null, new[] { typeof(int) }, null) &&
                    AccessTools.Method(name) == stateType.GetMethod("Add", flags, null, Type.EmptyTypes, null);
            }

            public static bool TraverseMembers()
            {
                var root = Traverse.Create(new State());
                var field = root.Field("count");
                var property = root.Property("Doubled");
                var method = root.Method("Add", 3);
                if (!field.FieldExists() || !property.PropertyExists() || !method.MethodExists() ||
                    root.Field("missing").FieldExists() || root.Property("missing").PropertyExists() ||
                    root.Method("missing").MethodExists() || field.GetValue<int>() != 2)
                    return false;

                field.SetValue(4);
                if (property.GetValue<int>() != 8)
                    return false;
                property.SetValue(12);
                return method.GetValue<int>() == 9 && root.Field<int>("count").Value == 6;
            }

            public static bool RewriteInstructions()
            {
                var matcher = new CodeMatcher(new[]
                {
                    new CodeInstruction(OpCodes.Nop),
                    new CodeInstruction(OpCodes.Ldc_I4_5),
                    new CodeInstruction(OpCodes.Ret)
                });
                matcher.MatchStartForward(new CodeMatch(OpCodes.Ldc_I4_5))
                    .InsertAndAdvance(new CodeInstruction(OpCodes.Ldc_I4_8))
                    .RemoveInstruction();
                return matcher.Pos == 2 && matcher.Instructions().Select(i => i.opcode)
                    .SequenceEqual(new[] { OpCodes.Nop, OpCodes.Ldc_I4_8, OpCodes.Ret });
            }

            public static bool IterateTraverseMembers()
            {
                var source = new State();
                var target = new State();
                var targetView = Traverse.Create(target);
                Traverse.Create(source).Field("count").SetValue(7);

                var fields = new List<int>();
                Traverse.IterateFields(source, field => fields.Add(field.GetValue<int>()));
                Traverse.IterateFields(source, target, Traverse.CopyFields);
                if (targetView.Field("count").GetValue<int>() != 7)
                    return false;
                var namedFields = new List<string>();
                Traverse.IterateFields(source, target, (name, from, to) =>
                {
                    namedFields.Add(name);
                    to.SetValue(from.GetValue<int>() + 1);
                });
                if (!fields.SequenceEqual(new[] { 7 }) || !namedFields.SequenceEqual(new[] { "count" }) ||
                    targetView.Field("count").GetValue<int>() != 8)
                    return false;

                var properties = new List<int>();
                Traverse.IterateProperties(source, property => properties.Add(property.GetValue<int>()));
                Traverse.IterateProperties(source, target, (from, to) => to.SetValue(from.GetValue<int>() + 4));
                var namedProperties = new List<string>();
                Traverse.IterateProperties(source, target, (name, from, to) =>
                {
                    if (from.GetValue<int>() == 14 && to.GetValue<int>() == 18)
                        namedProperties.Add(name);
                });
                return properties.SequenceEqual(new[] { 14 }) && namedProperties.SequenceEqual(new[] { "Doubled" }) &&
                    targetView.Field("count").ToString() == "9";
            }

            public static bool SearchInstructions()
            {
                var matcher = new CodeMatcher(new[]
                {
                    new CodeInstruction(OpCodes.Ldc_I4_1), new CodeInstruction(OpCodes.Pop),
                    new CodeInstruction(OpCodes.Ldc_I4_1), new CodeInstruction(OpCodes.Pop),
                    new CodeInstruction(OpCodes.Ret)
                });
                var constant = new CodeMatch(OpCodes.Ldc_I4_1, name: "constant");
                var pop = new CodeMatch(OpCodes.Pop);
                matcher.SearchForward(i => i.opcode == OpCodes.Ret).MatchStartBackwards(constant, pop);
                if (matcher.Pos != 2 || !ReferenceEquals(matcher.NamedMatch("constant"), matcher.Instruction))
                    return false;
                matcher.End().MatchEndBackwards(constant, pop);
                if (matcher.Pos != 3)
                    return false;
                matcher.Advance(-2).SearchBackwards(i => i.opcode == OpCodes.Ldc_I4_1);
                return matcher.Pos == 0 &&
                    matcher.MatchEndForward(constant, pop).Pos == 1;
            }

            public static bool EditRanges()
            {
                var matcher = new CodeMatcher(new[]
                {
                    new CodeInstruction(OpCodes.Nop), new CodeInstruction(OpCodes.Ldc_I4_1),
                    new CodeInstruction(OpCodes.Pop), new CodeInstruction(OpCodes.Ret)
                }).Start().Advance();
                var range = matcher.InstructionsInRange(2, 1);
                if (!range.Select(i => i.opcode).SequenceEqual(new[] { OpCodes.Ldc_I4_1, OpCodes.Pop }) ||
                    ReferenceEquals(range[0], matcher.Instruction) ||
                    matcher.InstructionsWithOffsets(-1, 1).Count != 3 || matcher.Instructions(2).Count != 2)
                    return false;

                matcher.InsertAfter(new CodeInstruction(OpCodes.Ldc_I4_2));
                if (matcher.Pos != 1 || matcher.InstructionAt(1).opcode != OpCodes.Ldc_I4_2)
                    return false;
                matcher.InsertAfterAndAdvance((IEnumerable<CodeInstruction>)new[] { new CodeInstruction(OpCodes.Ldc_I4_3) });
                if (matcher.Pos != 2 || matcher.Instruction.opcode != OpCodes.Ldc_I4_3)
                    return false;
                matcher.RemoveInstructionsWithOffsets(-1, 1);
                return matcher.Instructions().Select(i => i.opcode)
                    .SequenceEqual(new[] { OpCodes.Nop, OpCodes.Pop, OpCodes.Ret });
            }

            public static bool ReportMatcherErrors(MethodBase original)
            {
                var matcher = new CodeMatcher(new[] { new CodeInstruction(OpCodes.Ret) }).Start();
                string report = null;
                int handlerCalls = 0;
                matcher.ThrowIfNotMatch("expected ret", new CodeMatch(OpCodes.Ret))
                    .ThrowIfNotMatchForward("expected ret ahead", new CodeMatch(OpCodes.Ret))
                    .ThrowIfNotMatchBack("expected ret behind", new CodeMatch(OpCodes.Ret))
                    .Do(m => handlerCalls += m.Pos);
                if (matcher.ReportFailure(original, message => report = message) || report != null)
                    return false;
                matcher.SearchForward(i => i.opcode == OpCodes.Nop);
                if (!matcher.ReportFailure(original, message => report = message) ||
                    report == null || !report.Contains(original.Name))
                    return false;

                CodeMatcher.ErrorHandler handler = (failedMatcher, message) =>
                {
                    handlerCalls++;
                    return ReferenceEquals(failedMatcher, matcher) && message.Contains("suppressed");
                };
                matcher.OnError(handler).ThrowIfInvalid("suppressed");
                matcher.Start().ThrowIfFalse("suppressed", m => m.Pos > 0);
                matcher.OnError(null);
                try
                {
                    matcher.ThrowIfNotMatch("unsuppressed", new CodeMatch(OpCodes.Nop));
                    return false;
                }
                catch (InvalidOperationException error)
                {
                    return handlerCalls == 2 && error.Message.Contains("unsuppressed");
                }
            }

            public static bool BuildBranchAndLocal(ILGenerator generator)
            {
                var matcher = new CodeMatcher(new[]
                {
                    new CodeInstruction(OpCodes.Nop), new CodeInstruction(OpCodes.Nop),
                    new CodeInstruction(OpCodes.Ret)
                }, generator).Start();
                matcher.DeclareLocal(typeof(int), out var local)
                    .SetJumpTo(OpCodes.Br, 2, out var exit)
                    .InsertBranchAfterAndAdvance(OpCodes.Br_S, 1)
                    .DefineLabel(out var unused);
                var code = matcher.Instructions();
                return local != null && local.LocalType == typeof(int) && local.LocalIndex == 0 &&
                    matcher.Pos == 1 && code[0].opcode == OpCodes.Br && Equals(code[0].operand, exit) &&
                    code[3].labels.Contains(exit) && code[1].opcode == OpCodes.Br_S &&
                    code[1].operand is Label next && next != exit && code[2].labels.Contains(next) &&
                    matcher.DistinctLabels(code).Count == 2 && !matcher.DistinctLabels(code).Contains(unused);
            }

            public static IEnumerable<KeyValuePair<OpCode, object>> ReadBody(MethodBase original) =>
                PatchProcessor.ReadMethodBody(original);

            public static IEnumerable<KeyValuePair<OpCode, object>> ReadBodyWithGenerator(
                MethodBase original, ILGenerator generator) => PatchProcessor.ReadMethodBody(original, generator);

            public static List<CodeInstruction> ReadCurrent(MethodBase original, int maxTranspilers) =>
                PatchProcessor.GetCurrentInstructions(original, maxTranspilers);

            public static bool HasOwner(string id) => Harmony.HasAnyPatches(id);

            public static Dictionary<string, Version> ReadOwners(out Version current) => Harmony.VersionInfo(out current);

            public static MethodBase FindOriginal(MethodInfo replacement) => Harmony.GetOriginalMethod(replacement);

            public static Harmony Install(MethodBase original, string id, string callback, string before, int priority)
            {
                var harmony = new Harmony(id);
                harmony.Patch(original, transpiler: new HarmonyMethod(
                    typeof(WorkshopAbiFixture).GetMethod(callback), priority: priority,
                    before: before == null ? null : new[] { before }));
                return harmony;
            }

            public static void Remove(Harmony harmony) => harmony.UnpatchAll(harmony.Id);

            public static IEnumerable<CodeInstruction> First(IEnumerable<CodeInstruction> instructions) =>
                new CodeMatcher(instructions).MatchStartForward(new CodeMatch(OpCodes.Ldc_I4_5))
                    .Set(OpCodes.Ldc_I4_8, null).InstructionEnumeration();

            public static IEnumerable<CodeInstruction> Second(IEnumerable<CodeInstruction> instructions)
            {
                var matcher = new CodeMatcher(instructions).MatchStartForward(new CodeMatch(OpCodes.Ldc_I4_8));
                if (matcher.IsValid)
                    matcher.Set(OpCodes.Ldc_I4, 13);
                return matcher.InstructionEnumeration();
            }
        }
        """;

    internal static void Run()
    {
        const string firstId = "workshop-abi-first";
        const string secondId = "workshop-abi-second";
        var shimPath = typeof(Harmony).Assembly.Location;
        var stockPath = Environment.GetEnvironmentVariable("PROSTO_TEST_STOCK_HARMONY");
        var references = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES"))
            .Split(Path.PathSeparator)
            .Where(file => !Path.GetFileNameWithoutExtension(file).Equals("0Harmony", StringComparison.OrdinalIgnoreCase))
            .Append(string.IsNullOrWhiteSpace(stockPath) ? shimPath : stockPath)
            .Select(file => MetadataReference.CreateFromFile(file));
        var compilation = CSharpCompilation.Create("WorkshopAbiModFixture",
            new[] { CSharpSyntaxTree.ParseText(ModSource) }, references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, optimizationLevel: OptimizationLevel.Release));
        using var image = new MemoryStream();
        var result = compilation.Emit(image);
        Check(result.Success, string.Join(Environment.NewLine, result.Diagnostics));
        using (var validationImage = new MemoryStream(image.ToArray()))
        using (var module = DseCecil.ModuleDefinition.ReadModule(validationImage))
            PortHarmonyHooks.ValidateImage(module);
        image.Position = 0;
        if (!string.IsNullOrWhiteSpace(stockPath))
            CheckStockBehavior(image, Path.GetFullPath(stockPath));
        var assembly = AssemblyLoadContext.Default.LoadFromStream(image);
        var fixture = assembly.GetType("WorkshopAbiFixture", throwOnError: true);
        Check(Bind<Func<int>>("StaticBinding")() == 8, "Static delegate merges attributes and keeps parameter zero");
        Check(Bind<Func<int>>("ClosedBinding")() == 5, "Closed delegate binds the supplied receiver");
        Check(Bind<Func<int>>("OpenBinding")() == 7, "Open delegate excludes the receiver from overload lookup");
        Check(Bind<Func<int>>("ExplicitBinding")() == 2, "Explicit empty signature selects the parameterless overload");

        var mod = new LoadedMod(assembly, "workshop-abi-fixture");
        var original = typeof(TranspilerDispatchTarget).GetMethod(nameof(TranspilerDispatchTarget.Value));
        var readBody = Bind<Func<MethodBase, IEnumerable<KeyValuePair<OpCode, object>>>>("ReadBody");
        var readBodyWithGenerator =
            Bind<Func<MethodBase, ILGenerator, IEnumerable<KeyValuePair<OpCode, object>>>>("ReadBodyWithGenerator");
        var readCurrent = Bind<Func<MethodBase, int, List<CodeInstruction>>>("ReadCurrent");
        var hasOwner = Bind<Func<string, bool>>("HasOwner");
        var readOwners = Bind<ReadOwners>("ReadOwners");
        var findOriginal = Bind<Func<MethodInfo, MethodBase>>("FindOriginal");
        var install = Bind<Func<MethodBase, string, string, string, int, Harmony>>("Install");
        var remove = Bind<Action<Harmony>>("Remove");
        var generator = new DynamicMethod("InspectWorkshopIl", typeof(void), Type.EmptyTypes).GetILGenerator();
        PortHarmonyHooks.Register(mod);
        try
        {
            var matcherGenerator = new DynamicMethod("WorkshopMatcherGenerator", typeof(void), Type.EmptyTypes).GetILGenerator();
            CheckPureHelpers(fixture, matcherGenerator);
            Check(PortIlInspectionShim.GetDeclaredLocals(matcherGenerator).Length == 1,
                "CodeMatcher adds its local to the port IL generator state");
            CheckStaticFieldRef();

            var body = readBody(original).ToArray();
            Check(body.Select(pair => pair.Key).SequenceEqual(new[] { OpCodes.Ldc_I4_5, OpCodes.Ret }),
                "ReadMethodBody exposes the original instruction pairs");
            Check(readBodyWithGenerator(original, generator).SequenceEqual(body),
                "ReadMethodBody accepts a caller-supplied ILGenerator");
            Check(!hasOwner(firstId) && !hasOwner(secondId), "Owners are absent before registration");

            var second = install(original, secondId, "Second", null, Priority.First);
            var first = install(original, firstId, "First", secondId, Priority.Last);
            Check(hasOwner(firstId) && hasOwner(secondId), "Both active patch owners are visible independently");
            var versions = readOwners(out var currentVersion);
            Check(currentVersion == typeof(Harmony).Assembly.GetName().Version &&
                versions.TryGetValue(firstId, out var firstVersion) && firstVersion == currentVersion &&
                versions.TryGetValue(secondId, out var secondVersion) && secondVersion == currentVersion,
                "VersionInfo reports each active owner and the shim assembly version");
            Check(findOriginal(typeof(object).GetMethod(nameof(object.ToString))) == null,
                "GetOriginalMethod returns null for a method without a replacement mapping");
            Check(readCurrent(original, 0).Any(i => i.LoadsConstant(5L)), "A zero transpiler limit returns the original body");
            Check(readCurrent(original, 1).Any(i => i.LoadsConstant(8L)), "A one-transpiler limit follows the explicit before order");
            Check(readCurrent(original, int.MaxValue).Any(i => i.LoadsConstant(13L)),
                "The complete body runs the ordered transpilers");
            Check(readBody(original).SequenceEqual(body), "ReadMethodBody preserves original IL while transpilers are active");

            remove(first);
            Check(!hasOwner(firstId) && hasOwner(secondId), "Removing one owner leaves the other active");
            Check(!readOwners(out _).ContainsKey(firstId), "VersionInfo drops the removed owner");
            remove(second);
            Check(!hasOwner(secondId), "Removing the last owner clears its patch state");
        }
        finally
        {
            PortHarmonyHooks.Remove(mod);
        }

        Console.WriteLine("Harmony workshop ABI fixtures passed.");

        T Bind<T>(string name) where T : Delegate => fixture.GetMethod(name).CreateDelegate<T>();
    }

    private delegate Dictionary<string, Version> ReadOwners(out Version current);

    private sealed class StaticFieldState
    {
        private static int count;

        [PortFieldRefAccessor(nameof(count))]
        public static ref int CountReference() => ref count;

        public static int Count => count;
    }

    private static void CheckStaticFieldRef()
    {
        ref int direct = ref AccessTools.StaticFieldRefAccess<StaticFieldState, int>("count");
        direct = 21;
        Check(StaticFieldState.Count == 21, "StaticFieldRefAccess returns a writable reference to a prewoven field");

        var field = typeof(StaticFieldState).GetField("count", BindingFlags.Static | BindingFlags.NonPublic);
        var accessor = AccessTools.StaticFieldRefAccess<int>(field);
        accessor() = 34;
        Check(direct == 34 && StaticFieldState.Count == 34,
            "The FieldInfo overload returns a delegate that writes to the same field");
    }

    private static void CheckPureHelpers(Type fixture, ILGenerator generator)
    {
        Check(fixture.GetMethod("LookUp").CreateDelegate<Func<bool>>()(),
            "AccessTools.Method resolves a private Type:Name method with arguments");
        Check(fixture.GetMethod("TraverseMembers").CreateDelegate<Func<bool>>()(),
            "Traverse reads, writes, checks and invokes private members");
        Check(fixture.GetMethod("IterateTraverseMembers").CreateDelegate<Func<bool>>()(),
            "Traverse iterates fields and properties, passes member names and copies private state");
        Check(fixture.GetMethod("RewriteInstructions").CreateDelegate<Func<bool>>()(),
            "CodeMatcher inserts, advances and removes relative to the matched instruction");
        Check(fixture.GetMethod("SearchInstructions").CreateDelegate<Func<bool>>()(),
            "CodeMatcher preserves forward and backward sequence positions and captures named matches");
        Check(fixture.GetMethod("EditRanges").CreateDelegate<Func<bool>>()(),
            "CodeMatcher reads inclusive copy ranges and edits instructions after the current position");
        var reportErrors = fixture.GetMethod("ReportMatcherErrors").CreateDelegate<Func<MethodBase, bool>>();
        Check(reportErrors(typeof(TranspilerDispatchTarget).GetMethod(nameof(TranspilerDispatchTarget.Value))),
            "CodeMatcher reports unmatched instructions and respects registered error handlers");
        var buildBranch = fixture.GetMethod("BuildBranchAndLocal").CreateDelegate<Func<ILGenerator, bool>>();
        Check(buildBranch(generator), "CodeMatcher declares a local and places distinct labels on branch destinations");
    }

    private static void CheckStockBehavior(MemoryStream image, string stockPath)
    {
        var context = new AssemblyLoadContext("WorkshopAbiStock");
        using (context.EnterContextualReflection())
        {
            var stock = context.LoadFromAssemblyPath(stockPath);
            Check(stock != typeof(Harmony).Assembly, "The isolated context loads stock Harmony");
            var fixture = context.LoadFromStream(image).GetType("WorkshopAbiFixture", throwOnError: true);
            image.Position = 0;
            var matcherGenerator = new DynamicMethod("StockMatcherGenerator", typeof(void), Type.EmptyTypes).GetILGenerator();
            CheckPureHelpers(fixture, matcherGenerator);

            var linear = typeof(TranspilerDispatchTarget).GetMethod("Value__PortOrig_512",
                BindingFlags.Static | BindingFlags.NonPublic);
            var readBodyWithGenerator = fixture.GetMethod("ReadBodyWithGenerator")
                .CreateDelegate<Func<MethodBase, ILGenerator, IEnumerable<KeyValuePair<OpCode, object>>>>();
            var generator = new DynamicMethod("InspectStockHarmonyIl", typeof(void), Type.EmptyTypes).GetILGenerator();
            var body = readBodyWithGenerator(linear, generator).ToArray();
            Check(body.Select(pair => pair.Key).SequenceEqual(new[] { OpCodes.Ldc_I4_5, OpCodes.Ret }),
                "Stock ReadMethodBody returns the linear method's instruction pairs");
            Console.WriteLine("Stock Harmony workshop helper behavior passed.");
        }
    }

    private static void Check(bool condition, string description)
    {
        if (!condition) throw new InvalidOperationException(description);
    }
}
