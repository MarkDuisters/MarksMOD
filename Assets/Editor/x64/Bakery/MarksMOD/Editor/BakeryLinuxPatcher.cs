#if UNITY_EDITOR
using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using UnityEditor;
using UnityEngine;

public static class BakeryLinuxPatcher
{
    public const int PatchVersion = 20;

    static readonly string[] Targets =
    {
        "BakeryEditorAssembly.asmdef",
        "ftConvertSH.cs",
        "ftDetectSettings.cs",
        "ftUpdater.cs",
        "ftBuildGraphics.cs",
        "ftRenderLightmap.cs",
        "ftClearCache.cs"
    };

    static readonly string[] LegacyTargets =
    {
        "ftModelPostProcessor.cs"
    };

    static readonly string[] PluginShims =
    {
        "libbakery_glue.so",
        "libfrender.so",
        "libxatlasLib.so",
        "libxatlasLib_wine.so",
        "libsimpleProgressBar.so",
        "libhalffloat2vb.so",
        "libuvrepack.so",
        "libuser32.so"
    };

    public static IReadOnlyList<string> PatchTargets
    {
        get { return Targets; }
    }

    public class PatchResult
    {
        public bool Success;
        public bool Changed;
        public readonly List<string> Messages = new List<string>();
        public readonly List<string> Errors = new List<string>();
    }

    public static string ScriptsDirectory
    {
        get { return Path.Combine(BakeryToolPaths.PayloadDirectory, "scripts"); }
    }

    public static string BackupDirectory
    {
        get { return Path.Combine(BakeryToolPaths.NativeDirectory, "backup~"); }
    }

    public static bool IsPatched
    {
        get
        {
            foreach (var name in Targets)
            {
                string path = Path.Combine(ScriptsDirectory, name);
                if (!File.Exists(path)) return false;
                if (!BakeryLinuxPatchRules.IsFilePatched(name, File.ReadAllText(path))) return false;
            }
            return true;
        }
    }

    [InitializeOnLoadMethod]
    static void RegisterUpdateHook()
    {
        BakeryUpdateHost.StagePatcher = PatchStagedTree;
        BakeryUpdateHost.UpdateApplied = PublishUpdateBackups;
    }

    // Refreshes Native/backup~ with the pristine files captured while staging the update, so a
    // later Restore Bakery restores the version that was actually installed. Older backups for
    // the same target are removed so the latest backup is unambiguous.
    static void PublishUpdateBackups(string stagedBackupDirectory)
    {
        if (string.IsNullOrEmpty(stagedBackupDirectory) || !Directory.Exists(stagedBackupDirectory)) return;

        Directory.CreateDirectory(BackupDirectory);
        string stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss");

        foreach (var name in Targets)
        {
            string[] backups = Directory.GetFiles(stagedBackupDirectory, name + ".*.bak");
            if (backups.Length == 0) continue;
            Array.Sort(backups, StringComparer.Ordinal);

            string destination = Path.Combine(BackupDirectory, name + "." + stamp + ".bak");
            File.Copy(backups[backups.Length - 1], destination, true);

            foreach (var old in Directory.GetFiles(BackupDirectory, name + ".*.bak"))
            {
                if (!string.Equals(old, destination, StringComparison.Ordinal)) File.Delete(old);
            }
        }
    }

    // Patches a downloaded Bakery tree before it is merged into the project. Missing targets are
    // skipped on purpose: a target that is not in the update keeps its already patched copy in the
    // project. Any rule that no longer matches upstream code is reported as an error.
    static List<string> PatchStagedTree(string scriptsDirectory, string backupDirectory)
    {
        var errors = new List<string>();
        NormalizeAsmdefTemplate(scriptsDirectory);
        NormalizeLegacyFixPosPtx(scriptsDirectory, errors.Add);

        foreach (var name in Targets)
        {
            string path = Path.Combine(scriptsDirectory, name);
            if (!File.Exists(path)) continue;

            string original;
            try
            {
                original = File.ReadAllText(path);
            }
            catch (Exception e)
            {
                errors.Add(name + ": " + e.Message);
                continue;
            }

            if (BakeryLinuxPatchRules.IsFilePatched(name, original)) continue;

            var file = new BakeryLinuxPatchFile(name, original);
            try
            {
                BakeryLinuxPatchRules.Apply(name, file);
            }
            catch (Exception e)
            {
                errors.Add(name + ": " + e.Message);
                continue;
            }

            if (file.Errors.Count > 0)
            {
                foreach (var error in file.Errors) errors.Add(name + ": " + error);
                continue;
            }

            if (file.Text == original) continue;

            try
            {
                Directory.CreateDirectory(backupDirectory);
                string backup = Path.Combine(backupDirectory, name + "." + DateTime.Now.ToString("yyyyMMdd-HHmmss") + ".bak");
                File.Copy(path, backup, true);
                File.WriteAllText(path, file.Text, new UTF8Encoding(false));
            }
            catch (Exception e)
            {
                errors.Add(name + ": " + e.Message);
            }
        }

        return errors.Count > 0 ? errors : null;
    }

