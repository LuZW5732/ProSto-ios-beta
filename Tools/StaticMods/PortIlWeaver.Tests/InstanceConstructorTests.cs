using System.Reflection;
using System.Runtime.Loader;
using dnlib.DotNet;
using dnlib.DotNet.Emit;
using HarmonyLib;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using ProbablyStolen.Port.Mods;

internal static class InstanceConstructorTests
{
    private const string Targets = """
        using System;
        using System.Reflection;
        using System.Runtime.CompilerServices;
        using HarmonyLib;

        namespace ProbablyStolen.Port.Fixtures
        {
            public static class InstanceRuntimeReference
            {
                public static Type Hooks() => typeof(Mods.StaticModHooks);
            }
        }

        public class BaseTarget
        {
            public readonly int BaseValue;
            public BaseTarget(int value) => BaseValue = value;
        }

        public sealed class ConstructorTarget : BaseTarget
        {
            public readonly int Value;
            public readonly int OuterValue;

            public ConstructorTarget(int value) : base(value + 1)
            {
                Value = value;
                if (value == 99) throw new InvalidOperationException("constructor failure");
            }

            public ConstructorTarget() : this(4) => OuterValue = Value + 10;
        }

        public sealed class BranchedConstructorTarget : BaseTarget
        {
            public BranchedConstructorTarget(bool flag) : base(flag ? 1 : 2) {}
        }

        public sealed class RefConstructorTarget
        {
            public readonly int OriginalInput;
            public RefConstructorTarget(ref int value)
            {
                OriginalInput = value;
                value *= 2;
            }
        }

        [ModRestricted]
        public static class AotCaller
        {
            [MethodImpl(MethodImplOptions.NoInlining)]
            public static void Install(Harmony harmony, MethodBase target, MethodInfo postfix) =>
                harmony.Patch(target, postfix: new HarmonyMethod(postfix));

            [MethodImpl(MethodImplOptions.NoInlining)]
            public static void Remove(Harmony harmony) => harmony.UnpatchSelf();

            [MethodImpl(MethodImplOptions.NoInlining)]
            public static void ApplyConstructors(Assembly modAssembly) =>
                new Harmony("instance-constructor-fixture").PatchAll(modAssembly);

            public static object ConstructByRef(ref int value) => new RefConstructorTarget(ref value);
        }

        public sealed class ModRestrictedAttribute : Attribute {}

        public static class CallerTarget
        {
            public static int Compute() => 7;
        }
        """;

    private const string ModSource = """
        using System;
        using HarmonyLib;

        public static class ConstructorMod
        {
            public static ConstructorTarget Instance;
            public static int Argument;
            public static bool RanOriginal;
            public static int Calls;
            public static Exception Failure;
            public static int RefPostfixInput;

            public static Harmony CreateHarmony() => new Harmony("constructor-aot-caller");
            public static void Increase(ref int __result) => __result += 5;
        }

        [HarmonyPatch(typeof(RefConstructorTarget), MethodType.Constructor,
            new[] { typeof(int) }, new[] { ArgumentType.Ref })]
        public static class RefConstructorPatch
        {
            [HarmonyPrefix]
            public static void Before(ref int value) => value += 3;

            [HarmonyPostfix]
            public static void After(ref int value)
            {
                ConstructorMod.RefPostfixInput = value;
                value += 5;
            }
        }

        [HarmonyPatch(typeof(ConstructorTarget), MethodType.Constructor, new[] { typeof(int) })]
        public static class ConstructorPatch
        {
            [HarmonyPrefix]
            public static bool Before(ref int value)
            {
                if (value < 0) return false;
                value += 3;
                return true;
            }

            [HarmonyPostfix]
            public static void After(ConstructorTarget __instance, object[] __args, bool __runOriginal)
            {
                ConstructorMod.Instance = __instance;
                ConstructorMod.Argument = (int)__args[0];
                ConstructorMod.RanOriginal = __runOriginal;
                ConstructorMod.Calls++;
            }

            [HarmonyFinalizer]
            public static Exception Suppress(Exception __exception)
            {
                ConstructorMod.Failure = __exception;
                return null;
            }
        }
        """;

