using System;
using System.IO;
using System.Linq;
using UnityEditor;
using UnityEditor.Build;
using UnityEditor.Build.Reporting;

public static class PortIosExport
{
#if UNITY_IOS
    [UnityEditor.Callbacks.PostProcessBuild(100)]
    public static void EnableSaveFileSharing(BuildTarget target, string exportPath)
    {
        if (target != BuildTarget.iOS) return;

        var path = Path.Combine(exportPath, "Info.plist");
        var plist = new UnityEditor.iOS.Xcode.PlistDocument();
        plist.ReadFromFile(path);
        plist.root.SetBoolean("UIFileSharingEnabled", true);
        plist.root.SetBoolean("LSSupportsOpeningDocumentsInPlace", true);
        plist.root.SetBoolean("CADisableMinimumFrameDurationOnPhone", true);
        EnsureLauncherOrientations(plist.root, "UISupportedInterfaceOrientations", ipad: false);
        EnsureLauncherOrientations(plist.root, "UISupportedInterfaceOrientations~ipad", ipad: true);
        plist.WriteToFile(path);

        const string launcher = "Classes/PSLauncher.mm";
        var launcherSource = File.ReadAllText(Path.Combine(UnityEngine.Application.dataPath, "Editor/PSLauncher.mm.txt"));
        var workshopIndex = FindWorkshopFile("workshop-index.json");
        if (workshopIndex != null)
        {
            var encoded = Convert.ToBase64String(File.ReadAllBytes(workshopIndex));
            launcherSource = $"#define PS_BUNDLED_WORKSHOP_BASE64 @\"{encoded}\"\n" + launcherSource;
        }
        File.WriteAllText(Path.Combine(exportPath, launcher), launcherSource);
        const string workshopHeader = "Classes/PSSteamWorkshop.h";
        const string workshopSource = "Classes/PSSteamWorkshop.mm";
        const string zstdHeader = "Classes/PSZstdDecode.h";
        const string zstdSource = "Classes/PSZstdDecode.c";
        const string zstdCore = "Classes/PSZstdCore.inc";
        const string zstdLicense = "Classes/PSZstdLICENSE.txt";
        const string nexusHeader = "Classes/PSNexusWorkshop.h";
        const string nexusSource = "Classes/PSNexusWorkshop.mm";
        const string keyboardHeader = "Classes/PSVirtualKeyboard.h";
        const string keyboardSource = "Classes/PSVirtualKeyboard.mm";
        const string keymapStoreHeader = "Classes/PSKeymapStore.h";
        const string keymapStoreSource = "Classes/PSKeymapStore.mm";
        const string keymapOverlayHeader = "Classes/PSKeymapOverlay.h";
        const string keymapOverlaySource = "Classes/PSKeymapOverlay.mm";
        CopyWorkshopFile(exportPath, workshopHeader);
        CopyWorkshopFile(exportPath, workshopSource);
        CopyWorkshopFile(exportPath, zstdHeader);
        CopyWorkshopFile(exportPath, zstdSource);
        CopyWorkshopFile(exportPath, zstdCore);
        CopyWorkshopFile(exportPath, zstdLicense);
        CopyWorkshopFile(exportPath, nexusHeader);
        CopyWorkshopFile(exportPath, nexusSource);
        CopyWorkshopFile(exportPath, keyboardHeader);
        CopyWorkshopFile(exportPath, keyboardSource);
        CopyWorkshopFile(exportPath, keymapStoreHeader);
        CopyWorkshopFile(exportPath, keymapStoreSource);
        CopyWorkshopFile(exportPath, keymapOverlayHeader);
        CopyWorkshopFile(exportPath, keymapOverlaySource);
        var projectPath = UnityEditor.iOS.Xcode.PBXProject.GetPBXProjectPath(exportPath);
        var project = new UnityEditor.iOS.Xcode.PBXProject();
        project.ReadFromFile(projectPath);
        var framework = project.GetUnityFrameworkTargetGuid();
        if (string.IsNullOrEmpty(project.FindFileGuidByProjectPath(workshopHeader)))
            project.AddFile(workshopHeader, workshopHeader, UnityEditor.iOS.Xcode.PBXSourceTree.Source);
        var workshopFile = project.FindFileGuidByProjectPath(workshopSource);
        if (string.IsNullOrEmpty(workshopFile))
        {
            workshopFile = project.AddFile(workshopSource, workshopSource, UnityEditor.iOS.Xcode.PBXSourceTree.Source);
            project.AddFileToBuildWithFlags(framework, workshopFile, "-fobjc-arc");
        }
        if (string.IsNullOrEmpty(project.FindFileGuidByProjectPath(zstdHeader)))
            project.AddFile(zstdHeader, zstdHeader, UnityEditor.iOS.Xcode.PBXSourceTree.Source);
        if (string.IsNullOrEmpty(project.FindFileGuidByProjectPath(zstdCore)))
            project.AddFile(zstdCore, zstdCore, UnityEditor.iOS.Xcode.PBXSourceTree.Source);
        var zstdFile = project.FindFileGuidByProjectPath(zstdSource);
        if (string.IsNullOrEmpty(zstdFile))
        {
            zstdFile = project.AddFile(zstdSource, zstdSource, UnityEditor.iOS.Xcode.PBXSourceTree.Source);
            project.AddFileToBuild(framework, zstdFile);
        }
        var zstdLicenseFile = project.FindFileGuidByProjectPath(zstdLicense);
        if (string.IsNullOrEmpty(zstdLicenseFile))
        {
            zstdLicenseFile = project.AddFile(zstdLicense, zstdLicense, UnityEditor.iOS.Xcode.PBXSourceTree.Source);
            project.AddFileToBuild(project.GetUnityMainTargetGuid(), zstdLicenseFile);
        }
        if (string.IsNullOrEmpty(project.FindFileGuidByProjectPath(nexusHeader)))
            project.AddFile(nexusHeader, nexusHeader, UnityEditor.iOS.Xcode.PBXSourceTree.Source);
        var nexusFile = project.FindFileGuidByProjectPath(nexusSource);
        if (string.IsNullOrEmpty(nexusFile))
        {
            nexusFile = project.AddFile(nexusSource, nexusSource, UnityEditor.iOS.Xcode.PBXSourceTree.Source);
            project.AddFileToBuildWithFlags(framework, nexusFile, "-fobjc-arc");
        }
        if (string.IsNullOrEmpty(project.FindFileGuidByProjectPath(keyboardHeader)))
            project.AddFile(keyboardHeader, keyboardHeader, UnityEditor.iOS.Xcode.PBXSourceTree.Source);
        var keyboardFile = project.FindFileGuidByProjectPath(keyboardSource);
        if (string.IsNullOrEmpty(keyboardFile))
        {
            keyboardFile = project.AddFile(keyboardSource, keyboardSource, UnityEditor.iOS.Xcode.PBXSourceTree.Source);
            project.AddFileToBuildWithFlags(framework, keyboardFile, "-fobjc-arc -fno-objc-exceptions");
        }
        if (string.IsNullOrEmpty(project.FindFileGuidByProjectPath(keymapStoreHeader)))
            project.AddFile(keymapStoreHeader, keymapStoreHeader, UnityEditor.iOS.Xcode.PBXSourceTree.Source);
        var keymapStoreFile = project.FindFileGuidByProjectPath(keymapStoreSource);
        if (string.IsNullOrEmpty(keymapStoreFile))
        {
            keymapStoreFile = project.AddFile(keymapStoreSource, keymapStoreSource, UnityEditor.iOS.Xcode.PBXSourceTree.Source);
            project.AddFileToBuildWithFlags(framework, keymapStoreFile, "-fobjc-arc -fno-objc-exceptions");
        }
        if (string.IsNullOrEmpty(project.FindFileGuidByProjectPath(keymapOverlayHeader)))
            project.AddFile(keymapOverlayHeader, keymapOverlayHeader, UnityEditor.iOS.Xcode.PBXSourceTree.Source);
        var keymapOverlayFile = project.FindFileGuidByProjectPath(keymapOverlaySource);
        if (string.IsNullOrEmpty(keymapOverlayFile))
        {
            keymapOverlayFile = project.AddFile(keymapOverlaySource, keymapOverlaySource, UnityEditor.iOS.Xcode.PBXSourceTree.Source);
            project.AddFileToBuildWithFlags(framework, keymapOverlayFile, "-fobjc-arc -fno-objc-exceptions");
        }
        AddArchiveSources(exportPath, project, framework);
        project.AddFrameworkToProject(framework, "Security.framework", false);
        project.AddFrameworkToProject(framework, "CoreImage.framework", false);
        project.AddFrameworkToProject(framework, "WebKit.framework", false);
        AddSdkLibrary(project, framework, "libcompression.tbd");
        AddSdkLibrary(project, framework, "libz.tbd");
        var file = project.FindFileGuidByProjectPath(launcher);
        if (string.IsNullOrEmpty(file))
        {
            file = project.AddFile(launcher, launcher, UnityEditor.iOS.Xcode.PBXSourceTree.Source);
            const string flags = "-fobjc-arc"
#if PROSTO_INTERP
                + " -DPROSTO_INTERP=1"
#endif
                ;
            project.AddFileToBuildWithFlags(framework, file, flags);
        }
        project.WriteToFile(projectPath);
    }