    // Bakery ships BakeryEditorAssembly_asmdef.txt and copies it over BakeryEditorAssembly.asmdef
    // from ftDefine on editor load. Doing that here means Unity compiles the modern asmdef (with
    // MarksMOD.Core in it) on the first reload instead of compiling a stale one first.
    public static void NormalizeAsmdefTemplate(string scriptsDirectory)
    {
        try
        {
            string template = Path.Combine(scriptsDirectory, "BakeryEditorAssembly_asmdef.txt");
            if (!File.Exists(template)) return;

            string target = Path.Combine(scriptsDirectory, "BakeryEditorAssembly.asmdef");
            File.Copy(template, target, true);
            File.Delete(template);
        }
        catch
        {
        }
    }

    const string LegacyPtxCapital = "fixPos3DLegacy.ptx";
    const string LegacyPtxLower = "fixPos3Dlegacy.ptx";

    // Upstream 1.986 ships fixPos3Dlegacy.ptx (lowercase l) while its own ftraceRTX9.exe still
    // requests fixPos3DLegacy.ptx. 1.985 and newer are canonicalised to the capital-L name that
    // the binary opens; earlier versions keep the lowercase name. Any duplicate is removed so
    // Unity does not warn about case-only collisions.
    public static bool NormalizeLegacyFixPosPtx(string scriptsDirectory, Action<string> onError)
    {
        try
        {
            if (string.IsNullOrEmpty(scriptsDirectory)) return false;

            string version = ReadBakeryVersion(scriptsDirectory);
            if (string.IsNullOrEmpty(version)) return false;

            bool capital = IsBakeryVersionAtLeast(version, 1, 985);
            string expectedName = capital ? LegacyPtxCapital : LegacyPtxLower;
            string otherName = capital ? LegacyPtxLower : LegacyPtxCapital;

            string scripts = scriptsDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            string folder = Path.GetDirectoryName(scripts);
            if (string.IsNullOrEmpty(folder) || !Directory.Exists(folder)) return false;

            string expected = Path.Combine(folder, expectedName);
            string other = Path.Combine(folder, otherName);
            bool hasExpected = File.Exists(expected);
            bool hasOther = File.Exists(other);
            if (!hasExpected && !hasOther) return false;

            bool changed = false;
            if (!hasExpected)
            {
                File.Move(other, expected);
                changed = true;
            }
            else if (hasOther)
            {
                // Both spellings exist (usually an older 1.985 file plus the newer update):
                // keep whichever copy was written last, under the canonical name.
                if (File.GetLastWriteTimeUtc(other) > File.GetLastWriteTimeUtc(expected))
                {
                    File.Copy(other, expected, true);
                }
                File.Delete(other);
                changed = true;
            }

            string expectedMeta = expected + ".meta";
            string otherMeta = other + ".meta";
            if (File.Exists(otherMeta))
            {
                if (!File.Exists(expectedMeta)) File.Move(otherMeta, expectedMeta);
                else File.Delete(otherMeta);
                changed = true;
            }

            return changed;
        }
        catch (Exception e)
        {
            if (onError != null) onError(LegacyPtxCapital + ": " + e.Message);
            return false;
        }
    }

    static string ReadBakeryVersion(string scriptsDirectory)
    {
        try
        {
            string path = Path.Combine(scriptsDirectory, "ftRenderLightmap.cs");
            if (!File.Exists(path)) return null;
            var match = Regex.Match(File.ReadAllText(path), @"Version\s+([0-9]+(?:\.[0-9]+)+)");
            return match.Success ? match.Groups[1].Value : null;
        }
        catch
        {
            return null;
        }
    }

    static bool IsBakeryVersionAtLeast(string version, int major, int minor)
    {
        var parts = version.Split('.');
        int valueMajor = 0, valueMinor = 0;
        if (parts.Length > 0) int.TryParse(parts[0], out valueMajor);
        if (parts.Length > 1) int.TryParse(parts[1], out valueMinor);
        return valueMajor > major || (valueMajor == major && valueMinor >= minor);
    }

