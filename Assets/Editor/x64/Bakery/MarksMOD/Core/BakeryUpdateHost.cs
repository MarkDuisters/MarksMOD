#if UNITY_EDITOR
using System;
using System.Collections.Generic;
using System.IO;
using UnityEditor;
using UnityEngine;

// Applies a downloaded Bakery patch on Linux. The staged cache is patched by MarksMOD.Editor
// before anything is written into the project, so a Bakery update that no longer matches the
// Linux patch rules is refused without touching the installed Bakery version.
public static class BakeryUpdateHost
{
    public delegate List<string> StagePatchHandler(string scriptsDirectory, string backupDirectory);

    public static StagePatchHandler StagePatcher;

    public delegate void UpdateAppliedHandler(string stagedBackupDirectory);

    public static UpdateAppliedHandler UpdateApplied;

    public static bool IsSupported
    {
        get { return Application.platform == RuntimePlatform.LinuxEditor; }
    }

    public static bool IsReady
    {
        get { return IsSupported && StagePatcher != null; }
    }

    static readonly string[] PatchTargets =
    {
        "ftUpdater.cs",
        "ftRenderLightmap.cs",
        "ftBuildGraphics.cs",
        "ftDetectSettings.cs",
        "ftConvertSH.cs",
        "ftClearCache.cs",
        "BakeryEditorAssembly.asmdef"
    };

    static readonly string[] VersionItems =
    {
        "bakery-csharp",
        "bakery-compiled",
        "bakery-rtpreview-csharp"
    };

    const string ModFolderName = "MarksMOD";

    public static bool TryApply(string cachePath, string runtimePath, string editorPath)
    {
        if (!IsSupported) return false;
        if (string.IsNullOrEmpty(cachePath)) return false;
        if (!Directory.Exists(cachePath)) return true;

        if (!EditorUtility.DisplayDialog("Bakery / MarksMOD", "Bakery patch was downloaded. Apply patch?", "Yes", "No"))
        {
            DeleteCache(cachePath);
            return true;
        }

        if (StagePatcher == null)
        {
            Refuse(cachePath, "MarksMOD's patch rules are not loaded, so the update was not applied.\n\n" +
                "Open Bakery/MarksMOD/Setup Wizard, press PATCH!, then run Check for patches again.");
            return true;
        }

        string stagedRuntime = Path.Combine(cachePath, "Runtime");
        string stagedEditor = Path.Combine(cachePath, "Editor");
        if (!Directory.Exists(stagedRuntime) && !Directory.Exists(stagedEditor))
        {
            Refuse(cachePath, "The downloaded patch is empty.");
            return true;
        }

        if (ContainsBakeryScripts(stagedEditor))
        {
            string scriptsDirectory = FindScriptsDirectory(stagedEditor);
            if (scriptsDirectory == null)
            {
                Refuse(cachePath, "The downloaded patch contains Bakery scripts in an unexpected layout.\n\n" +
                    "Nothing was changed. Install the update through the package manager instead.");
                return true;
            }

            var errors = new List<string>();
            try
            {
                var staged = StagePatcher(scriptsDirectory, Path.Combine(cachePath, "backup"));
                if (staged != null) errors.AddRange(staged);
            }
            catch (Exception e)
            {
                errors.Add(e.Message);
            }

            if (errors.Count > 0)
            {
                Refuse(cachePath, "This Bakery update does not match the Linux patch rules, so it was not applied.\n\n" +
                    string.Join("\n", errors.ToArray()) + "\n\n" +
                    "Your current Bakery version was left untouched and still works. Install the update " +
                    "through the package manager, or wait for a MarksMOD update.");
                return true;
            }
        }

        if (Application.platform == RuntimePlatform.LinuxEditor) BakeryWineHost.Stop();

        string mergeError;
        if (!Merge(cachePath, stagedRuntime, runtimePath, stagedEditor, editorPath, out mergeError))
        {
            Refuse(cachePath, mergeError);
            return true;
        }

        try
        {
            if (UpdateApplied != null) UpdateApplied(Path.Combine(cachePath, "backup"));
        }
        catch (Exception e)
        {
            Debug.LogWarning("[Bakery MarksMOD] Could not refresh patch backups: " + e.Message);
        }

        CopyVersionMarkers();
        DeleteCache(cachePath);
        AssetDatabase.Refresh(ImportAssetOptions.ForceUpdate);
        AssetDatabase.SaveAssets();

        Debug.Log("[Bakery MarksMOD] Bakery patch applied from " + cachePath + ".");
        EditorUtility.DisplayDialog("Bakery / MarksMOD", "Bakery patch applied.\n\nUnity will reload the updated scripts.", "OK");
        return true;
    }

