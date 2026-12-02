using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

using CUE4Parse.UE4.Versions;

namespace Mirror.Resources.Framework.Base;

/* A build that was cooked without packaging keeps its content as loose files, laid out the way a pak
 * would mount them: <Install>/<Project>/<Project>.uproject, <Install>/<Project>/Content/... and
 * <Install>/Engine/Content/... beside it. Read from <Install>, every file's path is the one the paks
 * would have given it, so nothing past registering them needs to know they were never packed.
 *
 * A folder holding containers is never treated this way: its build is packed, and the few loose
 * files lying around it are not the content. */
public static class LooseContent
{
    private static readonly EnumerationOptions TopLevel = new() { IgnoreInaccessible = true };
    private static readonly EnumerationOptions Recursive = new() { IgnoreInaccessible = true, RecurseSubdirectories = true };

    /* Whether a folder holds packed content of its own */
    public static bool HasContainers(string directory) =>
        Directory.Exists(directory) &&
        Directory.EnumerateFiles(directory, "*.*", TopLevel).Any(file =>
            file.EndsWith(".pak", StringComparison.OrdinalIgnoreCase) ||
            file.EndsWith(".sig", StringComparison.OrdinalIgnoreCase) ||
            file.EndsWith(".ucas", StringComparison.OrdinalIgnoreCase) ||
            file.EndsWith(".utoc", StringComparison.OrdinalIgnoreCase));

    /* The install folder loose content is read from, for a folder that is the install itself, the
     * project folder, its Content folder or anywhere below that. Null when the folder is packed or
     * no cooked project is found around it. */
    public static DirectoryInfo? FindRoot(string directory)
    {
        if (string.IsNullOrEmpty(directory) || !Directory.Exists(directory) || HasContainers(directory)) return null;

        var chosen = new DirectoryInfo(directory);

        /* The install folder: one of its children is the project */
        foreach (var child in SafeDirectories(chosen))
        {
            if (IsProjectFolder(child)) return chosen;
        }

        /* The project folder, or somewhere inside it. Only ancestors are asked, never their other
         * children, so pointing at a game never sends this walking through its neighbours. */
        for (var at = chosen; at is not null; at = at.Parent)
        {
            if (IsProjectFolder(at)) return at.Parent ?? at;
        }

        return null;
    }

    /* The project folder in an install root, which holds <Name>.uproject or failing that is the
     * folder with cooked content in it that is not the engine's */
    public static DirectoryInfo? FindProjectFolder(DirectoryInfo root) =>
        SafeDirectories(root).FirstOrDefault(IsProjectFolder);

    /* A cooked project folder: a .uproject beside a Content folder with packages in it */
    private static bool IsProjectFolder(DirectoryInfo folder)
    {
        if (folder.Name.Equals("Engine", StringComparison.OrdinalIgnoreCase)) return false;

        var content = Path.Combine(folder.FullName, "Content");
        if (!Directory.Exists(content)) return false;

        bool hasProject;
        try
        {
            hasProject = Directory.EnumerateFiles(folder.FullName, "*.uproject", TopLevel).Any();
        }
        catch (Exception)
        {
            return false;
        }

        return hasProject && HasPackages(content);
    }

    private static bool HasPackages(string directory)
    {
        try
        {
            return Directory.EnumerateFiles(directory, "*.*", Recursive).Any(file =>
                file.EndsWith(".uasset", StringComparison.OrdinalIgnoreCase) ||
                file.EndsWith(".umap", StringComparison.OrdinalIgnoreCase));
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static DirectoryInfo[] SafeDirectories(DirectoryInfo folder)
    {
        try
        {
            return folder.GetDirectories("*", TopLevel);
        }
        catch (Exception)
        {
            return [];
        }
    }

    /* The engine a loose build was cooked with, read off its executable. Every build carries the
     * branch it was made from as "++UE4+Release-4.20" (or ++UE5+Release-5.x), as plain and as wide
     * text. A loose package is unversioned, so this is what says how to read it. */
    public static bool TryReadEngineVersion(DirectoryInfo root, out EGame game)
    {
        game = default;

        var project = FindProjectFolder(root);
        if (project is null) return false;

        var binaries = Path.Combine(project.FullName, "Binaries");
        if (!Directory.Exists(binaries)) return false;

        var executables = Directory.EnumerateFiles(binaries, "*.exe", Recursive)
            .OrderByDescending(file => Path.GetFileName(file).Contains("Shipping", StringComparison.OrdinalIgnoreCase))
            .ToArray();

        var branch = new Regex(@"\+\+UE([45])\+Release-\1\.(\d+)", RegexOptions.CultureInvariant);

        foreach (var executable in executables)
        {
            byte[] bytes;
            try
            {
                bytes = File.ReadAllBytes(executable);
            }
            catch (Exception)
            {
                continue;
            }

            foreach (var text in new[] { Encoding.Latin1.GetString(bytes), Encoding.Unicode.GetString(bytes) })
            {
                var match = branch.Match(text);
                if (!match.Success) continue;

                if (Enum.TryParse($"GAME_UE{match.Groups[1].Value}_{match.Groups[2].Value}", out game)) return true;
            }
        }

        return false;
    }
}