    public static PatchResult Apply()
    {
        return ApplyTo(ScriptsDirectory, BackupDirectory);
    }

    public static PatchResult ApplyTo(string scriptsDirectory, string backupDirectory)
    {
        var result = new PatchResult();
        if (!Directory.Exists(scriptsDirectory))
        {
            result.Errors.Add("Bakery scripts directory not found: " + scriptsDirectory);
            return result;
        }

        NormalizeAsmdefTemplate(scriptsDirectory);
        if (NormalizeLegacyFixPosPtx(scriptsDirectory, result.Errors.Add)) result.Changed = true;

        var pending = new List<KeyValuePair<string, string>>();

        foreach (var name in Targets)
        {
            string path = Path.Combine(scriptsDirectory, name);
            if (!File.Exists(path))
            {
                result.Errors.Add(name + ": file not found");
                continue;
            }

            string original;
            try
            {
                original = File.ReadAllText(path);
            }
            catch (Exception e)
            {
                result.Errors.Add(name + ": " + e.Message);
                continue;
            }

            if (BakeryLinuxPatchRules.IsFilePatched(name, original))
            {
                result.Messages.Add(name + ": already patched");
                continue;
            }

            var file = new BakeryLinuxPatchFile(name, original);
            try
            {
                BakeryLinuxPatchRules.Apply(name, file);
            }
            catch (Exception e)
            {
                result.Errors.Add(name + ": " + e.Message);
                continue;
            }

            if (file.Errors.Count > 0)
            {
                foreach (var error in file.Errors) result.Errors.Add(name + ": " + error);
                continue;
            }

            if (file.Text == original)
            {
                result.Messages.Add(name + ": no changes");
                continue;
            }

            foreach (var note in file.Notes) result.Messages.Add(name + ": " + note);
            pending.Add(new KeyValuePair<string, string>(path, file.Text));
        }

        if (result.Errors.Count > 0)
        {
            result.Success = false;
            return result;
        }

        foreach (var pair in pending)
        {
            try
            {
                Directory.CreateDirectory(backupDirectory);
                string backup = Path.Combine(backupDirectory, Path.GetFileName(pair.Key) + "." + DateTime.Now.ToString("yyyyMMdd-HHmmss") + ".bak");
                File.Copy(pair.Key, backup, true);
                File.WriteAllText(pair.Key, pair.Value, new UTF8Encoding(false));
                result.Changed = true;
            }
            catch (Exception e)
            {
                result.Errors.Add(Path.GetFileName(pair.Key) + ": " + e.Message);
            }
        }

        if (result.Errors.Count == 0 && result.Changed && IsInsideProject(scriptsDirectory))
        {
            AssetDatabase.Refresh(ImportAssetOptions.ForceUpdate);
            AssetDatabase.SaveAssets();
        }

        result.Success = result.Errors.Count == 0;
        return result;
    }

    public static PatchResult Restore()
    {
        return RestoreFrom(ScriptsDirectory, BackupDirectory, true);
    }

    public static PatchResult RestoreAndRemoveMod()
    {
        var result = new PatchResult();

        if (BakeryLinuxSetup.IsRunning)
        {
            result.Errors.Add("Wine setup is running; cancel it before removing MarksMOD.");
            return result;
        }
        if (BakeryLinuxProbeRunner.Running)
        {
            result.Errors.Add("The bridge test is running; wait for it to finish before removing MarksMOD.");
            return result;
        }
        if (BakeryProgress.IsShown)
        {
            result.Errors.Add("A bake is in progress; wait for it to finish before removing MarksMOD.");
            return result;
        }

        bool hasBackups = false;
        try
        {
            hasBackups = Directory.Exists(BackupDirectory) &&
                Directory.GetFiles(BackupDirectory, "*.bak").Length > 0;
        }
        catch { }

        if (hasBackups)
        {
            result = RestoreFrom(ScriptsDirectory, BackupDirectory, false);
            if (!result.Success) return result;
        }
        else if (AnyPatchApplied())
        {
            result.Errors.Add("No patch backups found; cannot safely restore the patched Bakery files.");
            return result;
        }
        else
        {
            result.Messages.Add("No patch backups found; Bakery appears unpatched.");
        }

        if (Application.platform == RuntimePlatform.LinuxEditor)
        {
            BakeryWineHost.Stop();

            if (BakeryWineHost.IsListening())
            {
                result.Messages.Add("Wine host is still listening; left the Wine prefix in place: " +
                    BakeryLinuxSetup.PrefixPath);
            }
            else
            {
                string prefix = BakeryLinuxSetup.PrefixPath;
                if (!Directory.Exists(prefix))
                {
                    result.Messages.Add("Wine prefix already absent: " + prefix);
                }
                else
                {
                    string error;
                    if (BakeryLinuxSetup.RemoveWinePrefix(out error))
                    {
                        result.Messages.Add("Removed Wine prefix: " + prefix);
                        result.Changed = true;
                    }
                    else
                    {
                        result.Messages.Add("Left Wine prefix in place: " + prefix + " (" + error + ")");
                    }
                }
            }
        }

        RemovePluginShims(result);

        string modAssetPath = BakeryToolPaths.ToAssetPath(BakeryToolPaths.MarksModDirectory);
        try
        {
            if (AssetDatabase.IsValidFolder(modAssetPath))
            {
                if (AssetDatabase.DeleteAsset(modAssetPath))
                {
                    result.Messages.Add("Removed " + modAssetPath);
                    result.Changed = true;
                }
                else
                {
                    result.Errors.Add("Could not delete " + modAssetPath);
                }
            }
            else
            {
                result.Messages.Add("MarksMOD folder not found: " + modAssetPath);
            }
        }
        catch (Exception e)
        {
            result.Errors.Add("Could not delete " + modAssetPath + ": " + e.Message);
        }

        try
        {
            AssetDatabase.Refresh(ImportAssetOptions.ForceUpdate);
        }
        catch { }

        result.Success = result.Errors.Count == 0;
        return result;
    }

