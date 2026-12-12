using System.Reflection;
using System.Runtime.Loader;
using System.Text;
using dnlib.DotNet;
using dnlib.DotNet.Emit;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Text;
using ProbablyStolen.Port.Mods;

const string hookAttribute = "ProbablyStolen.Port.Mods.StaticHookTargetAttribute";
using var scratch = new ScratchDirectory();

if (args.Length == 0)
{
    RunFixture(scratch.Path);
    MultiAssemblyTests.Run(scratch.Path);
    TierBTests.Run();
    TranspilerTests.Run();
    HarmonyHelpersTests.Run();
    HarmonyWorkshopAbiTests.Run();
    IlInspectionTests.RunRewrite();
    StaticConstructorTests.Run(scratch.Path);
    InstanceConstructorTests.Run(scratch.Path);
    LambdaTests.Run(scratch.Path);
}
else if (args.Length >= 3 && args[0] == "--real")
{
    CheckRealAssembly(scratch.Path, args[1], args[2], args[3..]);
}
else
{
    throw new ArgumentException("Usage: PortIlWeaver.Tests [--real <Assembly-CSharp.dll> <workshop-root> [managed-reference-dir ...]]");
}

void RunFixture(string directory)
{
    string path = Path.Combine(directory, "WovenFixture.dll");
    const string source = """
        using System;
        using System.Reflection;
        using HarmonyLib;
        using ProbablyStolen.Port.Mods;

        [AttributeUsage(AttributeTargets.Class | AttributeTargets.Method | AttributeTargets.Field)]
        public sealed class ModRestrictedAttribute : Attribute {}

        public struct Counter
        {
            public int Total;
            public void Bump(ref int value)
            {
                Total += ++value;
            }
        }

        public static class GenericHolder<T>
        {
            public static T First<TSecond>(T value, TSecond ignored) => value;
        }

        public sealed class OperandHolder
        {
            public static int Offset = 7;
            public int Value;

            public OperandHolder(int value) => Value = value;
        }

        [ModRestricted]
        public class RestrictedType
        {
            public void Method() {}
        }

        public class WovenFixture
        {
            private int stored = 11;
            public int Value
            {
                get => stored;
                set => stored = value;
            }
            public ref int Reference() => ref stored;
            public static T Identity<T>(T value) => value;
            [ModRestricted] public void Restricted() {}

            [StaticHookTarget]
            public static int HandWrapped(int value) =>
                StaticModHooks.Invoke<int>(MethodBase.GetCurrentMethod(), null, new object[] { value }, a => (int)a[0] + 1);

            public static int Compute(int value) => value * 2;
            public static int Transform(int value) => Apply(value, 17);
            public static int Apply(int value, int offset) => value + offset;
            public static int Multiply(int value, int offset) => value * offset;
            public int ReadField() => stored;
            public static int ReadModifiedField(WovenFixture instance) => instance.Value + 40;
            public static int ReadGeneric() => GenericHolder<int>.First<string>(15, "ignored");
            public static int Switch(int value) => value switch
            {
                0 => 47,
                1 => 13,
                2 => 71,
                3 => 26,
                4 => 53,
                _ => 7
            };
            public static int Branch(bool skip)
            {
                var result = 3;
                if (!skip) result = 11;
                return result;
            }
            public static int TryCatch(bool fail)
            {
                try
                {
                    if (fail) throw new InvalidOperationException("caught");
                    return 23;
                }
                catch (InvalidOperationException)
                {
                    return 31;
                }
            }
            public static string Text(string value) => "original " + value;
            public void Change(int value) => stored += value;
            public int Throwing(ref int value, out int other, bool fail)
            {
                value += 3;
                other = 19;
                if (fail) throw new InvalidOperationException("original");
                return value;
            }

            public static void Run()
            {
                var target = new WovenFixture();
                var compute = Method(nameof(Compute));
                var slot = compute.GetCustomAttribute<StaticHookTargetAttribute>().SlotId;
                Check(slot >= 0 && !StaticModHooks.IsSlotActive(slot), "inactive slot");
                Check(Compute(4) == 8, "unpatched static value return");
                using (StaticModHooks.Register("fixture", compute, Callback(nameof(BeforeCompute)), Callback(nameof(AfterCompute))))
                {
                    Check(StaticModHooks.IsSlotActive(slot), "active slot");
                    Check(Compute(4) == 17, "changed arg, state and postfix result");
                    Check(Compute(-1) == 0, "skip original with default result");
                }
                Check(!StaticModHooks.IsSlotActive(slot) && Compute(4) == 8, "unregister");
                using (StaticModHooks.Register("first", compute, postfix: Callback(nameof(AddOne))))
                using (StaticModHooks.Register("second", compute, postfix: Callback(nameof(AddOne))))
                {
                    Check(Compute(4) == 10, "both owners run");
                    StaticModHooks.RemoveOwner("first");
                    Check(StaticModHooks.IsSlotActive(slot) && Compute(4) == 9, "remaining owner keeps slot active");
                    StaticModHooks.RemoveOwner("second");
                    Check(!StaticModHooks.IsSlotActive(slot) && Compute(4) == 8, "last owner clears slot");
                }
                Check(Text("text") == "original text", "unhooked reference return");
                using (StaticModHooks.Register("fixture", Method(nameof(Text)), postfix: Callback(nameof(ReplaceText))))
                    Check(Text("text") == "patched text", "postfix replaces reference return");
                Throws<ArgumentException>(() => StaticModHooks.Register("fixture", Method(nameof(Change)),
                    postfix: Callback(nameof(AddOne))));
                using (StaticModHooks.Register("fixture", Method(nameof(Change)), prefix: Callback(nameof(BeforeChange))))
                    target.Change(2);
                Check(target.Value == 16, "void instance hook");
                using (StaticModHooks.Register("fixture", Method("get_Value"), postfix: Callback(nameof(AddOne))))
                    Check(target.Value == 17, "property getter");
                Check(target.Value == 16, "unhooked property getter");
                using (StaticModHooks.Register("fixture", Method("set_Value"), prefix: Callback(nameof(AddTwo))))
                    target.Value = 5;
                Check(target.Value == 7, "property setter sees prefix argument writeback");

                var throwing = Method(nameof(Throwing));
                int value = 2;
                int other;
                using (StaticModHooks.Register("fixture", throwing, prefix: Callback(nameof(BeforeThrowing)),
                    postfix: Callback(nameof(AfterThrowing)), finalizer: Callback(nameof(Suppress))))
                {
                    Check(target.Throwing(ref value, out other, false) == 26, "successful ref/out call");
                    Check(value == 6 && other == 20, "successful ref/out writeback");
                    value = 2;
                    Check(target.Throwing(ref value, out other, true) == 81, "finalizer suppression");
                    Check(value == 6 && other == 19, "exception-path ref/out writeback");
                }
                using (StaticModHooks.Register("fixture", throwing, finalizer: Callback(nameof(Replace))))
                {
                    value = 2;
                    other = 0;
                    Throws<ApplicationException>(() => target.Throwing(ref value, out other, true));
                    Check(value == 5 && other == 19, "replacement exception ref/out writeback");
                }

                var counter = new Counter();
                value = 2;
                counter.Bump(ref value);
                Check(counter.Total == 3 && value == 3, "struct receiver and ref mutation");
                using (StaticModHooks.Register("fixture", typeof(Counter).GetMethod(nameof(Counter.Bump)),
                    prefix: Callback(nameof(AddTwo)), postfix: Callback(nameof(AfterBump))))
                    counter.Bump(ref value);
                Check(counter.Total == 9 && value == 6, "hooked struct writes boxed receiver and ref argument back");
                Check(Identity("hello") == "hello", "generic original");
                Check(!Method(nameof(Identity)).IsDefined(typeof(StaticHookTargetAttribute)), "open generic excluded");
                Check(!Method(nameof(Reference)).IsDefined(typeof(StaticHookTargetAttribute)), "ref return excluded");
                target.Reference() = 21;
                Check(target.Value == 21, "unmodified ref return aliases original field");
                Check(!Method(nameof(Restricted)).IsDefined(typeof(StaticHookTargetAttribute)), "restricted method excluded");
                Check(!typeof(RestrictedType).GetMethod("Method").IsDefined(typeof(StaticHookTargetAttribute)), "restricted type excluded");
                Check(typeof(WovenFixture).GetConstructor(Type.EmptyTypes).IsDefined(typeof(StaticHookTargetAttribute)),
                    "eligible implicit instance constructor is woven");
                Check(!typeof(RestrictedType).GetConstructor(Type.EmptyTypes).IsDefined(typeof(StaticHookTargetAttribute)),
                    "restricted type constructor excluded");
                using (StaticModHooks.Register("fixture", Method(nameof(HandWrapped)), postfix: Callback(nameof(AddOne))))
                    Check(HandWrapped(4) == 6, "hand wrapper executes callback exactly once");

                var field = AccessTools.FieldRefAccess<WovenFixture, int>("stored");
                ref int managedReference = ref field(target);
                Check(managedReference == 21, "FieldRef read");
                managedReference = 30;
                Check(target.Value == 30 && target.Reference() == 30, "FieldRef writes underlying field");
                Throws<MissingFieldException>(() => AccessTools.FieldRefAccess<WovenFixture, int>("missing"));
            }

            private static MethodInfo Method(string name) => typeof(WovenFixture).GetMethod(name);
            private static HookCallback Callback(string name) => new HookCallback(
                typeof(WovenFixture).GetMethod(name, BindingFlags.Static | BindingFlags.NonPublic));

            private static bool BeforeCompute(ref int value, out int __state, MethodBase __originalMethod)
            {
                Check(__originalMethod.Equals(Method(nameof(Compute))), "original method identity");
                __state = value;
                if (value < 0) return false;
                value += 2;
                return true;
            }

            private static void AfterCompute(ref int __result, int __state, bool __runOriginal)
            {
                if (__runOriginal) __result += __state + 1;
            }

            private static void BeforeChange(WovenFixture __instance, ref int value)
            {
                Check(__instance.Value == 11, "original instance");
                value += 3;
            }

            private static void AddOne(ref int __result) => __result++;
            private static void ReplaceText(string value, ref string __result) => __result = "patched " + value;
            private static void AddTwo(ref int value) => value += 2;
            private static void AfterBump(Counter __instance) =>
                Check(__instance.Total == 9, "struct postfix observes original mutation on boxed receiver");
            private static void BeforeThrowing(ref int value) => value++;
            private static void AfterThrowing(ref int __result, int value, ref int other)
            {
                other++;
                __result += value + other - 6;
            }

            private static Exception Suppress(Exception __exception, ref int __result, int value, int other)
            {
                if (__exception == null) return null;
                Check(__exception is InvalidOperationException && value == 6 && other == 19, "finalizer receives original exception and args");
                __result = 81;
                return null;
            }

            private static Exception Replace(Exception __exception) => new ApplicationException("replacement", __exception);

            private static void Check(bool condition, string label)
            {
                if (!condition) throw new Exception("Fixture failed: " + label);
            }

            private static void Throws<T>(Action action) where T : Exception
            {
                try { action(); }
                catch (T) { return; }
                throw new Exception("Expected " + typeof(T).Name);
            }
        }
        """;

    var references = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES"))
        .Split(Path.PathSeparator)
        .Append(typeof(StaticModHooks).Assembly.Location)
        .Distinct(StringComparer.OrdinalIgnoreCase)
        .Select(file => MetadataReference.CreateFromFile(file));
    var syntax = CSharpSyntaxTree.ParseText(SourceText.From(source, Encoding.UTF8), path: "WovenFixture.cs");
    var compilation = CSharpCompilation.Create("WovenFixture", new[] { syntax },
        references, new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, optimizationLevel: OptimizationLevel.Release));
    var pdbPath = Path.ChangeExtension(path, ".pdb");
    using (var dll = File.Create(path))
    using (var pdb = File.Create(pdbPath))
    {
        var output = compilation.Emit(dll, pdbStream: pdb, options: new Microsoft.CodeAnalysis.Emit.EmitOptions(
            debugInformationFormat: Microsoft.CodeAnalysis.Emit.DebugInformationFormat.PortablePdb, pdbFilePath: pdbPath));
        Check(output.Success, string.Join(Environment.NewLine, output.Diagnostics));
    }

    string[] search = { Path.GetDirectoryName(typeof(StaticModHooks).Assembly.Location) };
    var report = PortIlWeaver.WeaveAssembly(path, search);
    Check(report.WovenMethods > 0, "fixture contains woven methods");
    Check(report.FieldRefAccessors > 0, "fixture contains writable field accessors");
    CheckPortableSymbols(pdbPath);
    var secondReport = PortIlWeaver.WeaveAssembly(path, search);
    Check(secondReport.WovenMethods == 0 && secondReport.FieldRefAccessors == 0, "second weave is idempotent");

    HarmonyLib.AccessTools.FieldRefResolver = StaticModHooks.ResolveFieldRefAccessor;
    try
    {
        using var stream = File.OpenRead(path);
        var assembly = AssemblyLoadContext.Default.LoadFromStream(stream);
        var fixture = assembly.GetType("WovenFixture", throwOnError: true);
        var run = fixture.GetMethod("Run");
        run.CreateDelegate<Action>()();
        var compute = fixture.GetMethod("Compute");
        var call = compute.CreateDelegate<Func<int, int>>();
        var slot = compute.GetCustomAttribute<StaticHookTargetAttribute>().SlotId;
        var callback = fixture.GetMethod("AddOne", BindingFlags.NonPublic | BindingFlags.Static);
        using var subscription = StaticModHooks.Register("delete", compute, postfix: new HookCallback(callback));
        Check(StaticModHooks.IsSlotActive(slot) && call(4) == 9, "register before remove-by-method");
        StaticModHooks.Remove("delete", compute, callback);
        Check(!StaticModHooks.IsSlotActive(slot) && call(4) == 8, "remove-by-method clears last owner");
        using var stageSubscription = StaticModHooks.Register("delete-stage", compute, postfix: new HookCallback(callback));
        StaticModHooks.Remove("delete-stage", compute, StaticModHooks.Stage.Postfix);
        Check(!StaticModHooks.IsSlotActive(slot) && call(4) == 8, "remove-by-stage clears last owner");
        byte[] wovenImage = File.ReadAllBytes(path);
        TranspilerTests.RunWoven(fixture, wovenImage);
        IlInspectionTests.RunWoven(fixture, wovenImage);
    }
    finally
    {
        HarmonyLib.AccessTools.FieldRefResolver = null;
    }
    Console.WriteLine($"Woven fixture passed ({report.WovenMethods} methods and {report.FieldRefAccessors} field accessors).");
}

