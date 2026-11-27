using System.Diagnostics;
using System.Text.Json;
using Serilog;

namespace Mirror.Cloud.Objects.EditorMappings;

/* Editor mappings for a build that ships its own editor (UEFN), made from the editor itself.
 *
 * A cooked package is read with the game's mappings, which leave out every editor-only property.
 * The .o companions beside them were written by the editor and number their properties through
 * the whole class, so they need the editor's layout. A build that ships UEFN carries that layout
 * in its editor binaries, and this reads it out of them (never loading or running them) into
 * <mappings>.editor.usmap, where Profile.LoadMappings already looks.
 *
 * What was built is stamped beside it, so the file is reused until the editor binaries change. A
 * .editor.usmap with no stamp was put there by someone else and is left alone. */
public static class EditorMappingsBuilder
{
    /* Bumped when what the reader produces changes, so old caches are rebuilt */
    public const string GeneratorVersion = "uefn-reflection-1";

    public sealed record Outcome(string Path, int Types, int Enums, int Unresolved, TimeSpan Elapsed, IReadOnlyList<string> Images);

    private sealed record StampedImage(string Name, long Length, long LastWriteUtcTicks, uint TimeDateStamp);

    private sealed record Stamp(string Generator, List<StampedImage> Images);

    public static string StampPathFor(string editorMappingsFile) => editorMappingsFile + ".source.json";

    /* The editor binaries a build ships beside its game: <Project>/Binaries/Win64/UnrealEditor*.dll|exe,
     * the stub launcher left out. The archive directory is <Project>/Content/Paks. */
    public static IReadOnlyList<string> FindEditorImages(string? archiveDirectory)
    {
        if (string.IsNullOrWhiteSpace(archiveDirectory)) return [];

        var directory = new DirectoryInfo(archiveDirectory.TrimEnd('/', '\\'));
        for (var up = 0; up < 4 && directory is not null; up++, directory = directory.Parent)
        {
            var binaries = Path.Combine(directory.FullName, "Binaries", "Win64");
            if (!Directory.Exists(binaries)) continue;

            var images = Directory.EnumerateFiles(binaries)
                .Where(file => Path.GetFileName(file).StartsWith("UnrealEditor", StringComparison.OrdinalIgnoreCase))
                .Where(file => file.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) || file.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                .Where(file => new FileInfo(file).Length > 32L * 1024 * 1024)
                .OrderBy(file => file, StringComparer.OrdinalIgnoreCase)
                .ToList();

            if (images.Count > 0) return images;
        }

        return [];
    }

    /* Whether the file there was made from exactly these binaries by this version of the reader */
    public static bool IsCurrent(string editorMappingsFile, IReadOnlyList<string> images)
    {
        var stampPath = StampPathFor(editorMappingsFile);
        if (!File.Exists(editorMappingsFile) || !File.Exists(stampPath)) return false;

        try
        {
            var stamp = JsonSerializer.Deserialize<Stamp>(File.ReadAllText(stampPath));
            if (stamp is null || stamp.Generator != GeneratorVersion) return false;

            var current = images.Select(Describe).ToList();
            return current.Count == stamp.Images.Count && current.Zip(stamp.Images).All(pair => pair.First == pair.Second);
        }
        catch (Exception)
        {
            return false;
        }
    }

    /* A .editor.usmap that this builder did not write */
    public static bool IsHandMade(string editorMappingsFile) => File.Exists(editorMappingsFile) && !File.Exists(StampPathFor(editorMappingsFile));

