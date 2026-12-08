using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.Loader;
using System.Xml.Linq;
using HarmonyLib;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using ProbablyStolen.Port.Mods;

internal static class TierBTests
{
    private const string ModSource = """
        using System;
        using System.Reflection;
        using System.Runtime.CompilerServices;
        using HarmonyLib;

        public static class ModFixture
        {
            [MethodImpl(MethodImplOptions.NoInlining)]
            public static Harmony Create(string id) => new Harmony(id);

            [MethodImpl(MethodImplOptions.NoInlining)]
            public static Assembly Resolve(Func<Assembly, Assembly, Assembly> resolver, Assembly direct, Assembly hint)
            {
                var result = resolver(direct, hint);
                GC.KeepAlive(resolver);
                return result;
            }

            [MethodImpl(MethodImplOptions.NoInlining)]
            public static void PatchAll(Harmony harmony, Assembly target) => harmony.PatchAll(target);

            [MethodImpl(MethodImplOptions.NoInlining)]
            public static MethodInfo Patch(Harmony harmony, MethodBase target, MethodInfo callback) =>
                harmony.Patch(target, postfix: new HarmonyMethod(callback));

            [MethodImpl(MethodImplOptions.NoInlining)]
            public static void UnpatchAll(Harmony harmony, string id) => harmony.UnpatchAll(id);

            [MethodImpl(MethodImplOptions.NoInlining)]
            public static void UnpatchSelf(Harmony harmony) => harmony.UnpatchSelf();

            public static void Postfix(ref int __result) => __result++;
        }
        """;

    public static void Run()
    {
        var a = CompileMod("TierBModA");
        var b = CompileMod("TierBModB");
        CheckCallerResolution(a, b);
        CheckScopeIsolation(a, b);
        CheckReflectionAndInstructionHelpers();
        CheckLinkPreservation();
        Console.WriteLine("Tier B Harmony caller, scope and link preservation fixtures passed.");
    }

    private static void CheckCallerResolution(Type a, Type b)
    {
        var shim = typeof(Harmony).Assembly;
        var resolve = typeof(Harmony).GetMethod("ResolveCaller", BindingFlags.Instance | BindingFlags.NonPublic);
        var create = Bind<Func<string, Harmony>>(a, "Create");
        var owned = resolve.CreateDelegate<Func<Assembly, Assembly, Assembly>>(create("owned"));
        var ownerless = resolve.CreateDelegate<Func<Assembly, Assembly, Assembly>>(new Harmony("ownerless"));
        var callThroughB = Bind<Func<Func<Assembly, Assembly, Assembly>, Assembly, Assembly, Assembly>>(b, "Resolve");

        Check(callThroughB(owned, a.Assembly, b.Assembly) == a.Assembly, "direct caller takes precedence");
        Check(callThroughB(owned, shim, a.Assembly) == b.Assembly, "external stack takes precedence over owner and hint");
        Check(ResolveOnThread(owned, shim, b.Assembly) == a.Assembly, "owner takes precedence over hint without an external stack");
        Check(ResolveOnThread(ownerless, shim, b.Assembly) == b.Assembly, "hint used without external stack or owner");
        Check(ResolveOnThread(ownerless, shim, shim) == shim, "shim is returned as fallback when no mod can be inferred");
    }

    private static Assembly ResolveOnThread(Func<Assembly, Assembly, Assembly> resolve, Assembly direct, Assembly hint)
    {
        Assembly result = null;
        // All managed frames below the resolver are in the shim or the framework.
        var thread = new Thread(() => result = resolve(direct, hint));
        thread.Start();
        thread.Join();
        return result;
    }

    private static void CheckScopeIsolation(Type a, Type b)
    {
        var modA = new LoadedMod(a.Assembly, "fixture-a");
        var modB = new LoadedMod(b.Assembly, "fixture-b");
        PortHarmonyHooks.Register(modA);
        PortHarmonyHooks.Register(modB);
        try
        {
            var target = typeof(TierBGameTarget).GetMethod(nameof(TierBGameTarget.Value));
            var callbackA = a.GetMethod("Postfix");
            var callbackB = b.GetMethod("Postfix");
            var fromA = Bind<Func<string, Harmony>>(a, "Create");
            var fromB = Bind<Func<string, Harmony>>(b, "Create");
            var patchAllA = Bind<Action<Harmony, Assembly>>(a, "PatchAll");
            var patchA = Bind<Func<Harmony, MethodBase, MethodInfo, MethodInfo>>(a, "Patch");
            var patchB = Bind<Func<Harmony, MethodBase, MethodInfo, MethodInfo>>(b, "Patch");
            var unpatchA = Bind<Action<Harmony, string>>(a, "UnpatchAll");
            var unpatchSelfA = Bind<Action<Harmony>>(a, "UnpatchSelf");
            var aShared = fromA("shared");
            var aOnly = fromA("a-only");
            var bShared = fromB("shared");
            var bOnly = fromB("b-only");

            Throws<UnauthorizedAccessException>(() => patchAllA(aShared, b.Assembly), "foreign PatchAll assembly");
            Throws<UnauthorizedAccessException>(() => patchA(aShared, target, callbackB), "foreign Patch callback");
            Throws<UnauthorizedAccessException>(() => patchA(aShared, callbackB, callbackA), "foreign Patch target");
            Check(TierBGameTarget.Value() == 10, "rejected calls leave target unpatched");

            Check(patchA(aShared, target, callbackA) == target, "own callback can patch game target");
            patchB(bShared, target, callbackB);
            patchB(bOnly, target, callbackB);
            Check(TierBGameTarget.Value() == 13, "both scopes can use the same owner ID");
            Throws<UnauthorizedAccessException>(() => unpatchA(aShared, "b-only"), "foreign-only owner ID");
            unpatchA(aShared, "unknown");
            Check(TierBGameTarget.Value() == 13, "denied and unknown removals preserve registered patches");
            unpatchA(aShared, "shared");
            var remaining = Harmony.GetPatchInfo(target).Postfixes;
            Check(TierBGameTarget.Value() == 12 && remaining.Count == 2 &&
                remaining.All(patch => patch.PatchMethod == callbackB), "same owner ID removal stays within caller scope");

            patchA(aShared, target, callbackA);
            patchA(aOnly, target, callbackA);
            Check(TierBGameTarget.Value() == 14, "both caller owner IDs can patch the same target");
            unpatchSelfA(aShared);
            remaining = Harmony.GetPatchInfo(target).Postfixes;
            Check(TierBGameTarget.Value() == 13 && remaining.Count == 3 &&
                remaining.Count(patch => patch.PatchMethod == callbackB) == 2 &&
                remaining.Any(patch => patch.PatchMethod == callbackA && patch.owner == "a-only"),
                "UnpatchSelf preserves a foreign patch with the same owner ID and a local patch with a different ID");
        }
        finally
        {
            PortHarmonyHooks.Remove(modA);
            PortHarmonyHooks.Remove(modB);
        }
        Check(TierBGameTarget.Value() == 10, "unloading mod scopes removes their callbacks");
    }

