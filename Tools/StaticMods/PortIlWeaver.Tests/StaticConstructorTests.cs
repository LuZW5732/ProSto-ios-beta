using System.Reflection;
using System.Runtime.Loader;
using dnlib.DotNet;
using dnlib.DotNet.Emit;
using HarmonyLib;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using ProbablyStolen.Port.Mods;

internal static class StaticConstructorTests
{
    private const int FirstSlot = 10000;
    private const int InitializerCount = 5;

    private const string Targets = """
        using System;
        using System.Collections.Generic;

        namespace ProbablyStolen.Port.Fixtures
        {
            public static class RuntimeReference
            {
                public static Type Hooks() => typeof(Mods.StaticModHooks);
            }
        }

        public static class UnpatchedInitializer
        {
            public static readonly int Value;
            static UnpatchedInitializer() => Value = 37;
        }

        public static class PatchedInitializer
        {
            public static readonly List<int> Values = new List<int>();

            static PatchedInitializer()
            {
                try
                {
                    try { throw new ArgumentException("caught by original"); }
                    catch (ArgumentException) { Values.Add(2); }
                }
                finally { Values.Add(3); }
            }
        }

        public static class SkippedInitializer
        {
            public static readonly int Value;
            static SkippedInitializer() => Value = 11;
        }

        public static class FailingInitializer
        {
            static FailingInitializer() => throw new InvalidOperationException("original initializer error");
        }

        public static class PrefixFailureInitializer
        {
            public static readonly int Value;
            static PrefixFailureInitializer() => Value = 23;
        }
        """;

    private const string ModSource = """
        using System;
        using System.Collections.Generic;
        using System.Reflection;
        using HarmonyLib;

        public static class InitializationMod
        {
            public static int SkippedState;
            public static bool SkippedRunOriginal;
            public static MethodBase SkippedOriginal;
            public static Exception FinalizerError;
            public static Exception PrefixError;
            public static bool PrefixFailurePostfixRan;
            public static bool TranspilerRan;

            public static void Apply() => new Harmony("static-constructor-fixture").PatchAll(typeof(InitializationMod).Assembly);

            public static void ApplyTranspiler(MethodBase target) =>
                new Harmony("static-constructor-transpiler").Patch(target,
                    transpiler: new HarmonyMethod(typeof(InitializationMod).GetMethod(nameof(Rewrite))));

            public static IEnumerable<CodeInstruction> Rewrite(IEnumerable<CodeInstruction> instructions)
            {
                TranspilerRan = true;
                return instructions;
            }
        }

        [HarmonyPatch(typeof(PatchedInitializer), MethodType.StaticConstructor)]
        public static class AppendPatch
        {
            [HarmonyPostfix]
            public static void Append() => PatchedInitializer.Values.Add(5);
        }

        [HarmonyPatch(typeof(SkippedInitializer), MethodType.StaticConstructor)]
        public static class SkipPatch
        {
            [HarmonyPrefix]
            public static bool Skip(out int __state)
            {
                __state = 19;
                return false;
            }

            [HarmonyPostfix]
            public static void Observe(int __state, bool __runOriginal, MethodBase __originalMethod)
            {
                InitializationMod.SkippedState = __state;
                InitializationMod.SkippedRunOriginal = __runOriginal;
                InitializationMod.SkippedOriginal = __originalMethod;
            }
        }

        [HarmonyPatch(typeof(FailingInitializer), MethodType.StaticConstructor)]
        public static class SuppressPatch
        {
            [HarmonyFinalizer]
            public static Exception Suppress(Exception __exception)
            {
                InitializationMod.FinalizerError = __exception;
                return null;
            }
        }

        [HarmonyPatch(typeof(PrefixFailureInitializer), MethodType.StaticConstructor)]
        public static class PrefixFailurePatch
        {
            [HarmonyPrefix]
            public static void Fail() => throw new InvalidOperationException("prefix error");

            [HarmonyPostfix]
            public static void Observe() => InitializationMod.PrefixFailurePostfixRan = true;

            [HarmonyFinalizer]
            public static Exception Suppress(Exception __exception)
            {
                InitializationMod.PrefixError = __exception;
                return null;
            }
        }
        """;