    static bool ContainsBakeryScripts(string stagedEditor)
    {
        if (!Directory.Exists(stagedEditor)) return false;
        try
        {
            foreach (var file in Directory.GetFiles(stagedEditor, "*.cs", SearchOption.AllDirectories))
            {
                string name = Path.GetFileName(file);
                if (Array.IndexOf(PatchTargets, name) >= 0) return true;
            }
            foreach (var file in Directory.GetFiles(stagedEditor, "*.asmdef", SearchOption.AllDirectories))
            {
                if (Path.GetFileName(file) == "BakeryEditorAssembly.asmdef") return true;
            }
        }
        catch { }
        return false;
    }

    static string FindScriptsDirectory(string stagedEditor)
    {
        if (!Directory.Exists(stagedEditor)) return null;
        try
        {
            foreach (var file in Directory.GetFiles(stagedEditor, "ftRenderLightmap.cs", SearchOption.AllDirectories))
            {
                return Path.GetDirectoryName(file);
            }
        }
        catch { }
        return null;
    }

    class MergeEntry
    {
        public string Destination;
        public string Backup;
        public bool Existed;
    }

    static bool Merge(string cachePath, string stagedRuntime, string runtimePath,
        string stagedEditor, string editorPath, out string error)
    {
        string backupRoot = Path.Combine(cachePath, "merge-backup");
        var entries = new List<MergeEntry>();

        try
        {
            int copied = 0;
            copied += MergeTree(stagedRuntime, runtimePath, backupRoot, entries);
            copied += MergeTree(stagedEditor, editorPath, backupRoot, entries);

            if (copied == 0 && CountFiles(stagedRuntime) + CountFiles(stagedEditor) > 0)
                throw new InvalidDataException("The downloaded patch contained no files that could be merged.");

            error = null;
            return true;
        }
        catch (Exception e)
        {
            Rollback(entries);
            error = "Applying the patch failed: " + e.Message + "\n\nThe previous Bakery files were restored.";
            return false;
        }
    }

    // ftLightmaps.GetRuntimePath()/GetEditorPath() end with a slash, so the trailing separator has
    // to be stripped before the destination prefix check or every file is silently skipped.
    static string TrimSeparators(string path)
    {
        string trimmed = path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        return trimmed.Length == 0 ? Path.DirectorySeparatorChar.ToString() : trimmed;
    }

    static int CountFiles(string directory)
    {
        if (!Directory.Exists(directory)) return 0;
        try
        {
            return Directory.GetFiles(directory, "*", SearchOption.AllDirectories).Length;
        }
        catch
        {
            return 0;
        }
    }

    static int MergeTree(string sourceRoot, string targetRoot, string backupRoot, List<MergeEntry> entries)
    {
        if (!Directory.Exists(sourceRoot) || string.IsNullOrEmpty(targetRoot)) return 0;

        string fullSource = TrimSeparators(Path.GetFullPath(sourceRoot));
        string fullTarget = TrimSeparators(Path.GetFullPath(targetRoot));
        int copied = 0;

        foreach (var source in Directory.GetFiles(fullSource, "*", SearchOption.AllDirectories))
        {
            string relative = source.Substring(fullSource.Length).TrimStart(Path.DirectorySeparatorChar);
            if (IsModOwned(relative)) continue;

            string destination = Path.GetFullPath(Path.Combine(fullTarget, relative));
            if (!destination.StartsWith(fullTarget + Path.DirectorySeparatorChar, StringComparison.Ordinal)) continue;

            var entry = new MergeEntry
            {
                Destination = destination,
                Backup = Path.Combine(backupRoot, relative),
                Existed = File.Exists(destination)
            };

            if (entry.Existed)
            {
                if (IsMeta(relative)) EnsureMetaGuidMatches(source, destination);
                EnsureDirectory(Path.GetDirectoryName(entry.Backup));
                File.Copy(destination, entry.Backup, true);
            }

            entries.Add(entry);

            EnsureDirectory(Path.GetDirectoryName(destination));
            File.Copy(source, destination, true);
            copied++;
        }

        return copied;
    }

