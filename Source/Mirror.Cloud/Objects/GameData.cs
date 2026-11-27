using System.Collections.Concurrent;
using System.Reflection;
using System.Text.RegularExpressions;

using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

using Serilog;

using Mirror.Resources.Framework.Base;

namespace Mirror.Cloud.Objects;

/* What Mirror knows about particular games and engine classes, kept as data rather than in code.
 *
 * GameData/Engine.json is what holds for the engine whatever the game (how an editor companion's
 * objects merge into the cooked ones), and GameData/<Project>.json what holds for one game, picked
 * by the project its files belong to (FortniteGame for Fortnite): the assets it keeps its curve
 * mapping and widget trees in, and the poses its additive animations were made over. A game with
 * no file of its own gets only the engine's.
 *
 * Both ship inside Mirror.Cloud. A file of the same name in the GameData folder of Mirror's data
 * folder is merged over the built-in one, so a game can be described or a rule changed without
 * rebuilding: its values win, its list entries go ahead of the built-in ones, and an object in it
 * with "$replace": true stands in for the built-in object whole. It is read again when it changes. */
public sealed class GameData
{
    public const string EngineName = "Engine";

    public static readonly DirectoryInfo UserFolder = new(Path.Combine(Mirror.Resources.Globals.DataFolder, "GameData"));

    public CompanionMergeRules CompanionMerge { get; set; } = new();

