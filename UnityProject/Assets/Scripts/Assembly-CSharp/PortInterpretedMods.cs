using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;

internal static class PortInterpretedMods
{
    internal static string UnavailableReason(ModManifest manifest)
    {
#if PROSTO_INTERP
        return null;
#else
        return "已识别外部模组。此构建未集成解释器。";
#endif
    }

#if PROSTO_INTERP
    internal static void RegisterStandardGameAssemblies(HashSet<string> names)
    {
        // The interpreter can reference assemblies beyond those loaded at startup.
        Type[] anchors =
        {
            typeof(object),
            typeof(System.Diagnostics.Stopwatch),
            typeof(Enumerable),
            typeof(System.Xml.XmlDocument),
            typeof(System.Xml.Linq.XDocument),
            typeof(System.Data.DataTable),
            typeof(System.Net.Http.HttpClient),
            typeof(System.Runtime.Serialization.DataContractSerializer),
            typeof(System.Numerics.BigInteger),
            typeof(System.IO.Compression.ZipArchive),
            typeof(System.IO.Compression.ZipFile),
            typeof(HarmonyLib.HarmonyPatch),
            typeof(ProbablyStolen.Port.Mods.StaticModHooks),
            typeof(ProbablyStolen.Port.Mods.PortIlInspectionShim),
            typeof(Newtonsoft.Json.JsonConvert),
            typeof(UnityEngine.Object),
            typeof(UnityEngine.GUI),
            typeof(UnityEngine.SpriteMask),
            typeof(UnityEngine.U2D.SpriteShapeRenderer),
            typeof(UnityEngine.TextMesh),
            typeof(UnityEngine.TextCore.LowLevel.FontEngine),
            typeof(UnityEngine.TextCore.Text.FontAsset),
            typeof(UnityEngine.ImageConversion),
            typeof(UnityEngine.JsonUtility),
            typeof(UnityEngine.UI.Image),
            typeof(UnityEngine.CanvasRenderer),
            typeof(UnityEngine.UIElements.VisualElement),
            typeof(TMPro.TMP_Text),
            typeof(UnityEngine.AudioSource),
            typeof(UnityEngine.Animator),
            typeof(UnityEngine.Physics),
            typeof(UnityEngine.Physics2D),
            typeof(UnityEngine.ParticleSystem),
            typeof(UnityEngine.Tilemaps.Tilemap),
            typeof(UnityEngine.Input),
            typeof(UnityEngine.AssetBundle),
            typeof(UnityEngine.Networking.UnityWebRequest),
            typeof(UnityEngine.Networking.UnityWebRequestTexture),
            typeof(UnityEngine.Networking.UnityWebRequestMultimedia),
            typeof(UnityEngine.Networking.UnityWebRequestAssetBundle),
            typeof(UnityEngine.ScreenCapture),
            typeof(UnityEngine.Video.VideoPlayer),
            typeof(UnityEngine.AI.NavMeshAgent),
            typeof(UnityEngine.Playables.PlayableDirector),
            typeof(UnityEngine.Cloth),
            typeof(UnityEngine.Terrain),
            typeof(UnityEngine.TerrainCollider),
            typeof(UnityEngine.Grid),
            typeof(UnityEngine.SubsystemManager),
            typeof(UnityEngine.XR.InputDevice),
            typeof(UnityEngine.Localization.LocalizedString),
            typeof(UnityEngine.ResourceManagement.ResourceManager),
            typeof(UnityEngine.AddressableAssets.Addressables),
            typeof(Febucci.UI.TypewriterByCharacter),
            typeof(Febucci.UI.TextAnimator_TMP),
            typeof(QFSW.QC.CommandAttribute),
            typeof(DG.Tweening.DOTween),
            typeof(Unity.Mathematics.math),
            typeof(UnityEngine.Timeline.TimelineAsset),
#pragma warning disable CS0618 // WWW is obsolete but still defines the legacy mod ABI.
            typeof(UnityEngine.WWW),
#pragma warning restore CS0618
        };
        foreach (Type type in anchors)
            names.Add(type.Assembly.GetName().Name);
    }

