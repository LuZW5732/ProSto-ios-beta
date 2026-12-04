#if PROSTO_INTERP && UNITY_IOS
using System;
using System.IO;
using System.Linq;
using UnityEditor;
using UnityEditor.Build;
using UnityEditor.Build.Reporting;
using UnityEngine;

internal sealed class PortIlHookBuildProcessor : IPostBuildPlayerScriptDLLs
{
    public int callbackOrder => -100;

    public void OnPostBuildPlayerScriptDLLs(BuildReport report)
    {
        if (report.summary.platform != BuildTarget.iOS) return;
        var playerDlls = report.files.Select(file => file.path)
            .Where(path => string.Equals(Path.GetExtension(path), ".dll", StringComparison.OrdinalIgnoreCase) && File.Exists(path))
            .Select(Path.GetFullPath).ToArray();
        var game = playerDlls.FirstOrDefault(path => Path.GetFileName(path) == "Assembly-CSharp.dll");
        if (game == null)
        {
            game = Path.GetFullPath("Temp/StagingArea/Data/Managed/Assembly-CSharp.dll");
            if (!File.Exists(game)) throw new BuildFailedException("[PortIlWeaver] Player Assembly-CSharp.dll was not found.");
        }

        var searchDirectories = playerDlls.Select(Path.GetDirectoryName).Distinct().ToArray();
        var result = PortIlWeaver.WeaveAssembly(game, searchDirectories);
        Debug.Log($"[PortIlWeaver] Woven {result.WovenMethods} methods and {result.FieldRefAccessors} field-ref accessors in Assembly-CSharp.dll");
    }
}
#endif