static void Check(bool condition, string label)
{
    if (!condition) throw new InvalidOperationException(label);
}

void CheckRealAssembly(string directory, string input, string workshop, string[] references)
{
    input = Path.GetFullPath(input);
    references = references.Prepend(Path.GetDirectoryName(input)).Select(Path.GetFullPath).Distinct().ToArray();
    string path = Path.Combine(directory, Path.GetFileName(input));
    File.Copy(input, path);
    var inputPdb = Path.ChangeExtension(input, ".pdb");
    var outputPdb = Path.ChangeExtension(path, ".pdb");
    bool hasSymbols = File.Exists(inputPdb);
    if (hasSymbols)
        File.Copy(inputPdb, outputPdb);
    var report = PortIlWeaver.WeaveAssembly(path, references);
    if (hasSymbols)
        CheckPortableSymbols(outputPdb);
    using var game = ModuleDefMD.Load(path);
    var types = game.GetTypes().ToDictionary(type => type.FullName);
    var missing = new List<string>();

    void CheckTargets(string label, IEnumerable<RequestedTarget> targets, int expectedCount)
    {
        var requests = targets.DistinctBy(target => target.ToString()).ToArray();
        if (requests.Length != expectedCount)
            missing.Add($"{label}: resolved {requests.Length} metadata requests, expected {expectedCount}");
        foreach (var target in requests)
        {
            if (!types.TryGetValue(target.Type, out var type))
            {
                missing.Add(label + ": missing type " + target.Type);
                continue;
            }

            var candidates = type.Methods.Where(method => method.Name == target.Method &&
                (target.Parameters == null || method.MethodSig.Params.Select(p => p.FullName).SequenceEqual(target.Parameters)));
            if (!candidates.Any(method => method.CustomAttributes.Any(attribute => attribute.TypeFullName == hookAttribute)))
                missing.Add(label + ": no registered entry at " + target);
        }
        Console.WriteLine($"{label}: checked {requests.Length} requested targets.");
    }

    string Mod(string id, string file) => Path.Combine(workshop, id, file + ".dll");
    var storage = Mod("3838870006", "StorageBayPages");
    var faction = Mod("3834796100", "ShowClientFaction");
    CheckTargets("DemandHighlight", new[]
    {
        new RequestedTarget("GameItemElement", "Validate"),
        new RequestedTarget("GameItemElement", "RotCW"),
        new RequestedTarget("GameItemElement", "RotCCW"),
        new RequestedTarget("PixelWindow", "Show"),
        new RequestedTarget("PixelWindow", "Hide"),
        new RequestedTarget("GameItem", "RemoveParent")
    }, 6);
    CheckTargets("ExchangePreview", new[] { new RequestedTarget("ExchangeUIManager", "OpenPanel") }, 1);
    CheckTargets("IntegratedChip", ReadManualTargets(Mod("3838216859", "Pen_mod_IntegratedChip"),
        method => method.DeclaringType.FullName == "PenIntegChip.Patches" && method.Name == "Apply"), 6);
    CheckTargets("pipette", ReadManualTargets(Mod("3829409725", "Pen_mod_pipette"),
        method => method.DeclaringType.FullName == "PenPipette.Patches/<>c" && method.Name.String.StartsWith("<Apply>")), 17);
    CheckTargets("QoL Tweaks", ReadManualTargets(Mod("3829957165", "Pen_mod_QoL_Tweaks"),
        method => (method.DeclaringType.FullName, method.Name.String) is
            ("PenLabelerAssist.Patches", "ApplyCore" or "ApplyConfigResetPatches" or "EnsureDropdownPatch") or
            ("PenLabelerAssist.LoadGuard", "Install")), 75);
    CheckTargets("StorageBayPages", ReadAttributeTargets(storage), 1);
    CheckFieldRef(storage, "ItemMouseDragHandler", "lastItem", "GameItem");
    CheckFieldRef(faction, "NegociationUIManager", "frame", "NegotiationTabletFrame");
    if (types.ContainsKey("PortHarmonyHooks"))
        ValidateWorkshopImages(path, references, storage, faction);
    else
        Console.WriteLine("ValidateImage requires an interpreter game assembly. This assembly does not contain PortHarmonyHooks.");

    Check(missing.Count == 0, string.Join(Environment.NewLine, missing));
    Check(report.WovenMethods > 0 && report.FieldRefAccessors > 0, "real game weave emits hooks and field accessors");
    Console.WriteLine($"Game image coverage passed ({report.WovenMethods} woven methods and {report.FieldRefAccessors} field accessors).");

    void CheckFieldRef(string modPath, string owner, string field, string valueType)
    {
        using var mod = ModuleDefMD.Load(modPath);
        var shim = typeof(HarmonyLib.AccessTools).Assembly.GetName();
        var expectedIdentity = $"{shim.Name}, Version={shim.Version}, Culture=neutral, PublicKeyToken=null";
        Check(mod.GetAssemblyRefs().Any(reference => reference.FullName == expectedIdentity),
            "Workshop mod Harmony identity: " + modPath);

        string definition = "HarmonyLib.AccessTools/FieldRef`2<!!0,!!1> HarmonyLib.AccessTools::FieldRefAccess<!!0,!!1>(System.String)";
        string closedCall = $"HarmonyLib.AccessTools/FieldRef`2<{owner},{valueType}> HarmonyLib.AccessTools::FieldRefAccess<{owner},{valueType}>(System.String)";
        string invoke = $"{valueType}& HarmonyLib.AccessTools/FieldRef`2<{owner},{valueType}>::Invoke({owner})";
        Check(mod.GetMemberRefs().Any(reference => reference.FullName == definition), "FieldRef generic definition: " + modPath);
        var instructions = mod.GetTypes().SelectMany(type => type.Methods).Where(method => method.HasBody)
            .Select(method => method.Body.Instructions).ToArray();
        Check(instructions.Any(list => list.Zip(list.Skip(1)).Any(pair =>
            pair.First.OpCode.Code == Code.Ldstr && Equals(pair.First.Operand, field) &&
            pair.Second.Operand is IMethod method && method.FullName == closedCall)), "FieldRef closed generic method: " + modPath);
        Check(instructions.SelectMany(list => list).Any(instruction => instruction.Operand is IMethod method &&
            method.FullName == invoke), "FieldRef byref invoke: " + modPath);

        var type = types[owner];
        Check(type.Methods.Any(method => method.HasBody && method.ReturnType.IsByRef &&
            method.Body.Instructions.Any(instruction => instruction.OpCode.Code == Code.Ldflda &&
                instruction.Operand is IField member && member.DeclaringType.FullName == owner &&
                member.Name == field && member.FieldSig.Type.FullName == valueType)),
            $"Game has a writable field address accessor for {owner}.{field}");
        Console.WriteLine($"{Path.GetFileName(modPath)}: checked FieldRef generic ABI and {owner}.{field} address accessor.");
    }
}

