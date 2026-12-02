using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Threading;

using CUE4Parse.FileProvider;
using CUE4Parse.FileProvider.Objects;
using CUE4Parse.MappingsProvider;

using CUE4Parse.FileProvider.Vfs;
using CUE4Parse.UE4.Assets;
using CUE4Parse.UE4.Assets.Objects;
using CUE4Parse.UE4.IO.Objects;
using CUE4Parse.UE4.Pak.Objects;
using CUE4Parse.UE4.Readers;
using CUE4Parse.UE4.Versions;
using CUE4Parse.Utils;

namespace Mirror.Resources.Framework.Base;

public class BaseProvider : AbstractVfsFileProvider, IFileProvider
{
    private readonly AsyncLocal<ITypeMappingsProvider?> mappingsOverride = new();
    TypeMappings? IFileProvider.MappingsForGame => (mappingsOverride.Value ?? MappingsContainer)?.MappingsForGame;

    public IDisposable UseMappings(ITypeMappingsProvider? mappings)
    {
        var previous = mappingsOverride.Value;
        mappingsOverride.Value = mappings;
        return new MappingScope(() => mappingsOverride.Value = previous);
    }

    private sealed class MappingScope(Action restore) : IDisposable
    {
        public void Dispose() => restore();
    }

    /* A package asks for its mappings each time one of its exports is read, and only ever asks its
     * provider, so an override is seen by everything read on this flow while it is on, not only by the
     * package it was turned on for. A companion read with the editor's layout reaches for other
     * packages in the middle of being read (a material loads the textures it names), and those were
     * cooked: read with the editor's layout they come out wrong.
     *
     * So a package loaded while an override is on is given a provider of its own that always answers
     * with this one's cooked mappings and passes everything else straight through. The package the
     * override is meant for is loaded before it is turned on, so it keeps this provider and reads the
     * override. */
    private IVfsFileProvider? cookedView;

    private IVfsFileProvider CookedView => cookedView ??= CookedMappingsView.Create(this);

    public override IPackage LoadPackage(GameFile file)
    {
        if (mappingsOverride.Value is null) return base.LoadPackage(file);

        if (!file.IsUePackage) throw new ArgumentException("cannot load non-UE package", nameof(file));

        /* The same as the base, with the package owned by the view rather than by this provider */
        Files.FindPayloads(file, out var uexp, out var ubulks, out var uptnls);

        var uasset = file.CreateReader();
        var lazyUbulk = ubulks.Count > 0 ? new Func<FByteBulkDataHeader?, FArchive?>(header => ubulks[0].SafeCreateReader(header)) : null;
        var lazyUptnl = uptnls.Count > 0 ? new Func<FByteBulkDataHeader?, FArchive?>(header => uptnls[0].SafeCreateReader(header)) : null;

        return file switch
        {
            FPakEntry or OsGameFile => new Package(uasset, uexp?.CreateReader(), lazyUbulk, lazyUptnl, CookedView, UseLazyPackageSerialization),
            FIoStoreEntry ioStoreEntry => new IoPackage(uasset, ioStoreEntry.IoStoreReader.ContainerHeader, lazyUbulk, lazyUptnl, CookedView),
            _ => throw new NotImplementedException($"type {file.GetType()} is not supported")
        };
    }

    protected readonly DirectoryInfo WorkingDirectory;
    protected static readonly EnumerationOptions EnumerationOptions = new()
    {
        RecurseSubdirectories = true,
        IgnoreInaccessible = true
    };

    public BaseProvider(string directory, VersionContainer? version = null) : base(version, StringComparer.OrdinalIgnoreCase)
    {
        WorkingDirectory = new DirectoryInfo(directory);
        SkipReferencedTextures = true;
    }

    public override void Initialize()
    {
        if (!WorkingDirectory.Exists) throw new DirectoryNotFoundException($"Profile installation folder doesn't exist: {WorkingDirectory.FullName}");
        
        RegisterFiles(WorkingDirectory);
    }

    public string NormalizePath(string path)
    {
        if (string.IsNullOrEmpty(path)) return path;

        var candidate = path.Replace('\\', '/').TrimStart('/');
        var root = candidate.SubstringBefore('/');

        if (root.Length == 0 || !root.Equals(ProjectName, StringComparison.OrdinalIgnoreCase)) return path;

        var tree = candidate.SubstringAfter('/');
        if (tree.Length == 0) return path;

        /* The three the mount actually carries, and the ones FixPath itself treats as already placed */
        var next = tree.SubstringBefore('/');

        if (next.Equals("Content", StringComparison.OrdinalIgnoreCase) ||
            next.Equals("Config", StringComparison.OrdinalIgnoreCase) ||
            next.Equals("Plugins", StringComparison.OrdinalIgnoreCase)) return path;

        return string.Concat(root, "/Content/", tree);
    }

