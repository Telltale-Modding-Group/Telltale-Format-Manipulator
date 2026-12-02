using System;
using System.IO;
using UnityEditor;
using UnityEditor.Build.Reporting;
using UnityEngine;

// Player build entry point for releases and for scripted smoke tests.
// CLI: Unity.exe -quit -batchmode -projectPath . -executeMethod BuildScript.BuildWindows64
public static class BuildScript
{
    const string OutputDir = "Builds/Windows64";
    const string ExeName = "TelltaleFormatManipulator.exe";

    [MenuItem("Tools/Telltale Format Manipulator/Build Windows 64-bit")]
    public static void BuildWindows64()
    {
        string root = Directory.GetParent(Application.dataPath).FullName;
        string outDir = Path.Combine(root, OutputDir);
        Directory.CreateDirectory(outDir);

        if (!File.Exists(ProjectSetup.ScenePath))
        {
            Debug.Log("[Build] Scene missing - regenerating project scene and settings.");
            ProjectSetup.RunAll();
        }

        var scenes = new[] { ProjectSetup.ScenePath };
        var options = new BuildPlayerOptions
        {
            scenes = scenes,
            locationPathName = Path.Combine(outDir, ExeName),
            target = BuildTarget.StandaloneWindows64,
            options = BuildOptions.None,
        };

        BuildReport report = BuildPipeline.BuildPlayer(options);
        BuildSummary s = report.summary;
        Debug.Log(string.Format("[Build] {0} - {1:0.0} MB - {2} errors, {3} warnings\n{4}",
            s.result, s.totalSize / 1048576.0, s.totalErrors, s.totalWarnings, s.outputPath));

        if (s.result != BuildResult.Succeeded)
        {
            if (Application.isBatchMode) EditorApplication.Exit(1);
            return;
        }

        // The post-build step below does this too, but Unity 2023.1 did not run that callback in
        // this project (0.2 and 0.3 were built without the dumps or the CustomNames folder), so
        // the menu and CLI builds copy here as well and do not depend on it. Running it twice is
        // harmless: every file is copied with overwrite.
        CopyPlayerSideFiles(Path.Combine(outDir, ExeName));

        if (Application.isBatchMode) EditorApplication.Exit(0);
    }

    [MenuItem("Tools/Telltale Format Manipulator/Open Build Folder")]
    public static void OpenBuildFolder()
    {
        string root = Directory.GetParent(Application.dataPath).FullName;
        string outDir = Path.Combine(root, OutputDir);
        if (Directory.Exists(outDir)) EditorUtility.RevealInFinder(outDir);
    }

    // The archive name dumps are read from disk at runtime, so they have to sit next to the
    // player. A player only ships StreamingAssets as loose files, and the dumps intentionally do
    // not live there in the project, so every build copies them into
    // <exe>_Data/StreamingAssets/Names.
    const string NameDumpSource = "Assets/Resources/Names";

    /// <summary>
    /// Everything the player needs beside the .exe: the archive name dumps and an empty
    /// CustomNames folder. Safe to call more than once for the same build. Each part reports its
    /// own failure, so one going wrong does not silently skip the other.
    /// </summary>
    public static void CopyPlayerSideFiles(string exePath)
    {
        if (string.IsNullOrEmpty(exePath)) return;
        CopyNameDumps(exePath);
        WriteCustomNamesFolder(exePath);
    }