static void CheckPortableSymbols(string pdbPath)
{
    using var symbols = System.Reflection.Metadata.MetadataReaderProvider.FromPortablePdbStream(File.OpenRead(pdbPath));
    Check(symbols.GetMetadataReader().Documents.Count > 0, "rewritten portable PDB retains source documents: " + pdbPath);
}

static void ValidateWorkshopImages(string gamePath, string[] references, params string[] mods)
{
    var context = new AssemblyLoadContext("PortHarmony ABI", isCollectible: true);
    context.Resolving += (loadContext, name) =>
    {
        var shim = typeof(HarmonyLib.AccessTools).Assembly;
        if (name.Name == shim.GetName().Name) return shim;
        var path = references.Select(directory => Path.Combine(directory, name.Name + ".dll")).FirstOrDefault(File.Exists);
        return path == null ? null : loadContext.LoadFromAssemblyPath(path);
    };

    try
    {
        using var image = File.OpenRead(gamePath);
        var game = context.LoadFromStream(image);
        var hooks = game.GetType("PortHarmonyHooks", throwOnError: true);
        var validate = hooks.GetMethod("ValidateImage", BindingFlags.Static | BindingFlags.NonPublic);
        var moduleType = validate.GetParameters().Single().ParameterType;
        var read = moduleType.GetMethod("ReadModule", BindingFlags.Public | BindingFlags.Static, new[] { typeof(Stream) });
        foreach (var path in mods)
        {
            using var stream = File.OpenRead(path);
            using var module = (IDisposable)read.Invoke(null, new object[] { stream });
            bool manual = (bool)validate.Invoke(null, new object[] { module });
            Console.WriteLine($"{Path.GetFileName(path)}: accepted by PortHarmonyHooks.ValidateImage (manual patch calls: {manual}).");
        }
    }
    catch (TargetInvocationException error) when (error.InnerException != null)
    {
        System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(error.InnerException).Throw();
        throw;
    }
    finally
    {
        context.Unload();
    }
}