    internal static void Run(string scratchDirectory)
    {
        var directory = Directory.CreateDirectory(Path.Combine(scratchDirectory, "instance-constructors")).FullName;
        var references = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES"))
            .Split(Path.PathSeparator)
            .Append(typeof(Harmony).Assembly.Location)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Select(file => MetadataReference.CreateFromFile(file))
            .ToArray();
        var targetImage = Compile("Assembly-CSharp", Targets, references);
        var modImage = Compile("InstanceConstructorModFixture", ModSource,
            references.Append(MetadataReference.CreateFromImage(targetImage)));
        var path = Path.Combine(directory, "Assembly-CSharp.dll");
        File.WriteAllBytes(path, targetImage);
        string[] search = [Path.GetDirectoryName(typeof(StaticModHooks).Assembly.Location)];
        PortIlWeaver.WeaveAssembly(path, search, startSlot: 11000);

        var context = new AssemblyLoadContext("Instance constructor fixtures", isCollectible: true);
        try
        {
            using var woven = File.OpenRead(path);
            var targets = context.LoadFromStream(woven);
            var modAssembly = context.LoadFromStream(new MemoryStream(modImage));
            var mod = new LoadedMod(modAssembly, "instance-constructor-fixture");
            var fixture = modAssembly.GetType("ConstructorMod", throwOnError: true);
            PortHarmonyHooks.Register(mod);
            try
            {
                CheckCallerFallback(targets, fixture);
                CheckConstructors(path, targets, fixture);
            }
            finally
            {
                PortHarmonyHooks.Remove(mod);
            }
        }
        finally
        {
            context.Unload();
        }

        Console.WriteLine("Instance constructor and AOT caller fixtures passed.");
    }

    private static void CheckCallerFallback(Assembly targets, Type fixture)
    {
        var caller = targets.GetType("AotCaller", throwOnError: true);
        Check(caller.Assembly != typeof(Harmony).Assembly && caller.Assembly != fixture.Assembly,
            "The unscoped caller is distinct from Harmony and the external mod.");
        var harmony = fixture.GetMethod("CreateHarmony").CreateDelegate<Func<Harmony>>()();
        var target = targets.GetType("CallerTarget", throwOnError: true).GetMethod("Compute");
        var call = target.CreateDelegate<Func<int>>();
        var install = caller.GetMethod("Install").CreateDelegate<Action<Harmony, MethodBase, MethodInfo>>();
        var remove = caller.GetMethod("Remove").CreateDelegate<Action<Harmony>>();

        Check(call() == 7, "The caller target starts unpatched.");
        install(harmony, target, fixture.GetMethod("Increase"));
        Check(call() == 12 && Harmony.GetPatchInfo(target).Owners.Contains(harmony.Id),
            "An unscoped AOT caller resolves the external mod from the callback assembly hint.");
        remove(harmony);
        Check(call() == 7, "The unscoped AOT caller resolves the unique registered owner without a callback hint.");
    }

