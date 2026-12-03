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
        EnsureLauncherOrientations(plist.root, "UISupportedInterfaceOrientations", ipad: false);
        EnsureLauncherOrientations(plist.root, "UISupportedInterfaceOrientations~ipad", ipad: true);
        plist.WriteToFile(path);

        const string launcher = "Classes/PSLauncher.mm";
        var launcherSource = File.ReadAllText(Path.Combine(UnityEngine.Application.dataPath, "Editor/PSLauncher.mm.txt"));
        var workshopIndex = FindWorkshopIndex();
        if (workshopIndex != null)
        {
            var encoded = Convert.ToBase64String(File.ReadAllBytes(workshopIndex));
            launcherSource = $"#define PS_BUNDLED_WORKSHOP_BASE64 @\"{encoded}\"\n" + launcherSource;
        }
        File.WriteAllText(Path.Combine(exportPath, launcher), launcherSource);
        var projectPath = UnityEditor.iOS.Xcode.PBXProject.GetPBXProjectPath(exportPath);
        var project = new UnityEditor.iOS.Xcode.PBXProject();
        project.ReadFromFile(projectPath);
        var file = project.FindFileGuidByProjectPath(launcher);
        if (string.IsNullOrEmpty(file))
        {
            file = project.AddFile(launcher, launcher, UnityEditor.iOS.Xcode.PBXSourceTree.Source);
            const string flags = "-fobjc-arc"
#if PROSTO_INTERP
                + " -DPROSTO_INTERP=1"
#endif
                ;
            project.AddFileToBuildWithFlags(project.GetUnityFrameworkTargetGuid(), file, flags);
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

    private static string FindWorkshopIndex()
    {
        // The no-JIT export also runs from a staged UnityProject under build/no-jit.
        var checkout = Path.GetFullPath(Path.Combine(UnityEngine.Application.dataPath, "..", ".."));
        var catalog = Path.Combine("Tools", "Workshop", "workshop-index.json");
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
