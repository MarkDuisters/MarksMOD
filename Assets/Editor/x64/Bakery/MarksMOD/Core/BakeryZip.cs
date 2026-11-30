#if UNITY_EDITOR
using System;
using System.IO;
using System.IO.Compression;

// Managed replacement for frender.dll's ExtractZIP, used by Bakery's updater on Linux.
// Mirrors the native contract: 0 = ok, 1 = zip unreadable, 2 = empty zip,
// 3 = an entry failed to extract, 4 = an output file could not be written.
public static class BakeryZip
{
    const int BufferSize = 81920;

    public static int Extract(string zipFilename, int skipInnerFolders, string onlyFolder, string outPath)
    {
        if (string.IsNullOrEmpty(zipFilename)) return 1;
        if (string.IsNullOrEmpty(outPath)) return 1;
        if (skipInnerFolders < 0) skipInnerFolders = 0;

        string filter = onlyFolder ?? string.Empty;
        string outRoot;

        try
        {
            outRoot = Path.GetFullPath(outPath);
        }
        catch
        {
            return 4;
        }

        FileStream stream;
        try
        {
            stream = File.OpenRead(Path.GetFullPath(zipFilename));
        }
        catch
        {
            return 1;
        }

        ZipArchive archive;
        try
        {
            archive = new ZipArchive(stream, ZipArchiveMode.Read);
        }
        catch
        {
            stream.Dispose();
            return 1;
        }

        using (stream)
        using (archive)
        {
            int count;
            try
            {
                count = archive.Entries.Count;
            }
            catch
            {
                return 1;
            }

            if (count == 0) return 2;

            foreach (var entry in archive.Entries)
            {
                string name = entry.FullName.Replace('\\', '/');
                if (name.Length == 0) continue;
                if (name[name.Length - 1] == '/') continue;

                name = SkipComponents(name, skipInnerFolders);
                if (name.Length == 0) continue;

                if (filter.Length > 0)
                {
                    if (name.Length <= filter.Length) continue;
                    if (string.CompareOrdinal(name, 0, filter, 0, filter.Length) != 0) continue;
                    if (name[filter.Length] != '/') continue;
                    name = name.Substring(filter.Length + 1);
                    if (name.Length == 0) continue;
                }

                string destination;
                if (!TryResolveDestination(outRoot, name, out destination)) continue;

                FileStream output;
                try
                {
                    string directory = Path.GetDirectoryName(destination);
                    if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
                    output = new FileStream(destination, FileMode.Create, FileAccess.Write, FileShare.None);
                }
                catch
                {
                    return 4;
                }

                using (output)
                {
                    try
                    {
                        using (var source = entry.Open())
                        {
                            source.CopyTo(output, BufferSize);
                        }
                    }
                    catch
                    {
                        return 3;
                    }
                }
            }
        }

        return 0;
    }

    static string SkipComponents(string name, int skip)
    {
        int index = 0;
        for (int s = 0; s < skip; s++)
        {
            int slash = name.IndexOf('/', index);
            if (slash < 0) return string.Empty;
            index = slash + 1;
        }
        return name.Substring(index);
    }

    static bool TryResolveDestination(string root, string name, out string destination)
    {
        destination = null;

        var parts = name.Split('/');
        for (int i = 0; i < parts.Length; i++)
        {
            string part = parts[i];
            if (part.Length == 0) continue;
            if (part == "." || part == "..") return false;
            if (part.IndexOf('\0') >= 0) return false;
        }

        string full;
        try
        {
            full = Path.GetFullPath(Path.Combine(root, name));
        }
        catch
        {
            return false;
        }

        string prefix = root.EndsWith(Path.DirectorySeparatorChar.ToString(), StringComparison.Ordinal)
            ? root
            : root + Path.DirectorySeparatorChar;

        if (!full.StartsWith(prefix, StringComparison.Ordinal)) return false;

        destination = full;
        return true;
    }
}
#endif