    private static void CheckConstructors(string path, Assembly targets, Type fixture)
    {
        using var module = ModuleDefMD.Load(path);
        var definition = module.GetTypes().Single(type => type.Name == "ConstructorTarget");
        Check(definition.Methods.Any(method => method.IsInstanceConstructor &&
                method.Body.Instructions.Any(instruction => instruction.OpCode.Code == Code.Stfld &&
                    instruction.Operand is IField field && field.Name == "Value")),
            "The readonly field write remains in an instance constructor.");

        var type = targets.GetType("ConstructorTarget", throwOnError: true);
        var constructor = type.GetConstructor([typeof(int)]);
        var marker = constructor.GetCustomAttribute<StaticHookTargetAttribute>();
        Check(marker != null && !StaticModHooks.IsSlotActive(marker.SlotId),
            "The unhooked constructor has an inactive slot.");
        var unhooked = constructor.Invoke([4]);
        Check(Read("Value", unhooked) == 4 && Read("BaseValue", unhooked) == 5,
            "The unhooked constructor writes its readonly field and runs the base constructor.");

        CheckBranchedInitializer(module, targets);
        var caller = targets.GetType("AotCaller", throwOnError: true);
        caller.GetMethod("ApplyConstructors").CreateDelegate<Action<Assembly>>()(fixture.Assembly);
        CheckRefConstructor(caller, fixture);
        var patched = constructor.Invoke([4]);
        Check(Read("Value", patched) == 7, "The original constructor sees the prefix argument mutation.");
        Check(ReferenceEquals(Observed("Instance"), patched) && (int)Observed("Argument") == 7 &&
              (bool)Observed("RanOriginal"), "The postfix sees the constructed instance and effective arguments.");

        Check(Read("BaseValue", patched) == 5, "The base initializer runs before the derived prefix changes the argument.");

        var skipped = constructor.Invoke([-4]);
        Check(Read("Value", skipped) == 0 && Read("BaseValue", skipped) == -3 &&
              ReferenceEquals(Observed("Instance"), skipped) && (int)Observed("Argument") == -4 &&
              !(bool)Observed("RanOriginal"), "A false prefix preserves the base initializer and skips the remaining body.");

        var chained = type.GetConstructor(Type.EmptyTypes).Invoke(null);
        Check(Read("Value", chained) == 7 && Read("OuterValue", chained) == 17 &&
              ReferenceEquals(Observed("Instance"), chained) && (int)Observed("Calls") == 3,
            "The this initializer runs the hooked overload once on the same instance before the outer body.");

        var recovered = constructor.Invoke([96]);
        Check(Read("Value", recovered) == 99 && (int)Observed("Calls") == 3 &&
              Observed("Failure") is InvalidOperationException { Message: "constructor failure" },
            "A finalizer suppresses the original constructor exception after its readonly write.");

        int Read(string name, object instance) => (int)type.GetField(name).GetValue(instance);
        object Observed(string name) => fixture.GetField(name).GetValue(null);
    }

    private static void CheckBranchedInitializer(ModuleDefMD module, Assembly targets)
    {
        const string typeName = "BranchedConstructorTarget";
        var constructor = module.GetTypes().Single(type => type.Name == typeName)
            .Methods.Single(method => method.IsInstanceConstructor);
        var initializer = constructor.Body.Instructions.TakeWhile(instruction =>
            instruction.OpCode.Code != Code.Call || instruction.Operand is not IMethod
                { Name.String: ".ctor", DeclaringType.Name.String: "BaseTarget" }).ToArray();
        Check(initializer.Length < constructor.Body.Instructions.Count &&
              initializer.Any(instruction => instruction.OpCode.FlowControl == FlowControl.Cond_Branch),
            "The fixture has a conditional branch before the base constructor call.");
        Check(!constructor.CustomAttributes.IsDefined(typeof(StaticHookTargetAttribute).FullName),
            "The weaver skips a constructor with a branched base initializer.");

        var runtimeConstructor = targets.GetType(typeName, throwOnError: true).GetConstructor([typeof(bool)]);
        var baseValue = runtimeConstructor.DeclaringType.GetField("BaseValue");
        Check((int)baseValue.GetValue(runtimeConstructor.Invoke([true])) == 1 &&
              (int)baseValue.GetValue(runtimeConstructor.Invoke([false])) == 2,
            "Both branches still pass their original values to the base constructor.");
    }

    private delegate object ConstructByRef(ref int value);

    private static void CheckRefConstructor(Type caller, Type fixture)
    {
        var construct = caller.GetMethod("ConstructByRef").CreateDelegate<ConstructByRef>();
        int value = 4;
        var instance = construct(ref value);
        Check((int)instance.GetType().GetField("OriginalInput").GetValue(instance) == 7 &&
              (int)fixture.GetField("RefPostfixInput").GetValue(null) == 14 && value == 19,
            "The ref argument flows from prefix through the original and postfix back to the caller.");
    }

    private static byte[] Compile(string name, string source, IEnumerable<MetadataReference> references)
    {
        using var image = new MemoryStream();
        var result = CSharpCompilation.Create(name, [CSharpSyntaxTree.ParseText(source)], references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, optimizationLevel: OptimizationLevel.Release))
            .Emit(image);
        Check(result.Success, string.Join(Environment.NewLine, result.Diagnostics));
        return image.ToArray();
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