    internal static void Run(string directory)
    {
        var references = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES"))
            .Split(Path.PathSeparator)
            .Append(typeof(Harmony).Assembly.Location)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Select(file => MetadataReference.CreateFromFile(file))
            .ToArray();
        var targetPath = Path.Combine(directory, "Assembly-CSharp.dll");
        using (var targetImage = File.Create(targetPath))
            Compile("Assembly-CSharp", Targets, references, targetImage);

        var targetReference = MetadataReference.CreateFromImage(File.ReadAllBytes(targetPath));
        using var modImage = new MemoryStream();
        Compile("StaticConstructorModFixture", ModSource, references.Append(targetReference), modImage);

        string[] searchDirectories = [Path.GetDirectoryName(typeof(StaticModHooks).Assembly.Location)];
        var report = PortIlWeaver.WeaveAssembly(targetPath, searchDirectories, startSlot: FirstSlot);
        Check(report.WovenMethods == InitializerCount && report.NextSlot == FirstSlot + InitializerCount,
            "Each fixture initializer occupies one slot.");
        Check(PortIlWeaver.WeaveAssembly(targetPath, searchDirectories, startSlot: FirstSlot).WovenMethods == 0,
            "Reweaving leaves marked static constructors in place.");
        CheckInitializerIl(targetPath);

        using var wovenImage = File.OpenRead(targetPath);
        var targets = AssemblyLoadContext.Default.LoadFromStream(wovenImage);
        modImage.Position = 0;
        var modAssembly = AssemblyLoadContext.Default.LoadFromStream(modImage);
        var mod = new LoadedMod(modAssembly, "static-constructor-fixture");
        var fixture = modAssembly.GetType("InitializationMod", throwOnError: true);
        PortHarmonyHooks.Register(mod);
        try
        {
            fixture.GetMethod("Apply").CreateDelegate<Action>()();

            var unpatched = targets.GetType("UnpatchedInitializer", throwOnError: true);
            var applyTranspiler = fixture.GetMethod("ApplyTranspiler").CreateDelegate<Action<MethodBase>>();
            try
            {
                applyTranspiler(unpatched.TypeInitializer);
                throw new InvalidOperationException("Expected a static constructor transpiler to be rejected.");
            }
            catch (NotSupportedException rejection) when (rejection.Message == "Transpilers on static constructors are not supported.")
            {
                Check(!(bool)fixture.GetField("TranspilerRan").GetValue(null),
                    "The runtime rejects a static constructor transpiler before invoking its callback.");
            }

            Check((int)unpatched.GetField("Value").GetValue(null) == 37,
                "A static readonly field initializes through the unpatched fast path.");

            var patched = targets.GetType("PatchedInitializer", throwOnError: true);
            var values = (List<int>)patched.GetField("Values").GetValue(null);
            Check(values.SequenceEqual(new[] { 2, 3, 5 }),
                "The original nested catch and finally run before the postfix updates the initialized list.");

            var skipped = targets.GetType("SkippedInitializer", throwOnError: true);
            Check((int)skipped.GetField("Value").GetValue(null) == 0,
                "A false prefix skips the original static field assignment.");
            Check((int)fixture.GetField("SkippedState").GetValue(null) == 19 &&
                  !(bool)fixture.GetField("SkippedRunOriginal").GetValue(null) &&
                  Equals(fixture.GetField("SkippedOriginal").GetValue(null), skipped.TypeInitializer),
                "The postfix receives the prefix state, run-original flag, and original static constructor.");

            var failing = targets.GetType("FailingInitializer", throwOnError: true);
            System.Runtime.CompilerServices.RuntimeHelpers.RunClassConstructor(failing.TypeHandle);
            Check(fixture.GetField("FinalizerError").GetValue(null) is InvalidOperationException error &&
                  error.Message == "original initializer error",
                "A finalizer receives and suppresses the original exception from a throw-only initializer.");

            var prefixFailure = targets.GetType("PrefixFailureInitializer", throwOnError: true);
            Check((int)prefixFailure.GetField("Value").GetValue(null) == 0 &&
                  !(bool)fixture.GetField("PrefixFailurePostfixRan").GetValue(null) &&
                  fixture.GetField("PrefixError").GetValue(null) is InvalidOperationException prefixError &&
                  prefixError.Message == "prefix error",
                "A finalizer can suppress a prefix exception after the original and postfix were skipped.");
        }
        finally
        {
            PortHarmonyHooks.Remove(mod);
        }

        Console.WriteLine("Static constructor hook fixtures passed.");
    }

    private static void CheckInitializerIl(string path)
    {
        using var module = ModuleDefMD.Load(path);
        var type = module.GetTypes().Single(candidate => candidate.Name == "PatchedInitializer");
        var initializer = type.Methods.Single(method => method.IsStaticConstructor);
        Check(!type.Methods.Any(method => method.Name.String.StartsWith(".cctor__Port", StringComparison.Ordinal)),
            "A static constructor has no generated sibling body or invoker.");
        var marker = initializer.CustomAttributes.Find(typeof(StaticHookTargetAttribute).FullName);
        Check(marker != null && (int)marker.ConstructorArguments.Single().Value is >= FirstSlot and < FirstSlot + InitializerCount,
            "The static constructor itself carries its hook slot.");
        Check(initializer.Body.Instructions.Any(instruction => instruction.OpCode.Code == Code.Stsfld &&
                  instruction.Operand is IField field && field.Name == "Values"),
            "The static readonly field assignment remains in the declaring static constructor.");
        Check(initializer.Body.ExceptionHandlers.Count == 3 &&
              initializer.Body.ExceptionHandlers.Any(handler => handler.IsFinally) &&
              initializer.Body.ExceptionHandlers.Any(handler => handler.CatchType?.FullName == "System.ArgumentException") &&
              initializer.Body.ExceptionHandlers.Last().CatchType?.FullName == "System.Exception",
            "The outer exception handler follows both original exception handlers.");
    }

    private static void Compile(string name, string source, IEnumerable<MetadataReference> references, Stream output)
    {
        var compilation = CSharpCompilation.Create(name, [CSharpSyntaxTree.ParseText(source)], references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, optimizationLevel: OptimizationLevel.Release));
        var result = compilation.Emit(output);
        Check(result.Success, string.Join(Environment.NewLine, result.Diagnostics));
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