    static bool IsMeta(string relative)
    {
        return relative.EndsWith(".meta", StringComparison.OrdinalIgnoreCase);
    }

    // Upstream .meta files must keep their GUIDs; a repackaged zip with new GUIDs would break every
    // existing lightmap reference, so the update is refused instead.
    static void EnsureMetaGuidMatches(string staged, string existing)
    {
        string stagedGuid = ReadGuid(staged);
        string existingGuid = ReadGuid(existing);
        if (stagedGuid == null || existingGuid == null) return;
        if (string.Equals(stagedGuid, existingGuid, StringComparison.Ordinal)) return;

        throw new InvalidDataException(
            "The update changes the GUID of " + Path.GetFileNameWithoutExtension(existing) +
            " (" + existingGuid + " -> " + stagedGuid + ")");
    }

    static string ReadGuid(string metaPath)
    {
        try
        {
            foreach (var line in File.ReadAllLines(metaPath))
            {
                if (!line.StartsWith("guid:", StringComparison.Ordinal)) continue;
                return line.Substring(5).Trim();
            }
        }
        catch { }
        return null;
    }

    static bool IsModOwned(string relative)
    {
        string normalized = relative.Replace('\\', '/');
        return normalized == ModFolderName ||
            normalized.StartsWith(ModFolderName + "/", StringComparison.OrdinalIgnoreCase);
    }

    static void Rollback(List<MergeEntry> entries)
    {
        for (int i = entries.Count - 1; i >= 0; i--)
        {
            var entry = entries[i];
            try
            {
                if (entry.Existed)
                {
                    if (File.Exists(entry.Backup)) File.Copy(entry.Backup, entry.Destination, true);
                }
                else if (File.Exists(entry.Destination))
                {
                    File.Delete(entry.Destination);
                }
            }
            catch { }
        }
    }

    static void EnsureDirectory(string directory)
    {
        if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
    }

    static void CopyVersionMarkers()
    {
        string root = Directory.GetCurrentDirectory();
        foreach (var item in VersionItems)
        {
            try
            {
                string downloaded = Path.Combine(root, item + "-dver.txt");
                if (!File.Exists(downloaded)) continue;
                File.Copy(downloaded, Path.Combine(root, item + "-cver.txt"), true);
            }
            catch (Exception e)
            {
                Debug.LogWarning("[Bakery MarksMOD] Could not update the version marker for " + item + ": " + e.Message);
            }
        }
    }

    static void Refuse(string cachePath, string message)
    {
        string kept = PreserveCache(cachePath);
        if (!string.IsNullOrEmpty(kept))
        {
            message += "\n\nThe downloaded patch was kept for inspection:\n" + kept;
        }

        Debug.LogError("[Bakery MarksMOD] " + message.Replace("\n", " "));
        EditorUtility.DisplayDialog("Bakery / MarksMOD", message, "OK");
    }

    // A refused update is renamed instead of deleted so the downloaded files can be inspected.
    static string PreserveCache(string cachePath)
    {
        try
        {
            string failed = cachePath + ".failed";
            if (Directory.Exists(failed)) Directory.Delete(failed, true);
            if (Directory.Exists(cachePath)) Directory.Move(cachePath, failed);
            return failed;
        }
        catch (Exception e)
        {
            Debug.LogWarning("[Bakery MarksMOD] Could not keep " + cachePath + ": " + e.Message);
            return null;
        }
    }

    static void DeleteCache(string cachePath)
    {
        try
        {
            if (Directory.Exists(cachePath)) Directory.Delete(cachePath, true);
        }
        catch (Exception e)
        {
            Debug.LogWarning("[Bakery MarksMOD] Could not remove " + cachePath + ": " + e.Message);
        }
    }
}
#endif