    private static void CheckReflectionAndInstructionHelpers()
    {
        var type = typeof(TierBGameTarget);
        var method = type.GetMethod(nameof(TierBGameTarget.Value));
        Check(AccessTools.AllAssemblies().Contains(type.Assembly) && AccessTools.AllTypes().Contains(type),
            "assembly and type enumeration includes loaded fixtures");
        Check(AccessTools.MethodNames(type).SequenceEqual(AccessTools.GetMethodNames(type)) &&
            AccessTools.MethodNames(type).Contains(method.Name) && !AccessTools.MethodNames(type).Contains(nameof(object.ToString)),
            "method name lists contain declared methods only");
        Check(AccessTools.MethodDelegate<Func<int>>(method)() == 10 &&
            AccessTools.MethodDelegate<Func<int>>(method, delegateArgs: Type.EmptyTypes)() == 10,
            "MethodDelegate supports default parameters and named delegate arguments");
        Check(new CodeInstruction(OpCodes.Ldnull).LoadsConstant(), "ldnull loads a constant");
        Check(!new CodeInstruction(OpCodes.Jmp, method).Branches(out var label) && label == null,
            "jmp has a method operand");
    }

    private static void CheckLinkPreservation()
    {
        var linker = XDocument.Load(Path.Combine(AppContext.BaseDirectory, "link.xml")).Root;
        Check(linker?.Name == "linker", "link.xml root element");
        string[] optionalAssemblies =
        {
            "mscorlib", "System", "System.Core", "System.Xml", "System.Data", "System.Net.Http",
            "UnityEngine.IMGUIModule", "UnityEngine.SpriteMaskModule", "UnityEngine.UI", "Unity.TextMeshPro",
            "Newtonsoft.Json"
        };
        foreach (var name in optionalAssemblies)
        {
            var assembly = AssemblyEntry(name);
            Check((string)assembly.Attribute("preserve") == "all" &&
                (bool?)assembly.Attribute("ignoreIfMissing") == true, $"{name} is fully preserved and optional");
        }
        var game = AssemblyEntry("Assembly-CSharp");
        Check((string)game.Attribute("preserve") == "all" &&
            (bool?)game.Attribute("ignoreIfMissing") != true, "Assembly-CSharp is fully preserved and required");

        XElement AssemblyEntry(string name) =>
            linker.Elements("assembly").Single(entry => (string)entry.Attribute("fullname") == name);
    }

    private static Type CompileMod(string name)
    {
        var references = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES"))
            .Split(Path.PathSeparator)
            .Append(typeof(Harmony).Assembly.Location)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Select(file => MetadataReference.CreateFromFile(file));
        var compilation = CSharpCompilation.Create(name, new[] { CSharpSyntaxTree.ParseText(ModSource) },
            references, new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, optimizationLevel: OptimizationLevel.Release));
        using var image = new MemoryStream();
        var emit = compilation.Emit(image);
        Check(emit.Success, string.Join(Environment.NewLine, emit.Diagnostics));
        image.Position = 0;
        return AssemblyLoadContext.Default.LoadFromStream(image).GetType("ModFixture", throwOnError: true);
    }

    private static T Bind<T>(Type fixture, string name) where T : Delegate =>
        fixture.GetMethod(name).CreateDelegate<T>();

    private static void Check(bool condition, string label)
    {
        if (!condition) throw new InvalidOperationException(label);
    }

    private static void Throws<T>(Action action, string label) where T : Exception
    {
        try { action(); }
        catch (T) { return; }
        throw new InvalidOperationException($"{label}: expected {typeof(T).Name}");
    }
}

// Minimal game and loader fixtures for the linked production PortHarmonyHooks.
internal interface IMod { }

[AttributeUsage(AttributeTargets.Class | AttributeTargets.Method)]
internal sealed class ModRestrictedAttribute : Attribute { }

internal sealed class LoadedMod(Assembly assembly, string id)
{
    internal Assembly Assembly { get; } = assembly;
    internal ModManifest Manifest { get; } = new(id);
    internal bool ManagesHarmonyPatches => true;
}

internal sealed record ModManifest(string ID);

internal static class PortInterpretedMods
{
    internal static void Trace(string message) { }
}

internal static class TierBGameTarget
{
    [StaticHookTarget]
    public static int Value() =>
        StaticModHooks.Invoke<int>(MethodBase.GetCurrentMethod(), null, Array.Empty<object>(), _ => 10);
}
