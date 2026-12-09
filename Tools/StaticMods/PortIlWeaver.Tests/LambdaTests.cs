using System.Reflection;
using System.Runtime.Loader;
using System.Text.RegularExpressions;
using HarmonyLib;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using ProbablyStolen.Port.Mods;

internal static class LambdaTests
{
    private const string TargetAssembly = "Febucci.TextAnimator.Runtime";
    private const string Owner = "lambda-fixture";
    private const BindingFlags InstanceMethods = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

    private const string TargetSource = """
        using System;

        namespace ProbablyStolen.Port.Fixtures
        {
            public static class LambdaRuntimeReference
            {
                public static Type Hooks() => typeof(Mods.StaticModHooks);
            }
        }

        public static class LambdaFixture
        {
            public static Func<int, int> DoWork() => value => value * 2;
            public static Func<string, int> DoWork(string unused) => value => value.Length;
            public static Func<int, int> Capture(int offset) => value => value + offset;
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
        var targetPath = Path.Combine(directory, TargetAssembly + ".dll");
        using (var targetImage = File.Create(targetPath))
            Compile(TargetAssembly, TargetSource, references, targetImage);
        PortIlWeaver.WeaveAssembly(targetPath, [Path.GetDirectoryName(typeof(StaticModHooks).Assembly.Location)], startSlot: 11000);

        using var wovenImage = File.OpenRead(targetPath);
        var target = AssemblyLoadContext.Default.LoadFromStream(wovenImage).GetType("LambdaFixture", throwOnError: true);
        var noncapturing = (Func<int, int>)target.GetMethod("DoWork", Type.EmptyTypes).Invoke(null, null);
        var otherOverload = (Func<string, int>)target.GetMethod("DoWork", [typeof(string)]).Invoke(null, ["unused"]);
        var captured = (Func<int, int>)target.GetMethod("Capture").Invoke(null, [10]);
        var original = noncapturing.Method;
        var nested = original.DeclaringType;
        Check(nested.Name == "<>c" && Regex.IsMatch(original.Name, @"^<DoWork>b__\d+_0$") &&
              original.Name != "<DoWork>b__999_0" &&
              nested.GetMethods(InstanceMethods).Count(method => Regex.IsMatch(method.Name, @"^<DoWork>b__\d+_0$")) == 2,
            "Roslyn emitted two differently numbered DoWork lambda bodies in the same closure type.");
        Check(captured.Method.DeclaringType.Name.StartsWith("<>c__DisplayClass", StringComparison.Ordinal),
            "Roslyn emitted the captured lambda in a display class.");
        Check(original.IsDefined(typeof(StaticHookTargetAttribute)) && captured.Method.IsDefined(typeof(StaticHookTargetAttribute)),
            "The weaver marked both compiler-generated lambda bodies.");

        var modSource = $$"""
            using HarmonyLib;

            [HarmonyPatch("{{nested.FullName}}", "<DoWork>b__999_0")]
            [HarmonyPatch(new[] { typeof(int) })]
            public static class ShiftedLambdaPatch
            {
                [HarmonyPrefix] public static void Before(ref int __0) => __0 += 3;
                [HarmonyPostfix] public static void After(ref int __result) => __result += 1;
            }

            [HarmonyPatch("{{captured.Method.DeclaringType.FullName}}", "{{captured.Method.Name}}")]
            public static class ExactLambdaPatch
            {
                [HarmonyPostfix] public static void After(ref int __result) => __result *= 2;
            }

            public static class LambdaMod
            {
                public static void Apply() => new Harmony("{{Owner}}").PatchAll(typeof(LambdaMod).Assembly);
                public static void Unpatch() => new Harmony("{{Owner}}").UnpatchAll("{{Owner}}");
            }
            """;
        using var modImage = new MemoryStream();
        Compile("LambdaModFixture", modSource, references, modImage);
        modImage.Position = 0;
        var modAssembly = AssemblyLoadContext.Default.LoadFromStream(modImage);
        var mod = new LoadedMod(modAssembly, Owner);
        var entry = modAssembly.GetType("LambdaMod", throwOnError: true);
        var apply = entry.GetMethod("Apply").CreateDelegate<Action>();
        var unpatch = entry.GetMethod("Unpatch").CreateDelegate<Action>();

        Check(noncapturing(4) == 8 && otherOverload("four") == 4 && captured(4) == 14,
            "The lambda delegates initially execute their original bodies.");
        PortHarmonyHooks.Register(mod);
        try
        {
            apply();
            Check(noncapturing(4) == 15 && otherOverload("four") == 4 && captured(4) == 28,
                "The shifted target runs both callbacks on the requested signature and the exact target runs its postfix.");
            unpatch();
            Check(noncapturing(4) == 8 && otherOverload("four") == 4 && captured(4) == 14,
                "Unpatching the class-based hooks restores the original lambda results.");
        }
        finally
        {
            PortHarmonyHooks.Remove(mod);
        }

        Console.WriteLine("Compiler-generated lambda hook fixtures passed.");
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