    /* Classes a secondary build answers for when it has the path, even though the main build has it too */
    public HashSet<string> PreferSecondaryBuildFor { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /* The asset mapping an older head's curves to the current rig, when the caller names none */
    public string? CurveMapping { get; set; }

    /* Assets holding the widget trees of widgets that were only ever cooked inside them */
    public List<string> WidgetTreeSources { get; set; } = [];

    public AdditiveBasePoseRules AdditiveBasePoses { get; set; } = new();

    private sealed record Cached(GameData Data, string Stamp);

    private static readonly ConcurrentDictionary<string, Cached> Loaded = new(StringComparer.OrdinalIgnoreCase);

    private static readonly JsonSerializer Serializer = JsonSerializer.Create(new JsonSerializerSettings
    {
        ObjectCreationHandling = ObjectCreationHandling.Reuse
    });

    /* For whichever game this provider's files belong to */
    public static GameData For(BaseProvider? provider) => For(provider?.ProjectName);

    public static GameData For(string? projectName)
    {
        var project = IsUsableName(projectName) ? projectName! : EngineName;
        var stamp = UserStamp(project);

        if (Loaded.TryGetValue(project, out var cached) && cached.Stamp == stamp) return cached.Data;

        var data = Load(project);
        Loaded[project] = new Cached(data, stamp);

        return data;
    }

    private static GameData Load(string project)
    {
        var merged = new JObject();

        foreach (var name in FilesFor(project))
        {
            if (ReadBuiltIn(name) is { } builtIn) MergeOver(merged, builtIn);
        }

        foreach (var name in FilesFor(project))
        {
            if (ReadUser(name) is { } user) MergeOver(merged, user);
        }

        try
        {
            var data = new GameData();
            using (var reader = merged.CreateReader()) Serializer.Populate(reader, data);

            return data;
        }
        catch (Exception exception)
        {
            Log.Warning(exception, "Game data for {Project} doesn't fit its shape, so none is used", project);

            return new GameData();
        }
    }

    private static JObject? ReadBuiltIn(string name)
    {
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream($"Mirror.Cloud.GameData.{name}.json");
        if (stream is null) return null;

        using var text = new StreamReader(stream);

        return Parse(text.ReadToEnd(), $"built-in {name}.json");
    }

    private static JObject? ReadUser(string name)
    {
        var file = Path.Combine(UserFolder.FullName, name + ".json");
        if (!File.Exists(file)) return null;

        try
        {
            var parsed = Parse(File.ReadAllText(file), file);
            if (parsed is not null) Log.Information("Game data: {File} merged over the built-in {Name}", file, name);

            return parsed;
        }
        catch (IOException exception)
        {
            Log.Warning("Could not read {File}: {Message}", file, exception.Message);

            return null;
        }
    }

    /* Comments are allowed, since the files are meant to say why each entry is there */
    private static JObject? Parse(string text, string source)
    {
        try
        {
            return JObject.Parse(text, new JsonLoadSettings { CommentHandling = CommentHandling.Ignore });
        }
        catch (JsonException exception)
        {
            Log.Warning("Game data in {Source} is not valid JSON and was skipped: {Message}", source, exception.Message);

            return null;
        }
    }

    /* Values of the overlay win; its list entries go first, then the target's that it doesn't have.
     * An object with "$replace": true stands in for the target's whole. */
    private static void MergeOver(JObject target, JObject overlay)
    {
        foreach (var (name, value) in overlay)
        {
            if (value is null || name == "$replace") continue;

            var existing = target[name];

            if (value is JObject overlayObject)
            {
                var replace = overlayObject["$replace"] is JValue { Value: true };
                var into = !replace && existing is JObject targetObject ? targetObject : new JObject();

                MergeOver(into, overlayObject);
                target[name] = into;
            }
            else if (value is JArray overlayArray && existing is JArray targetArray)
            {
                var combined = new JArray(overlayArray.Select(entry => entry.DeepClone()));
                foreach (var entry in targetArray)
                {
                    if (!overlayArray.Any(other => JToken.DeepEquals(other, entry))) combined.Add(entry.DeepClone());
                }

                target[name] = combined;
            }
            else
            {
                target[name] = value.DeepClone();
            }
        }
    }

    /* When the files a user put over the built-in ones were last written, so a change is picked up */
    private static string UserStamp(string project)
    {
        return string.Join('|', FilesFor(project).Select(name =>
        {
            var file = new FileInfo(Path.Combine(UserFolder.FullName, name + ".json"));

            return file.Exists ? $"{file.LastWriteTimeUtc.Ticks}:{file.Length}" : "-";
        }));
    }

    /* The engine's file, then the game's own */
    private static string[] FilesFor(string project) => project == EngineName ? [EngineName] : [EngineName, project];

    /* A project name is used as a file name, so only one that is plainly a name */
    private static bool IsUsableName(string? name) =>
        !string.IsNullOrWhiteSpace(name) && Regex.IsMatch(name, "^[A-Za-z0-9_.-]+$") && !name.Contains("..");
}

/* How an editor companion is merged into the cooked package (PackageExports.Merge) */
public sealed class CompanionMergeRules
{
    /* Cooked objects of these classes keep nothing from their companion */
    public HashSet<string> SkipTypes { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /* Classes whose companion properties replace the cooked ones rather than only filling gaps */
    public HashSet<string> ReplacePropertiesTypes { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /* Properties, by class, left out of a companion read without this build's editor layout */
    public Dictionary<string, List<string>> UnreliableWithoutEditorLayout { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /* Array properties whose entries are matched by a field inside them rather than by position */
    public Dictionary<string, ArrayKey> ArrayKeys { get; set; } = new(StringComparer.Ordinal);

    /* The name an object's editor-only fields go under when the companion keeps them apart, after the object's own */
    public string EditorOnlyDataSuffix { get; set; } = "EditorOnlyData";

    public sealed class ArrayKey
    {
        /* Path into each entry, e.g. Version.VersionGuid */
        public string Key { get; set; } = string.Empty;

        /* Entries without a key are still added when the cooked array is empty */
        public bool AppendUnkeyedWhenEmpty { get; set; }
    }
}

/* What an additive animation was made over, for the ones that no longer say (AnimationBasePoses) */
public sealed class AdditiveBasePoseRules
{
    /* The animation an additive was taken from, put beside it under its name plus this */
    public string? CoreSuffix { get; set; }

    /* Where an aim offset's name stops naming the pose it turns */
    public string? AimOffsetMarker { get; set; }

    /* The body every other body variant is built over */
    public string? BaseBody { get; set; }

    /* Lists of poses a rule can name instead of spelling the paths out */
    public Dictionary<string, List<string>> PoseSets { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /* Matched against the sequence's name in order, first match wins */
    public List<Rule> Rules { get; set; } = [];

    public sealed class Rule
    {
        public string Pattern { get; set; } = string.Empty;

        /* Paths, or names of pose sets, tried in order */
        public List<string> Poses { get; set; } = [];
    }

    /* The poses named for this sequence, sets spelled out, in the order to try them */
    public string[] For(string sequenceName)
    {
        foreach (var rule in Rules)
        {
            if (!System.IO.Enumeration.FileSystemName.MatchesSimpleExpression(rule.Pattern, sequenceName, ignoreCase: true)) continue;

            return rule.Poses
                .SelectMany(pose => !pose.Contains('/') && PoseSets.TryGetValue(pose, out var set) ? set : [pose])
                .ToArray();
        }

        return [];
    }
}