    private static void AddArchiveSources(string exportPath, UnityEditor.iOS.Xcode.PBXProject project, string framework)
    {
        const string lzmaFlags = "-D_7ZIP_ST -fvisibility=hidden -Wno-unused-function -Wno-unused-variable";
        const string unrarFlags = "-std=c++11 -DRARDLL -DSILENT -DUNRAR -D_FILE_OFFSET_BITS=64 -D_LARGEFILE_SOURCE " +
            "-fexceptions -fvisibility=hidden -fvisibility-inlines-hidden -Wno-logical-op-parentheses -Wno-switch -Wno-dangling-else -Wno-unused-function -Wno-deprecated-declarations";
        const string lzmaDirectory = "Classes/Archive/lzma";
        const string unrarDirectory = "Classes/Archive/unrar";
        CopyWorkshopDirectory(exportPath, "Archive/lzma", lzmaDirectory);
        CopyWorkshopDirectory(exportPath, "Archive/unrar", unrarDirectory);

        foreach (var header in new[] { "Classes/PSArchiveExtract.h", "Classes/PS7zExtract.h", "Classes/PSUnrarExtract.h" })
        {
            CopyWorkshopFile(exportPath, header);
            if (string.IsNullOrEmpty(project.FindFileGuidByProjectPath(header)))
                project.AddFile(header, header, UnityEditor.iOS.Xcode.PBXSourceTree.Source);
        }
        const string bridge = "Classes/PSArchiveExtract.mm";
        const string sevenZip = "Classes/PS7zExtract.c";
        const string unrar = "Classes/PSUnrarExtract.cpp";
        CopyWorkshopFile(exportPath, bridge);
        CopyWorkshopFile(exportPath, sevenZip);
        CopyWorkshopFile(exportPath, unrar);
        AddArchiveSource(bridge, "-fobjc-arc");
        AddArchiveSource(sevenZip, lzmaFlags);
        AddArchiveSource(unrar, unrarFlags);

        var lzmaSources = new[]
        {
            "7zAlloc.c", "7zArcIn.c", "7zBuf.c", "7zCrc.c", "7zCrcOpt.c", "7zDec.c", "7zStream.c",
            "Bcj2.c", "Bra.c", "Bra86.c", "BraIA64.c", "CpuArch.c", "Delta.c", "Lzma2Dec.c", "LzmaDec.c"
        };
        foreach (var source in lzmaSources)
            AddArchiveSource(lzmaDirectory + "/" + source, lzmaFlags);

        var unrarSources = new[]
        {
            "rar.cpp", "strlist.cpp", "strfn.cpp", "pathfn.cpp", "smallfn.cpp", "global.cpp", "file.cpp",
            "filefn.cpp", "filcreat.cpp", "archive.cpp", "arcread.cpp", "unicode.cpp", "system.cpp", "crypt.cpp",
            "crc.cpp", "rawread.cpp", "encname.cpp", "resource.cpp", "match.cpp", "timefn.cpp", "rdwrfn.cpp",
            "consio.cpp", "options.cpp", "errhnd.cpp", "rarvm.cpp", "secpassword.cpp", "rijndael.cpp", "getbits.cpp",
            "sha1.cpp", "sha256.cpp", "blake2s.cpp", "hash.cpp", "extinfo.cpp", "extract.cpp", "volume.cpp",
            "list.cpp", "find.cpp", "unpack.cpp", "headers.cpp", "threadpool.cpp", "rs16.cpp", "cmddata.cpp", "ui.cpp",
            "largepage.cpp", "filestr.cpp", "scantree.cpp", "dll.cpp", "qopen.cpp"
        };
        foreach (var source in unrarSources)
            AddArchiveSource(unrarDirectory + "/" + source, unrarFlags);

        const string unrarLicense = "Classes/Archive/unrar/license.txt";
        if (!File.Exists(Path.Combine(exportPath, unrarLicense)))
            throw new BuildFailedException("Missing UnRAR license: " + unrarLicense);
        if (string.IsNullOrEmpty(project.FindFileGuidByProjectPath(unrarLicense)))
        {
            var license = project.AddFile(unrarLicense, unrarLicense, UnityEditor.iOS.Xcode.PBXSourceTree.Source);
            project.AddFileToBuild(project.GetUnityMainTargetGuid(), license);
        }

        void AddArchiveSource(string path, string flags)
        {
            if (!File.Exists(Path.Combine(exportPath, path)))
                throw new BuildFailedException("Missing archive source: " + path);
            if (string.IsNullOrEmpty(project.FindFileGuidByProjectPath(path)))
            {
                var file = project.AddFile(path, path, UnityEditor.iOS.Xcode.PBXSourceTree.Source);
                project.AddFileToBuildWithFlags(framework, file, flags);
            }
        }
    }