static IEnumerable<RequestedTarget> ReadAttributeTargets(string path)
{
    using var mod = ModuleDefMD.Load(path);
    foreach (var attribute in mod.GetTypes().SelectMany(type => type.CustomAttributes))
    {
        if (attribute.TypeFullName == "HarmonyLib.HarmonyPatch" &&
            attribute.ConstructorArguments.Count >= 2 &&
            attribute.ConstructorArguments[0].Value is TypeSig type &&
            attribute.ConstructorArguments[1].Value is UTF8String method)
        {
            yield return new(type.FullName, method.String);
        }
    }
}

static IEnumerable<RequestedTarget> ReadManualTargets(string path, Func<MethodDef, bool> hasPatchSelectors)
{
    using var mod = ModuleDefMD.Load(path);
    foreach (var method in mod.GetTypes().SelectMany(type => type.Methods).Where(hasPatchSelectors))
    {
        var instructions = method.Body.Instructions;
        for (int call = 3; call < instructions.Count; call++)
        {
            if (instructions[call].Operand is not IMethod selector || selector.DeclaringType.FullName != "HarmonyLib.AccessTools" ||
                (selector.Name != "Method" && selector.Name != "DeclaredMethod")) continue;

            // These Workshop builds construct AccessTools selectors with typeof(T), a literal
            // method name and either null, Type.EmptyTypes or an inline typeof() array.
            for (int name = call - 1; name >= 2; name--)
            {
                if (instructions[name].OpCode.Code != Code.Ldstr ||
                    instructions[name - 1].Operand is not IMethod getType || getType.FullName !=
                        "System.Type System.Type::GetTypeFromHandle(System.RuntimeTypeHandle)" ||
                    instructions[name - 2].OpCode.Code != Code.Ldtoken ||
                    instructions[name - 2].Operand is not ITypeDefOrRef owner) continue;

                if (owner.DefinitionAssembly?.Name == "Assembly-CSharp")
                {
                    var argumentInstructions = instructions.Skip(name + 1).Take(call - name - 1);
                    string[] parameters = instructions[name + 1].OpCode.Code == Code.Ldnull
                        ? null
                        : argumentInstructions.Where(item => item.OpCode.Code == Code.Ldtoken)
                            .Select(item => ((ITypeDefOrRef)item.Operand).FullName).ToArray();
                    yield return new(owner.FullName, (string)instructions[name].Operand, parameters);
                }
                break;
            }
        }
    }
}

readonly record struct RequestedTarget(string Type, string Method, string[] Parameters = null)
{
    public override string ToString() => $"{Type}::{Method}({(Parameters == null ? "*" : string.Join(", ", Parameters))})";
}

sealed class ScratchDirectory : IDisposable
{
    public string Path { get; } = Directory.CreateTempSubdirectory("port-il-weaver-").FullName;

    public void Dispose()
    {
        Directory.Delete(Path, recursive: true);
    }
}
