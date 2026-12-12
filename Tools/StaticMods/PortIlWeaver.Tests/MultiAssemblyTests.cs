using System.Reflection;
using System.Runtime.Loader;
using dnlib.DotNet;
using dnlib.DotNet.Emit;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

internal static class MultiAssemblyTests
{
    private const string RuntimeName = "PortModRuntime";
    private const string RuntimeNamespace = "ProbablyStolen.Port.Mods.";
    private const string FixtureSource = """
        public static class ExternalTarget
        {
            public static int Compute() => 7;
            public static T Generic<T>(T value) => value;
            [ModRestricted] public static void Restricted() {}
        }

        public sealed class ModRestrictedAttribute : System.Attribute {}
        """;

    public static void Run(string scratchDirectory)
    {
        var targetDirectory = Directory.CreateDirectory(Path.Combine(scratchDirectory, "external-targets")).FullName;
        var runtimeDirectory = Directory.CreateDirectory(Path.Combine(scratchDirectory, "external-runtime")).FullName;
        var references = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES"))
            .Split(Path.PathSeparator)
            .Where(path => Path.GetDirectoryName(path) == Path.GetDirectoryName(typeof(object).Assembly.Location))
            .Select(path => MetadataReference.CreateFromFile(path))
            .ToArray();
        var runtimeSource = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "StaticModHooks.cs"));
        var runtimePath = Compile(runtimeDirectory, RuntimeName, runtimeSource, references);
        var tmpPath = Compile(targetDirectory, "Unity.TextMeshPro", FixtureSource, references);
        var uiPath = Compile(targetDirectory, "UnityEngine.UI", FixtureSource, references);
        var otherPath = Compile(targetDirectory, "Other.Library", FixtureSource, references);

        foreach (var path in new[] { tmpPath, uiPath })
        {
            using var module = ModuleDefMD.Load(path);
            Check(!module.GetAssemblyRefs().Any(reference => reference.Name == RuntimeName),
                "External fixture starts without a runtime assembly reference.");
        }

        string[] searchDirectories = [runtimeDirectory];
        const int firstSlot = 11;
        var tmpReport = PortIlWeaver.WeaveAssembly(tmpPath, searchDirectories, startSlot: firstSlot);
        var uiReport = PortIlWeaver.WeaveAssembly(uiPath, searchDirectories, startSlot: tmpReport.NextSlot);
        const int slotsPerFixture = 2;
        Check(tmpReport.WovenMethods == slotsPerFixture && tmpReport.NextSlot == firstSlot + slotsPerFixture,
            "The TMP fixture allocates both slots from the supplied starting point.");
        Check(uiReport.WovenMethods == slotsPerFixture && uiReport.NextSlot == tmpReport.NextSlot + slotsPerFixture,
            "The UI fixture allocates both slots after TMP.");
        var repeated = PortIlWeaver.WeaveAssembly(tmpPath, searchDirectories, startSlot: firstSlot);
        Check(repeated.WovenMethods == 0 && repeated.NextSlot == tmpReport.NextSlot,
            "Reweaving TMP preserves its existing slot range.");

        CheckRuntimeReferences(tmpPath);
        CheckRuntimeReferences(uiPath);

        var context = new AssemblyLoadContext("Multi-assembly hook fixtures", isCollectible: true);
        try
        {
            var runtime = Load(context, runtimePath);
            var tmpType = Load(context, tmpPath).GetType("ExternalTarget", throwOnError: true);
            var uiType = Load(context, uiPath).GetType("ExternalTarget", throwOnError: true);
            var otherType = Load(context, otherPath).GetType("ExternalTarget", throwOnError: true);
            var tmp = tmpType.GetMethod("Compute");
            var ui = uiType.GetMethod("Compute");
            var targetAttribute = runtime.GetType(RuntimeNamespace + "StaticHookTargetAttribute", throwOnError: true);
            var slotField = targetAttribute.GetField("SlotId");
            Check((int)slotField.GetValue(tmp.GetCustomAttribute(targetAttribute)) == firstSlot &&
                (int)slotField.GetValue(ui.GetCustomAttribute(targetAttribute)) == tmpReport.NextSlot,
                "The loaded wrappers carry distinct slots from the shared runtime.");

            var validate = typeof(PortHarmonyHooks).GetMethod("ValidateTarget", BindingFlags.NonPublic | BindingFlags.Static);
            validate.Invoke(null, [tmp, null]);
            validate.Invoke(null, [ui, null]);
            RejectTarget(validate, otherType.GetMethod("Compute"));
            RejectTarget(validate, uiType.GetMethod("Restricted"));
            RejectTarget(validate, uiType.GetMethod("Generic"));

            var hooks = runtime.GetType(RuntimeNamespace + "StaticModHooks", throwOnError: true);
            var callbackType = runtime.GetType(RuntimeNamespace + "HookCallback", throwOnError: true);
            var register = hooks.GetMethod("Register", [typeof(string), typeof(MethodBase), callbackType, callbackType, callbackType]);
            var isActive = hooks.GetMethod("IsSlotActive");
            var addOne = Callback(nameof(AddOne));
            var addTen = Callback(nameof(AddTen));

            Check(Result(tmp) == 7 && Result(ui) == 7, "Both wrappers initially execute their original implementations.");
            using (Subscribe("tmp", tmp, addOne))
            {
                Check(Active(firstSlot) && !Active(tmpReport.NextSlot) && Result(tmp) == 8 && Result(ui) == 7,
                    "Registering TMP activates only its slot and callback.");
                using (Subscribe("ui", ui, addTen))
                {
                    Check(Active(firstSlot) && Active(tmpReport.NextSlot) && Result(tmp) == 8 && Result(ui) == 17,
                        "TMP and UI execute independent callbacks with both slots active.");
                }
                Check(Active(firstSlot) && !Active(tmpReport.NextSlot) && Result(tmp) == 8 && Result(ui) == 7,
                    "Disposing UI leaves the TMP subscription active.");
            }
            Check(!Active(firstSlot) && !Active(tmpReport.NextSlot) && Result(tmp) == 7 && Result(ui) == 7,
                "Disposing both subscriptions restores the original implementations.");

            object Callback(string name) => Activator.CreateInstance(callbackType,
                [typeof(MultiAssemblyTests).GetMethod(name, BindingFlags.NonPublic | BindingFlags.Static), 400, null, null, null]);
            IDisposable Subscribe(string owner, MethodInfo target, object callback) =>
                (IDisposable)register.Invoke(null, [owner, target, null, callback, null]);
            bool Active(int slot) => (bool)isActive.Invoke(null, [slot]);
        }
        finally
        {
            context.Unload();
        }
        Console.WriteLine("Multi-assembly hook fixtures passed.");
    }

    private static string Compile(string directory, string name, string source, IEnumerable<MetadataReference> references)
    {
        var compilation = CSharpCompilation.Create(name, [CSharpSyntaxTree.ParseText(source)], references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        var path = Path.Combine(directory, name + ".dll");
        var result = compilation.Emit(path);
        Check(result.Success, string.Join(Environment.NewLine, result.Diagnostics));
        return path;
    }

    private static Assembly Load(AssemblyLoadContext context, string path)
    {
        using var stream = File.OpenRead(path);
        return context.LoadFromStream(stream);
    }

    private static void CheckRuntimeReferences(string path)
    {
        using var module = ModuleDefMD.Load(path);
        var method = module.GetTypes().Single(type => type.Name == "ExternalTarget").FindMethod("Compute");
        var attribute = method.CustomAttributes.Single(item => item.TypeFullName == RuntimeNamespace + "StaticHookTargetAttribute");
        Check(attribute.AttributeType.DefinitionAssembly?.Name == RuntimeName, "The hook attribute references the leaf DLL.");
        var hookCalls = method.Body.Instructions.Where(instruction => instruction.OpCode.Code == Code.Call)
            .Select(instruction => instruction.Operand).OfType<IMethod>()
            .Where(member => member.DeclaringType.FullName == RuntimeNamespace + "StaticModHooks").ToArray();
        Check(hookCalls.Any(member => member.Name == "IsSlotActive") &&
            hookCalls.All(member => member.DeclaringType.DefinitionAssembly?.Name == RuntimeName),
            "The wrapper calls the hook runtime through the leaf DLL.");
        Check(!module.GetAssemblyRefs().Any(reference => reference.Name == "0Harmony" || reference.Name == "Assembly-CSharp"),
            "Woven fixtures do not depend on the test harness or game assembly.");
    }

    private static void RejectTarget(MethodInfo validate, MethodBase target)
    {
        try
        {
            validate.Invoke(null, [target, null]);
        }
        catch (TargetInvocationException error) when (error.InnerException is NotSupportedException)
        {
            return;
        }
        throw new InvalidOperationException($"ValidateTarget accepted {target.DeclaringType.Assembly.GetName().Name}.{target.Name}.");
    }

    private static int Result(MethodInfo method) => (int)method.Invoke(null, null);
    private static void AddOne(ref int __result) => __result++;
    private static void AddTen(ref int __result) => __result += 10;

    private static void Check(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }
}