    private static void EnsureLauncherOrientations(UnityEditor.iOS.Xcode.PlistElementDict root, string key, bool ipad)
    {
        var orientations = root.values.TryGetValue(key, out var existing)
            ? existing as UnityEditor.iOS.Xcode.PlistElementArray
            : null;
        orientations = orientations ?? root.CreateArray(key);

        AddOrientation("UIInterfaceOrientationPortrait");
        AddOrientation("UIInterfaceOrientationLandscapeLeft");
        AddOrientation("UIInterfaceOrientationLandscapeRight");
        if (ipad) AddOrientation("UIInterfaceOrientationPortraitUpsideDown");

        void AddOrientation(string value)
        {
            if (!orientations.values.Any(item => item.AsString() == value))
                orientations.AddString(value);
        }
    }

    private static void AddSdkLibrary(UnityEditor.iOS.Xcode.PBXProject project, string target, string library)
    {
        var path = "usr/lib/" + library;
        var file = project.FindFileGuidByProjectPath(path);
        if (string.IsNullOrEmpty(file))
            file = project.AddFile(path, path, UnityEditor.iOS.Xcode.PBXSourceTree.Sdk);
        project.AddFileToBuild(target, file);
    }

    private static void CopyWorkshopFile(string exportPath, string destination)
    {
        var name = Path.GetFileName(destination);
        var source = FindWorkshopFile(name);
        if (source == null)
            throw new BuildFailedException($"Missing Tools/Workshop/{name}");
        File.Copy(source, Path.Combine(exportPath, destination), overwrite: true);
    }