    public static Outcome Build(IReadOnlyList<string> imagePaths, string editorMappingsFile, CancellationToken cancellationToken = default)
    {
        var watch = Stopwatch.StartNew();
        var images = new List<PeImage>();
        var readers = new List<ReflectionReader>();

        try
        {
            foreach (var path in imagePaths) images.Add(new PeImage(path));

            foreach (var image in images)
            {
                readers.Add(new ReflectionReader(image, slot => ResolveAcross(image, slot, images, readers)));
            }

            foreach (var reader in readers)
            {
                cancellationToken.ThrowIfCancellationRequested();
                reader.FindRegistrations();
                reader.EmulateStartupTables();
                reader.IndexFunctions();
            }

            var types = new Dictionary<string, ReflectionReader.TypeEntry>(StringComparer.Ordinal);
            var enums = new Dictionary<string, List<(long Value, string Name)>>(StringComparer.Ordinal);
            var unresolved = 0;

            foreach (var reader in readers)
            {
                cancellationToken.ThrowIfCancellationRequested();
                reader.ReadTypes();
                foreach (var (name, entry) in reader.Types) types.TryAdd(name, entry);
                foreach (var (name, members) in reader.Enums) enums.TryAdd(name, members);
                unresolved += reader.Unresolved.Count;

                foreach (var line in reader.Log) Log.Information("Editor mappings: {0}", line);
                if (reader.Unresolved.Count > 0)
                {
                    Log.Information("Editor mappings: {0} reference(s) left unresolved, e.g. {1}", reader.Unresolved.Count, string.Join("; ", reader.Unresolved.Take(8)));
                }
            }

            if (types.Count == 0) throw new InvalidDataException("No reflected types were found in the editor binaries");

            /* Pointed at an editor whose tables are laid out in a way the reader doesn't know, it
             * still finds the types but cannot tell which struct or enum a property is, and a usmap
             * full of placeholders reads worse than the game's own mappings. */
            if (unresolved > Math.Max(100, types.Count / 100))
            {
                throw new InvalidDataException($"{unresolved} of the references between {types.Count} types could not be resolved; this editor's layout isn't one the reader knows");
            }

            Directory.CreateDirectory(Path.GetDirectoryName(editorMappingsFile)!);
            UsmapWriter.Write(editorMappingsFile, types, enums);

            var stamp = new Stamp(GeneratorVersion, imagePaths.Select(Describe).ToList());
            File.WriteAllText(StampPathFor(editorMappingsFile), JsonSerializer.Serialize(stamp, new JsonSerializerOptions { WriteIndented = true }));

            return new Outcome(editorMappingsFile, types.Count, enums.Count, unresolved, watch.Elapsed, imagePaths.Select(Path.GetFileName).ToList()!);
        }
        finally
        {
            foreach (var image in images) image.Dispose();
        }
    }

    /* An import of one image is an export of another: the type the exporting image registers there */
    private static string? ResolveAcross(PeImage importer, ulong slot, List<PeImage> images, List<ReflectionReader> readers)
    {
        if (!importer.Imports.TryGetValue(slot, out var symbol)) return null;

        var separator = symbol.IndexOf('!');
        if (separator < 0) return null;

        var dll = symbol[..separator];
        var name = symbol[(separator + 1)..];

        for (var index = 0; index < images.Count && index < readers.Count; index++)
        {
            if (!string.Equals(Path.GetFileName(images[index].FilePath), dll, StringComparison.OrdinalIgnoreCase)) continue;
            if (!images[index].Exports.TryGetValue(name, out var address)) return null;

            return readers[index].NameOfFunction(address);
        }

        return null;
    }

    private static StampedImage Describe(string path)
    {
        var info = new FileInfo(path);
        uint timeDateStamp = 0;

        try
        {
            using var stream = File.OpenRead(path);
            using var reader = new BinaryReader(stream);
            stream.Position = 0x3C;
            var pe = reader.ReadInt32();
            stream.Position = pe + 8;
            timeDateStamp = reader.ReadUInt32();
        }
        catch (Exception)
        {
            /* A stamp without the link time still notices a changed size or date */
        }

        return new StampedImage(info.Name, info.Length, info.LastWriteTimeUtc.Ticks, timeDateStamp);
    }
}