    private static bool metadataLoaded;
    private const int DiagnosticLimit = 128 * 1024;
    private static string diagnosticPath;
    private static long diagnosticBytes;
    private static readonly Dictionary<LoadedMod, List<Assembly>> loadedAssembliesByMod = new Dictionary<LoadedMod, List<Assembly>>();
    private static readonly Dictionary<Assembly, LoadedMod> modByAssembly = new Dictionary<Assembly, LoadedMod>();
    private static readonly Dictionary<string, Assembly> loadedAssembliesByName = new Dictionary<string, Assembly>(StringComparer.OrdinalIgnoreCase);
    private static readonly Dictionary<string, string> TypeNames = new Dictionary<string, string>(StringComparer.Ordinal);
    private static readonly object typeNamesLock = new object();
    private static LoadedMod currentlyLoadingMod;

    internal static string TryGetModId(Assembly assembly)
    {
        if (assembly == null) return null;
        return modByAssembly.TryGetValue(assembly, out var mod) ? mod.Manifest?.ID : null;
    }

    private static void RegisterTypeNames(Type[] types, string modId)
    {
        lock (typeNamesLock)
        {
            foreach (var type in types)
            {
                string name = type.FullName;
                if (string.IsNullOrEmpty(name)) continue;
                RegisterTypeName(name, modId);
                if (name.IndexOf('+') >= 0)
                    RegisterTypeName(name.Replace('+', '.'), modId);
            }
        }
    }

    private static void RegisterTypeName(string name, string modId)
    {
        if (!TypeNames.TryGetValue(name, out var owner))
            TypeNames.Add(name, modId);
        else if (owner != modId)
            TypeNames[name] = null; // Ambiguous names stay unresolved for the lifetime of the loaded assemblies.
    }

    internal static string TryGetModIdFromStackTrace(string stackTrace)
    {
        if (string.IsNullOrEmpty(stackTrace)) return null;

        using (var reader = new StringReader(stackTrace))
        lock (typeNamesLock)
        {
            string line;
            while ((line = reader.ReadLine()) != null)
            {
                int arguments = line.IndexOf('(');
                if (arguments <= 0 || line.IndexOf(')', arguments + 1) < 0) continue;

                string frame = line.Substring(0, arguments).Trim();
                if (frame.StartsWith("at ", StringComparison.Ordinal))
                    frame = frame.Substring(3).TrimStart();
                int separator = frame.IndexOf(':');
                if (separator < 0) separator = frame.LastIndexOf('.');
                if (separator <= 0 || string.IsNullOrWhiteSpace(frame.Substring(separator + 1))) continue;

                string name = frame.Substring(0, separator).Trim();
                switch (name)
                {
                    case "":
                    case nameof(ModLoader):
                    case nameof(ModHelper):
                    case nameof(PortInterpretedMods):
                    case nameof(PortHarmonyHooks):
                    case nameof(ProbablyStolen.Port.Mods.StaticModHooks):
                    case "ProbablyStolen.Port.Mods.StaticModHooks":
                        continue;
                }

                if (TypeNames.TryGetValue(name, out var owner) && owner != null)
                    return owner;
            }
        }
        return null;
    }

    internal static Assembly ResolveAssembly(string assemblyName, Assembly requestingAssembly)
    {
        if (string.IsNullOrEmpty(assemblyName)) return null;

        LoadedMod requester = null;
        if (requestingAssembly != null) modByAssembly.TryGetValue(requestingAssembly, out requester);
        if (requester == null) requester = currentlyLoadingMod;

        if (requester != null)
        {
            var fromRequester = FindInMod(requester, assemblyName);
            if (fromRequester != null) return fromRequester;

            var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { requester.Manifest.ID };
            var queue = new Queue<string>(requester.Manifest.Prerequisites);
            var allMods = ModLoader.Mods;
            while (queue.Count > 0)
            {
                var prereqId = queue.Dequeue();
                if (!visited.Add(prereqId)) continue;
                var prereq = allMods.Find(m => string.Equals(m.Manifest.ID, prereqId, StringComparison.OrdinalIgnoreCase));
                if (prereq == null) continue;
                var fromPrereq = FindInMod(prereq, assemblyName);
                if (fromPrereq != null) return fromPrereq;
                foreach (var next in prereq.Manifest.Prerequisites) queue.Enqueue(next);
            }
        }

        return loadedAssembliesByName.TryGetValue(assemblyName, out var loaded) ? loaded : null;
    }

