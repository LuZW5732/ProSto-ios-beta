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
        CopyWorkshopFile(exportPath, workshopHeader);
        CopyWorkshopFile(exportPath, workshopSource);
        CopyWorkshopFile(exportPath, zstdHeader);
        CopyWorkshopFile(exportPath, zstdSource);
        CopyWorkshopFile(exportPath, zstdCore);
        CopyWorkshopFile(exportPath, zstdLicense);
        CopyWorkshopFile(exportPath, nexusHeader);
        CopyWorkshopFile(exportPath, nexusSource);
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
        // The no-JIT export also runs from a staged UnityProject under build/no-jit.
        var checkout = Path.GetFullPath(Path.Combine(UnityEngine.Application.dataPath, "..", ".."));
        var catalog = Path.Combine("Tools", "Workshop", name);
        var direct = Path.Combine(checkout, catalog);
        if (File.Exists(direct)) return direct;
        var staged = Path.Combine(checkout, "..", "..", catalog);
        return File.Exists(staged) ? staged : null;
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
