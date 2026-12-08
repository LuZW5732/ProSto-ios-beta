using System.Linq.Expressions;
using System.Reflection;
using System.Runtime.Loader;
using HarmonyLib;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

internal static class HarmonyHelpersTests
{
    private const string ModSource = """
        using System;
        using System.Collections.Generic;
        using System.Linq.Expressions;
        using System.Reflection;
        using HarmonyLib;

        public static class HarmonyHelperMod
        {
            public static void Apply(Harmony harmony) => harmony.PatchAll();
            public static void Remove(Harmony harmony) => harmony.UnpatchSelf();

            public static int Helpers()
            {
                var first = SymbolExtensions.GetMethodInfo(() => GC.KeepAlive(null));
                var second = SymbolExtensions.GetMethodInfo<List<int>>(list => list.Clear());
                var third = SymbolExtensions.GetMethodInfo<string, int>(value => value.IndexOf('x'));
                var fourth = SymbolExtensions.GetMethodInfo((LambdaExpression)(Expression<Action>)(() => GC.KeepAlive(null)));
                var description = first.FullDescription() + typeof(string).FullDescription();
                var parameters = first.GetParameters().Types();
                var values = new Dictionary<string, object> { ["key"] = 42 };
                var typed = values.GetTypedValue<int>("key");
                var safe = values.GetValueSafe("key");
                var sequence = new[] { 1 }.AddToArray(2).AddRangeToArray(new[] { 3 }).AddItem(4);
                var joined = sequence.Join(delimiter: "|").ToLiteral();
                int sum = 0;
                sequence.Do(value => sum += value);
                sequence.DoIf(value => value % 2 == 0, value => sum += value);
                FileLog.ResetBuffer = true;
                FileLog.logPath = null;
                FileLog.Log(joined);
                FileLog.LogBuffered(description);
                FileLog.LogBuffered(new List<string> { second.Name, third.Name, fourth.Name });
                FileLog.FlushBuffer();
                FileLog.Reset();
                FileLog.Debug(parameters[0].Name);
                var patches = new Patches(null, null, null, null, null, null);
                return patches.ILManipulators.Count + patches.InnerPrefixes.Count + patches.InnerPostfixes.Count
                    + sum + typed + (int)safe;
            }
        }
        """;