    private static Assembly FindInMod(LoadedMod mod, string assemblyName)
    {
        if (mod == null) return null;
        if (loadedAssembliesByMod.TryGetValue(mod, out var list))
        {
            foreach (var asm in list)
                if (string.Equals(asm.GetName().Name, assemblyName, StringComparison.OrdinalIgnoreCase))
                    return asm;
        }
        if (mod.Assembly != null && string.Equals(mod.Assembly.GetName().Name, assemblyName, StringComparison.OrdinalIgnoreCase))
            return mod.Assembly;
        return null;
    }

#if UNITY_IOS && !UNITY_EDITOR
    private enum RuntimePreference { Automatic = 0, Interpreter = 1, Jit = 2 }
    private enum JitMemoryStatus { NotChecked = 0, Mapped = 1, Unavailable = 2, Unsupported = 3 }

    [System.Runtime.InteropServices.DllImport("__Internal")]
    private static extern void PSLauncherReadRuntimeStatus(out RuntimePreference preference,
        out JitMemoryStatus memoryStatus, out int error);
#endif

    [UnityEngine.RuntimeInitializeOnLoadMethod(UnityEngine.RuntimeInitializeLoadType.BeforeSceneLoad)]
    private static void StartDiagnostics()
    {
        string directory = UnityEngine.Application.persistentDataPath;
        if (!File.Exists(Path.Combine(directory, "port-mod-diagnostics.enable"))) return;
        string path = Path.Combine(directory, "port-mod-diagnostics.txt");
        try
        {
            File.WriteAllText(path, "iOS mod diagnostics\n");
            diagnosticPath = path;
            diagnosticBytes = new FileInfo(path).Length;
            UnityEngine.Application.logMessageReceived += RecordDiagnostic;
#if UNITY_IOS && !UNITY_EDITOR
            PSLauncherReadRuntimeStatus(out var preference, out var memoryStatus, out int error);
            Trace($"runtime=HybridCLR; preferred={preference}; jitMemory={memoryStatus}; errno={error}");
#endif
        }
        catch (IOException error) { UnityEngine.Debug.LogWarning(error.Message); }
        catch (UnauthorizedAccessException error) { UnityEngine.Debug.LogWarning(error.Message); }
    }

    internal static void Trace(string message)
    {
        if (diagnosticPath != null) UnityEngine.Debug.Log("[PortMods] " + message);
    }

    private static void RecordDiagnostic(string message, string stack, UnityEngine.LogType type)
    {
        bool error = type == UnityEngine.LogType.Error || type == UnityEngine.LogType.Exception ||
            type == UnityEngine.LogType.Assert;
        if (!error && !message.StartsWith("[PortMods] ", StringComparison.Ordinal)) return;
        string line = $"{DateTime.UtcNow:O} {type} {message}\n";
        if (error && !string.IsNullOrEmpty(stack)) line += stack + "\n";
        int size = System.Text.Encoding.UTF8.GetByteCount(line);
        if (size > DiagnosticLimit - diagnosticBytes) return;
        try
        {
            File.AppendAllText(diagnosticPath, line);
            diagnosticBytes += size;
        }
        catch (IOException) { UnityEngine.Application.logMessageReceived -= RecordDiagnostic; }
        catch (UnauthorizedAccessException) { UnityEngine.Application.logMessageReceived -= RecordDiagnostic; }
    }