    /* Mount points for the plugins whose content the game ships but no plugin file names.
     *
     * A path like /Niagara/DynamicInputs/Helpers/MaskFloat is said against the plugin's mount, and
     * the provider only knows a mount from a .uplugin or a plugin manifest it found among the files.
     * Fortnite ships neither for engine plugins, so every /Niagara/, /Paper2D/ ... path fell through
     * to the game-feature guess (FortniteGame/Plugins/GameFeatures/<Name>/Content/), which is
     * nowhere, and came back not found while the package sat at Engine/Plugins/FX/Niagara/Content.
     *
     * The files say where each plugin's content is: <...>/Plugins/<...>/<Name>/Content/... So each
     * <Name> that has no mount yet gets the folder its content is in. A name more than one folder
     * claims goes to the project's copy before the engine's, and is left alone when that still
     * leaves more than one, rather than guessing. Returns how many were added. */
    public int AddUnnamedPluginMounts()
    {
        var candidates = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);

        foreach (var path in Files.Keys)
        {
            var plugins = path.IndexOf("/Plugins/", StringComparison.OrdinalIgnoreCase);
            if (plugins < 0) continue;

            var content = path.IndexOf("/Content/", plugins, StringComparison.OrdinalIgnoreCase);
            if (content < 0) continue;

            var directory = path[..content];
            var slash = directory.LastIndexOf('/');
            if (slash <= plugins) continue;

            var name = directory[(slash + 1)..];

            if (!candidates.TryGetValue(name, out var directories))
            {
                candidates[name] = directories = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            }

            directories.Add(directory);
        }

        var added = 0;

        foreach (var (name, directories) in candidates)
        {
            if (VirtualPaths.ContainsKey(name)) continue;

            var chosen = directories.Count == 1 ? directories.First() : null;

            if (chosen is null)
            {
                var project = directories.Where(directory => directory.StartsWith(ProjectName + "/", StringComparison.OrdinalIgnoreCase)).ToList();
                if (project.Count == 1) chosen = project[0];
            }

            if (chosen is null) continue;

            VirtualPaths[name] = chosen;
            added++;
        }

        return added;
    }

    /* How many loose files were registered, for a build cooked without packaging */
    public int LooseFilesRegistered { get; private set; }

    private void RegisterFiles(DirectoryInfo directory)
    {
        /* A build cooked without packaging has no containers to look for, and searching it for them
         * only turns up the browser's own .pak files under Engine/Binaries/ThirdParty */
        if (LooseContent.FindRoot(directory.FullName) is { } looseRoot)
        {
            RegisterLooseFiles(looseRoot);
            return;
        }

        /* Only the containers are opened. Anything else handed in here was opened and dropped, which
         * for a folder of loose content is one handle per file left for the collector. */
        foreach (var file in directory.EnumerateFiles("*.*", EnumerationOptions))
        {
            if (!IsContainer(file)) continue;

            RegisterVfs(file.FullName, [ file.OpenRead() ], it => new FStreamArchive(it, File.OpenRead(it), Versions));
        }
    }

    private static bool IsContainer(FileInfo file)
    {
        var extension = file.Extension.TrimStart('.');

        return extension.Equals("pak", StringComparison.OrdinalIgnoreCase) ||
               extension.Equals("upak", StringComparison.OrdinalIgnoreCase) ||
               extension.Equals("utoc", StringComparison.OrdinalIgnoreCase) ||
               extension.Equals("uondemandtoc", StringComparison.OrdinalIgnoreCase);
    }

    /* Every file of a kind the engine reads, at the path it has relative to the install, which is the
     * path a pak mounted at the install would have given it: <Project>/Content/..., Engine/Content/...
     * The .uproject goes in as well, since it is what names the project. */
    private void RegisterLooseFiles(DirectoryInfo root)
    {
        var files = new Dictionary<string, GameFile>(PathComparer);

        foreach (var file in root.EnumerateFiles("*.*", EnumerationOptions))
        {
            var extension = file.Extension.TrimStart('.');

            if (!GameFile.UeKnownExtensionsSet.Contains(extension) &&
                !extension.Equals("uproject", StringComparison.OrdinalIgnoreCase)) continue;

            var gameFile = new OsGameFile(root, file, string.Empty, Versions);
            files[gameFile.Path] = gameFile;
        }

        Files.AddFiles(files);
        LooseFilesRegistered = files.Count;
        LooseFileCount += files.Count;
    }
}

/* A provider that is the one it wraps in every way but one: its mappings are always the cooked ones,
 * whatever the flow it is asked on has swapped in. It owns nothing, so disposing it does nothing. */
public class CookedMappingsView : DispatchProxy
{
    private BaseProvider? inner;

    public static IVfsFileProvider Create(BaseProvider inner)
    {
        var view = Create<IVfsFileProvider, CookedMappingsView>();

        ((CookedMappingsView) (object) view).inner = inner;

        return view;
    }

    protected override object? Invoke(MethodInfo? method, object?[]? args)
    {
        if (method is null || inner is null) return null;

        switch (method.Name)
        {
            case "get_MappingsForGame":
                return inner.MappingsContainer?.MappingsForGame;
            case nameof(IDisposable.Dispose):
                return null;
        }

        try
        {
            return method.Invoke(inner, args);
        }
        catch (TargetInvocationException exception) when (exception.InnerException is not null)
        {
            ExceptionDispatchInfo.Capture(exception.InnerException).Throw();

            throw;
        }
    }
}