    internal static void Run()
    {
        int assertions = 0;
        void Check(bool condition, string description)
        {
            if (!condition) throw new InvalidOperationException(description);
            assertions++;
        }

        var staticMethod = typeof(HarmonyHelpersTests).GetMethod(nameof(ThrowIfInvoked), BindingFlags.NonPublic | BindingFlags.Static);
        Check(SymbolExtensions.GetMethodInfo(() => ThrowIfInvoked(0)) == staticMethod, "Method lookup inspects a static call without invoking it");
        Check(SymbolExtensions.GetMethodInfo<List<int>>(list => list.Clear()).Name == nameof(List<int>.Clear), "Action parameter method lookup");
        Check(SymbolExtensions.GetMethodInfo<string, object>(value => value.IndexOf('x')).ReturnType == typeof(int), "Method lookup unwraps a boxed result");
        Expression<Func<int>> expression = () => Math.Abs(-1);
        Check(SymbolExtensions.GetMethodInfo((LambdaExpression)expression).GetParameters().Types().SequenceEqual(new[] { typeof(int) }),
            "Lambda method lookup and parameter type inspection");
        Check(new[] { 1, 2 }.Join() == "1, 2", "Default join converter and delimiter");
        Check(new[] { 1, 2 }.Join(value => value == 1 ? "" : "two", "|") == "two", "Harmony join skips separator before first nonempty text");
        Check(typeof(Dictionary<string, int>).FullDescription() == "System.Collections.Generic.Dictionary`2<System.String, System.Int32>",
            "Generic full description preserves namespace and arity");
        Check(((Type)null).FullDescription() == "null" && ((MethodBase)null).FullDescription() == "null", "Null descriptions");
        Check(staticMethod.FullDescription() == "static System.Void HarmonyHelpersTests::ThrowIfInvoked(System.Int32 value)",
            "Method description records modifier, return type, declaring type and named parameter");
        Check(typeof(object).GetConstructor(Type.EmptyTypes).FullDescription() == "System.Void System.Object::.ctor()", "Constructor description");
        Check(typeof(IDisposable).GetMethod(nameof(IDisposable.Dispose)).FullDescription().StartsWith("abstract virtual System.Void "),
            "Abstract virtual method description");
        var values = new Dictionary<string, object> { ["number"] = 42, ["null"] = null };
        Check((int)values.GetValueSafe("number") == 42 && values.GetValueSafe("missing") == null, "Dictionary safe retrieval");
        Check(values.GetTypedValue<int>("number") == 42 && values.GetTypedValue<int>("missing") == 0 &&
            values.GetTypedValue<string>("number") == null && values.GetTypedValue<int>("null") == 0, "Dictionary typed retrieval and default");
        Check("\0\a\b\f\n\r\t\v'\"\\\u007f\uffff\U0001f600".ToLiteral("'") == """'\0\a\b\f\n\r\t\v\'\"\\\u007f\uffff\ud83d\ude00'""",
            "Literal escaping for controls, quotes, backslash and Unicode code units");
        Check("test".ToLiteral() == "\"test\"", "Default literal quote");

        var seen = new List<int>();
        var source = new List<int> { 1, 2 };
        var appended = source.AddItem(4);
        source.Add(3);
        appended.Do(seen.Add);
        Check(seen.SequenceEqual(new[] { 1, 2, 3, 4 }), "AddItem is deferred and Do preserves order");
        seen.Clear();
        appended.DoIf(value => value % 2 == 0, seen.Add);
        ((IEnumerable<int>)null).Do(seen.Add);
        Check(seen.SequenceEqual(new[] { 2, 4 }), "DoIf filters and Do handles a null sequence");
        Check(((IEnumerable<int>)null).AddItem(5).SequenceEqual(new[] { 5 }), "AddItem treats a null sequence as empty");
        var array = new[] { 1 };
        var withItem = array.AddToArray(2);
        var withRange = array.AddRangeToArray(new[] { 2, 3 });
        Check(!ReferenceEquals(array, withItem) && withItem.SequenceEqual(new[] { 1, 2 }), "AddToArray makes a new array");
        Check(!ReferenceEquals(array, withRange) && withRange.SequenceEqual(new[] { 1, 2, 3 }) && array.SequenceEqual(new[] { 1 }),
            "AddRangeToArray makes a new array without mutating its receiver");
        Check(!ReferenceEquals(array, array.AddRangeToArray(Array.Empty<int>())) &&
            ((int[])null).AddRangeToArray(array).SequenceEqual(array), "AddRangeToArray handles empty ranges and null receivers");

        var patches = new Patches(null, null, null, null, null, null);
        foreach (var fieldName in new[] { nameof(Patches.ILManipulators), nameof(Patches.InnerPrefixes), nameof(Patches.InnerPostfixes) })
        {
            var field = typeof(Patches).GetField(fieldName);
            Check(field.IsInitOnly && field.GetValue(patches) is IList<Patch> { IsReadOnly: true, Count: 0 },
                $"{fieldName} is a readonly field holding an empty readonly collection");
        }

        var references = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES"))
            .Split(Path.PathSeparator)
            .Append(typeof(Harmony).Assembly.Location)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Select(file => MetadataReference.CreateFromFile(file));
        var compilation = CSharpCompilation.Create("HarmonyHelperMod", new[] { CSharpSyntaxTree.ParseText(ModSource) },
            references, new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, optimizationLevel: OptimizationLevel.Release));
        using var image = new MemoryStream();
        var emit = compilation.Emit(image);
        Check(emit.Success, string.Join(Environment.NewLine, emit.Diagnostics));
        using (var validationImage = new MemoryStream(image.ToArray()))
        using (var module = DseCecil.ModuleDefinition.ReadModule(validationImage))
            Check(PortHarmonyHooks.ValidateImage(module), "Metadata accepts an external mod using the helper APIs and patch fields");

        image.Position = 0;
        var assembly = AssemblyLoadContext.Default.LoadFromStream(image);
        var run = assembly.GetType("HarmonyHelperMod", throwOnError: true).GetMethod("Helpers").CreateDelegate<Func<int>>();
        var previousPath = FileLog.logPath;
        var previousResetBuffer = FileLog.ResetBuffer;
        try
        {
            Check(run() == 100, "The external fixture executes all helpers and completes its FileLog calls");
        }
        finally
        {
            FileLog.logPath = previousPath;
            FileLog.ResetBuffer = previousResetBuffer;
        }
        Console.WriteLine($"Harmony helper ABI passed {assertions} assertions");
    }

    private static void ThrowIfInvoked(int value) => throw new InvalidOperationException(value.ToString());
}