    private static void LoadMetadata()
    {
        if (metadataLoaded) return;
        string metadata = Path.Combine(UnityEngine.Application.streamingAssetsPath, "PortInterpreterMetadata");
        foreach (var file in System.IO.Directory.GetFiles(metadata, "*.bytes"))
        {
            var code = HybridCLR.RuntimeApi.LoadMetadataForAOTAssembly(File.ReadAllBytes(file),
                HybridCLR.HomologousImageMode.SuperSet);
            Trace("AOT metadata " + Path.GetFileName(file) + ": " + code);
            if (code != HybridCLR.LoadImageErrorCode.OK && code != HybridCLR.LoadImageErrorCode.HOMOLOGOUS_ASSEMBLY_HAS_LOADED)
                throw new InvalidDataException(Path.GetFileName(file) + ": " + code);
        }
        metadataLoaded = true;
    }

    internal static IMod LoadEntry(LoadedMod mod)
    {
        mod.HarmonyInstance = null;
        var refusedCapabilities = ModCapability.Order(mod.Manifest.Capabilities.Where(ModCapability.IsRefused)).ToList();
        if (refusedCapabilities.Count > 0)
            throw new NotSupportedException("模组声明了已禁用的权限：" + string.Join(", ", refusedCapabilities));

        if (mod.Manifest.Assemblies.Count == 0)
        {
            var folderScan = ModScanner.ScanLocalImages(Array.Empty<KeyValuePair<string, byte[]>>(), null, mod.FolderPath,
                ModLoader.InactiveAssemblyPaths(mod.FolderPath, mod.Manifest));
            mod.LastScan = folderScan;
            if (folderScan.Refused) throw new InvalidDataException(folderScan.Error ?? folderScan.FormatFindings());
            mod.DllPath = null;
            mod.Assembly = null;
            mod.ManagesHarmonyPatches = false;
            return null;
        }

        var paths = ModLoader.ListedAssemblyPaths(mod.FolderPath, mod.Manifest);
        string root = Path.GetFullPath(mod.FolderPath).TrimEnd('\\', '/') + Path.DirectorySeparatorChar;
        var loadedImages = new List<KeyValuePair<string, byte[]>>(paths.Count);
        var seenNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        bool anyManualHarmony = false;
        bool anyReferencesHarmony = false;

        foreach (var path in paths)
        {
            if (!path.StartsWith(root, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("程序集路径超出模组目录：" + Path.GetFileName(path));
            if (!File.Exists(path))
                throw new FileNotFoundException("缺少模组程序集：" + Path.GetFileName(path), path);

            var bytes = File.ReadAllBytes(path);
            string name;
            using (var stream = new MemoryStream(bytes, false))
            using (var module = DseCecil.ModuleDefinition.ReadModule(stream))
            {
                if (module.Assembly == null || (module.Attributes & DseCecil.ModuleAttributes.ILOnly) == 0)
                    throw new NotSupportedException("需要纯托管的 .NET 模组 DLL。");
                anyManualHarmony |= PortHarmonyHooks.ValidateImage(module);
                anyReferencesHarmony |= module.AssemblyReferences.Any(r =>
                    string.Equals(r.Name, "0Harmony", StringComparison.OrdinalIgnoreCase));
                name = module.Assembly.Name.Name;
                if (!seenNames.Add(name) || ModLoader.IsGameAssemblyName(name) ||
                    AppDomain.CurrentDomain.GetAssemblies().Any(a =>
                        string.Equals(a.GetName().Name, name, StringComparison.OrdinalIgnoreCase)))
                    throw new InvalidDataException("程序集名称已被占用：" + name);
            }
            loadedImages.Add(new KeyValuePair<string, byte[]>(path, bytes));
        }

        var allowedReferences = new HashSet<string>(ModLoader.PrerequisiteAssemblyNames(mod.Manifest), StringComparer.OrdinalIgnoreCase);
        allowedReferences.UnionWith(seenNames);
        foreach (var image in loadedImages)
            allowedReferences.Add(Path.GetFileNameWithoutExtension(image.Key));
        var scan = ModScanner.ScanLocalImages(loadedImages, allowedReferences, mod.FolderPath,
            ModLoader.InactiveAssemblyPaths(mod.FolderPath, mod.Manifest));
        mod.LastScan = scan;
        if (scan.Refused) throw new InvalidDataException(scan.Error ?? scan.FormatFindings());
        var undeclared = ModCapability.Undeclared(scan.Capabilities, mod.Manifest.Capabilities);
        if (undeclared.Count > 0)
            throw new NotSupportedException("模组使用未声明权限：" + string.Join(", ", undeclared));

        var loadedList = new List<Assembly>(loadedImages.Count);
        loadedAssembliesByMod[mod] = loadedList;
        var entries = new List<(string path, Assembly assembly, Type type)>();
        var previousLoading = currentlyLoadingMod;
        currentlyLoadingMod = mod;
        try
        {
            foreach (var image in loadedImages)
            {
                var loadBytes = ProbablyStolen.Port.Mods.PortIlInspectionShim.RewriteIfNeeded(image.Value);
                var assembly = Assembly.Load(loadBytes);
                ProbablyStolen.Port.Mods.PortIlInspectionShim.RegisterLoadedImage(assembly, loadBytes);
                loadedList.Add(assembly);
                modByAssembly[assembly] = mod;
                loadedAssembliesByName[assembly.GetName().Name] = assembly;
            }

            for (int i = 0; i < loadedImages.Count; i++)
            {
                var assembly = loadedList[i];
                var types = assembly.GetTypes();
                RegisterTypeNames(types, mod.Manifest.ID);
                var found = types.Where(t => typeof(IMod).IsAssignableFrom(t)
                    && !t.IsInterface && !t.IsAbstract && !t.ContainsGenericParameters);
                foreach (var type in found)
                    entries.Add((loadedImages[i].Key, assembly, type));
            }
        }
        finally
        {
            currentlyLoadingMod = previousLoading;
        }

        if (entries.Count != 1) throw new InvalidDataException($"需要一个具体的 IMod 入口，实际找到 {entries.Count} 个。");
        mod.DllPath = entries[0].path;
        mod.Assembly = entries[0].assembly;
        mod.ManagesHarmonyPatches = anyManualHarmony;
        if (anyReferencesHarmony && !mod.Assembly.GetReferencedAssemblies().Any(a =>
                string.Equals(a.Name, "0Harmony", StringComparison.OrdinalIgnoreCase)))
            Trace(mod.Manifest.ID + ": secondary assembly references 0Harmony (only entry assembly is auto-registered)");
        return (IMod)Activator.CreateInstance(entries[0].type);
    }

    internal static void RemoveHooks(LoadedMod mod) => PortHarmonyHooks.Remove(mod);

    internal static void Stop(LoadedMod mod)
    {
        try
        {
            if (mod.IsEnabled)
                mod.Instance?.OnDisable();
        }
        catch (Exception error) { UnityEngine.Debug.LogException(error); }
        finally
        {
            if (mod.Assembly != null) RemoveHooks(mod);
            mod.HarmonyInstance = null;
            mod.Instance = null;
            mod.IsEnabled = false;
        }
    }

    internal static void Start(LoadedMod mod)
    {
        Trace(mod.Manifest.ID + ": loading " + mod.Manifest.ModVersion);
        if (mod.Manifest.Assemblies.Count == 0)
        {
            mod.Instance = LoadEntry(mod);
            mod.IsEnabled = true;
            Trace(mod.Manifest.ID + ": enabled (content-only, 0 DLLs)");
            return;
        }
#if !UNITY_EDITOR
        LoadMetadata();
#endif
        mod.Instance = LoadEntry(mod);
        try
        {
            if (mod.Assembly != null)
            {
                mod.HarmonyInstance = new HarmonyLib.Harmony("mod." + mod.Manifest.ID);
                PortHarmonyHooks.Register(mod);
            }
            Trace(mod.Manifest.ID + ": Init (manual Harmony: " + mod.ManagesHarmonyPatches + ")");
            mod.Instance.Init(mod.Manifest);
            mod.IsEnabled = true;
            mod.Instance.OnEnable();
            Trace(mod.Manifest.ID + ": OnEnable finished");
        }
        catch
        {
            Stop(mod);
            throw;
        }
    }
#endif
}
