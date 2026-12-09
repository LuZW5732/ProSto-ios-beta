#if PROSTO_INTERP && UNITY_IOS
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using UnityEditor;
using UnityEditor.Build;
using UnityEditor.Build.Reporting;
using UnityEngine;

internal sealed class PortIlHookBuildProcessor : IPostBuildPlayerScriptDLLs
{
    private static readonly string[] TargetAssemblies =
    {
        "Assembly-CSharp.dll", "Assembly-CSharp-firstpass.dll", "Unity.Localization.dll",
        "Unity.TextMeshPro.dll", "UnityEngine.UI.dll", "QFSW.QC.dll", "QFSW.QC.Extras.dll",
        "Febucci.TextAnimator.Runtime.dll"
    };

    public int callbackOrder => -100;

    public void OnPostBuildPlayerScriptDLLs(BuildReport report)
    {
        if (report.summary.platform != BuildTarget.iOS) return;
        var playerDlls = report.files.Select(file => file.path)
            .Where(path => string.Equals(Path.GetExtension(path), ".dll", StringComparison.OrdinalIgnoreCase) && File.Exists(path))
            .Select(Path.GetFullPath).ToArray();
        string staging = Path.GetFullPath("Temp/StagingArea/Data/Managed");
        string FindAssembly(string name)
        {
            var path = playerDlls.FirstOrDefault(file => string.Equals(Path.GetFileName(file), name,
                StringComparison.OrdinalIgnoreCase));
            var staged = Path.Combine(staging, name);
            return path ?? (File.Exists(staged) ? staged : null);
        }

        var targets = TargetAssemblies.Select(FindAssembly).ToArray();
        if (targets[0] == null)
            throw new BuildFailedException("[PortIlWeaver] Player Assembly-CSharp.dll was not found.");
        if (FindAssembly("PortModRuntime.dll") == null)
            throw new BuildFailedException("[PortIlWeaver] Player PortModRuntime.dll was not found.");

        var searchDirectories = playerDlls.Select(Path.GetDirectoryName).Append(staging)
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        // A retried build can contain both fresh and previously woven DLLs. Reserve every existing slot first.
        var reservedSlots = new HashSet<int>();
        var assemblies = targets.Where(path => path != null).ToArray();
        foreach (var assembly in assemblies)
        {
            foreach (int slot in PortIlWeaver.ReadExistingSlots(assembly))
            {
                if (!reservedSlots.Add(slot))
                    throw new BuildFailedException($"[PortIlWeaver] Duplicate existing slot {slot} in {assembly}.");
            }
        }

        int nextSlot = checked(reservedSlots.DefaultIfEmpty(-1).Max() + 1);
        foreach (var assembly in assemblies)
        {
            int startSlot = nextSlot;
            var result = PortIlWeaver.WeaveAssembly(assembly, searchDirectories, startSlot);
            nextSlot = result.NextSlot;
            string range = result.WovenMethods == 0 ? "no new slots" : $"slots {startSlot}..{nextSlot - 1}";
            Debug.Log($"[PortIlWeaver] Woven {result.WovenMethods} methods and {result.FieldRefAccessors} field-ref accessors in {Path.GetFileName(assembly)} ({range})");
        }
    }
}
#endif