    private static string FindWorkshopFile(string name)
    {
        return FindWorkshopPath(name, File.Exists);
    }

    private static void CopyWorkshopDirectory(string exportPath, string name, string destination)
    {
        var source = FindWorkshopPath(name, System.IO.Directory.Exists);
        if (source == null)
            throw new BuildFailedException($"Missing Tools/Workshop/{name}");
        var target = Path.Combine(exportPath, destination);
        System.IO.Directory.CreateDirectory(target);
        foreach (var file in System.IO.Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
        {
            var output = Path.Combine(target, file.Substring(source.Length + 1));
            System.IO.Directory.CreateDirectory(Path.GetDirectoryName(output));
            File.Copy(file, output, overwrite: true);
        }
    }

    private static string FindWorkshopPath(string name, Func<string, bool> exists)
    {
        // The no-JIT export also runs from a staged UnityProject under build/no-jit.
        var checkout = Path.GetFullPath(Path.Combine(UnityEngine.Application.dataPath, "..", ".."));
        var catalog = Path.Combine("Tools", "Workshop", name);
        var direct = Path.Combine(checkout, catalog);
        if (exists(direct)) return direct;
        var staged = Path.GetFullPath(Path.Combine(checkout, "..", "..", catalog));
        return exists(staged) ? staged : null;
    }
#endif

    public static void Run()
    {
        var exportPath = Environment.GetEnvironmentVariable("PORT_IOS_EXPORT_PATH");
        if (string.IsNullOrEmpty(exportPath) || !Path.IsPathRooted(exportPath))
            throw new BuildFailedException("PORT_IOS_EXPORT_PATH must be an absolute path.");

        var scenes = EditorBuildSettings.scenes.Where(scene => scene.enabled)
            .Select(scene => scene.path).ToArray();
        if (scenes.Length == 0)
            throw new BuildFailedException("No enabled scenes in Unity Build Settings.");

        var report = BuildPipeline.BuildPlayer(new BuildPlayerOptions
        {
            scenes = scenes,
            target = BuildTarget.iOS,
            locationPathName = exportPath,
            options = BuildOptions.None
        });
        if (report.summary.result != BuildResult.Succeeded)
            throw new BuildFailedException($"iOS export {report.summary.result} ({report.summary.totalErrors} errors).");
    }
}