    static bool AnyPatchApplied()
    {
        foreach (var name in Targets)
        {
            string path = Path.Combine(ScriptsDirectory, name);
            if (!File.Exists(path)) continue;

            try
            {
                if (BakeryLinuxPatchRules.IsFilePatched(name, File.ReadAllText(path))) return true;
            }
            catch
            {
                return true;
            }
        }

        return false;
    }

    static void RemovePluginShims(PatchResult result)
    {
        string directory = BakeryToolPaths.LibrariesDirectory;
        if (string.IsNullOrEmpty(directory) || !Directory.Exists(directory))
        {
            result.Messages.Add("Plugin shim directory not found: " + directory);
            return;
        }

        foreach (var name in PluginShims)
        {
            string path = Path.Combine(directory, name);
            string meta = path + ".meta";
            try
            {
                bool removed = false;
                if (File.Exists(path))
                {
                    File.Delete(path);
                    removed = true;
                }
                if (File.Exists(meta))
                {
                    File.Delete(meta);
                    removed = true;
                }

                if (removed)
                {
                    result.Messages.Add("Removed plugin shim: " + name);
                    result.Changed = true;
                }
            }
            catch (Exception e)
            {
                result.Errors.Add("Could not remove " + name + ": " + e.Message);
            }
        }
    }

    public static PatchResult RestoreFrom(string scriptsDirectory, string backupDirectory, bool refresh = true)
    {
        var result = new PatchResult();
        if (!Directory.Exists(backupDirectory))
        {
            result.Errors.Add("No patch backups found: " + backupDirectory);
            return result;
        }

        var restoreTargets = new List<string>(Targets);
        restoreTargets.AddRange(LegacyTargets);

        foreach (var name in restoreTargets)
        {
            string[] backups = Directory.GetFiles(backupDirectory, name + ".*.bak");
            if (backups.Length == 0)
            {
                if (Array.IndexOf(LegacyTargets, name) >= 0)
                {
                    result.Messages.Add(name + ": no backup; skipped");
                    continue;
                }
                result.Errors.Add(name + ": no backup");
                continue;
            }

            Array.Sort(backups, StringComparer.Ordinal);
            string latest = backups[backups.Length - 1];
            try
            {
                File.Copy(latest, Path.Combine(scriptsDirectory, name), true);
                result.Messages.Add(name + ": restored from " + Path.GetFileName(latest));
                result.Changed = true;
            }
            catch (Exception e)
            {
                result.Errors.Add(name + ": " + e.Message);
            }
        }

        if (refresh && result.Errors.Count == 0 && result.Changed && IsInsideProject(scriptsDirectory))
        {
            AssetDatabase.Refresh(ImportAssetOptions.ForceUpdate);
            AssetDatabase.SaveAssets();
        }

        result.Success = result.Errors.Count == 0;
        return result;
    }

    static bool IsInsideProject(string directory)
    {
        string root = Path.GetDirectoryName(Application.dataPath);
        string full = Path.GetFullPath(directory);
        return full.StartsWith(Path.GetFullPath(root) + Path.DirectorySeparatorChar, StringComparison.Ordinal);
    }
}
#endif