    /// <summary>
    /// Copies <see cref="NameDumpSource"/> into &lt;exe&gt;_Data/StreamingAssets/Names, keeping the
    /// folder structure. Returns how many files were copied, or -1 when it failed.
    /// </summary>
    static int CopyNameDumps(string exePath)
    {
        if (string.IsNullOrEmpty(exePath)) return -1;
        try
        {
            // A relative path would land the copy in the editor's working directory.
            exePath = Path.GetFullPath(exePath);

            string root = Directory.GetParent(Application.dataPath).FullName;
            string src = Path.Combine(root, NameDumpSource);
            if (!Directory.Exists(src))
            {
                Debug.LogError("[Build] No name dumps at " + src
                               + "; the built player will show file references as hashes.");
                return -1;
            }

            string dataDir = Path.Combine(Path.GetDirectoryName(exePath),
                Path.GetFileNameWithoutExtension(exePath) + "_Data");
            string dst = Path.Combine(Path.Combine(dataDir, "StreamingAssets"), "Names");

            string[] files = Directory.GetFiles(src, "*.bin", SearchOption.AllDirectories);
            int copied = 0;
            for (int i = 0; i < files.Length; i++)
            {
                string rel = files[i].Substring(src.Length).TrimStart('\\', '/');
                string target = Path.Combine(dst, rel);
                Directory.CreateDirectory(Path.GetDirectoryName(target));
                File.Copy(files[i], target, true);
                copied++;
            }

            if (copied == 0)
                Debug.LogError("[Build] Found no *.bin name dumps under " + src
                               + "; the built player will show file references as hashes.");
            else
                Debug.Log("[Build] Copied " + copied + " name dumps to " + dst);
            return copied;
        }
        catch (Exception e)
        {
            Debug.LogError("[Build] Copying the name dumps failed: " + e);
            return -1;
        }
    }

    /// <summary>
    /// Every player ships a CustomNames folder next to the .exe holding only an empty
    /// custom_names.txt, so users have a place for their own names from the first run. It is
    /// written fresh on each build; names added while testing in the editor are not shipped.
    /// (The app also recreates the folder at startup if it is missing.)
    /// </summary>
    public static void WriteCustomNamesFolder(string exePath)
    {
        if (string.IsNullOrEmpty(exePath)) return;
        try
        {
            exePath = Path.GetFullPath(exePath);
            string dir = Path.Combine(Path.GetDirectoryName(exePath), TFM.Core.CustomNameStore.FolderName);
            if (Directory.Exists(dir)) Directory.Delete(dir, true);
            Directory.CreateDirectory(dir);
            File.WriteAllText(Path.Combine(dir, TFM.Core.CustomNameStore.DefaultFileName), "", new System.Text.UTF8Encoding(false));
            Debug.Log("[Build] Wrote an empty " + TFM.Core.CustomNameStore.FolderName + "/"
                      + TFM.Core.CustomNameStore.DefaultFileName + " next to " + Path.GetFileName(exePath));
        }
        catch (Exception e)
        {
            Debug.LogError("[Build] Writing the " + TFM.Core.CustomNameStore.FolderName
                           + " folder failed: " + e);
        }
    }
}

/// <summary>
/// Copies the name dumps after any build, including File > Build, which does not go through
/// <see cref="BuildScript.BuildWindows64"/>. Public and top level on purpose: as a private class
/// nested inside BuildScript, Unity 2023.1 never ran it in this project (0.2 and 0.3 shipped
/// without the dumps), while Unity 6 did. BuildWindows64 calls the same code itself as a second
/// safeguard, so a release build only goes without names if both paths fail - and then with an
/// error in the console, not silently.
/// </summary>
[UnityEngine.Scripting.Preserve]
public class CopyNameDumpsStep : UnityEditor.Build.IPostprocessBuildWithReport
{
    public int callbackOrder { get { return 0; } }

    public void OnPostprocessBuild(BuildReport report)
    {
        string exePath = report.summary.outputPath;
        Debug.Log("[Build] Post-build step (" + report.summary.result + ") for '" + exePath + "'");
        if (report.summary.result != BuildResult.Succeeded) return;
        if (string.IsNullOrEmpty(exePath))
        {
            Debug.LogError("[Build] The build report has no output path, so the name dumps and the "
                           + TFM.Core.CustomNameStore.FolderName + " folder were not copied.");
            return;
        }
        BuildScript.CopyPlayerSideFiles(exePath);
    }
}
