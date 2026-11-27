using CUE4Parse.UE4.Assets.Exports.Animation;
using CUE4Parse.Utils;

using Mirror.Cloud.Objects;
using Mirror.Resources.Framework.Base;

/* ~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~ */
/* Mirror Cloud: Additive Base Poses                                                                                                  */
/*                                                                                                                                  */
/* What an additive was built over, for the ones that no longer say. An aim offset keeps the kind of difference it is and drops the  */
/* animation it was taken from, so there is nothing left in the asset to follow: the pairing lives in how the game names things, and */
/* the game is what this is a reader for. Kept in the game's data (GameData/<Project>.json) rather than asked about every time;     */
/* anything not named there is still asked about at the other end.                                                                  */
/* ~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~ */

namespace Mirror.Cloud.Controllers;

public partial class CloudApiController
{
    /* The pairs and naming habits come from the game data (additiveBasePoses in
     * GameData/<Project>.json), since they are facts about one game's files. A game with none
     * named gets none of this, and its additives are asked about at the other end. */
    private static AdditiveBasePoseRules AdditiveRulesFor(BaseProfile profile) => GameData.For(profile.Provider).AdditiveBasePoses;

    /* The animation this one is named after, for the pairs the game names rather than lists.
     *
     * Three habits, in the order they are worth trying: the animation an additive was taken from
     * put beside it under the same name with the core suffix on the end (_Core); an aim offset named
     * after the pose it turns, with the turn written on the end after the marker (_AO); and a body
     * variant of an animation whose base is the same animation for the body every other one is a
     * variant of (CMM). */
    private static string? FindDerivedBasePose(BaseProfile profile, string sequenceName, string path)
    {
        var rules = AdditiveRulesFor(profile);

        if (!string.IsNullOrEmpty(rules.CoreSuffix)
            && FindNamedBasePose(profile, sequenceName + rules.CoreSuffix, path) is { } core) return core;

        var marker = string.IsNullOrEmpty(rules.AimOffsetMarker)
            ? -1
            : sequenceName.LastIndexOf(rules.AimOffsetMarker, StringComparison.OrdinalIgnoreCase);

        if (marker > 0)
        {
            var posed = sequenceName[..marker];

            if (FindNamedBasePose(profile, posed, path) is { } pose) return pose;
        }

        if (SwapBodyForBase(sequenceName, rules.BaseBody) is { } sameAnimation
            && FindNamedBasePose(profile, sameAnimation, path) is { } body)
        {
            return body;
        }

        return null;
    }

    /* The same name written for the body every other one is a variant of, or nothing when the name
     * doesn't end in a body at all -- or already ends in that one, which would be itself. */
    private static string? SwapBodyForBase(string sequenceName, string? baseBody)
    {
        if (string.IsNullOrEmpty(baseBody)) return null;

        var length = baseBody.Length;

        /* An underscore, the base body's first letter, and as many more as it has: anything shorter
         * is not a name with a body on the end, and anything else in that shape is a word that
         * happens to finish the same way */
        if (sequenceName.Length < length + 1) return null;

        var body = sequenceName[^length..];

        if (sequenceName[^(length + 1)] != '_' || char.ToUpperInvariant(body[0]) != char.ToUpperInvariant(baseBody[0])) return null;

        if (body.Equals(baseBody, StringComparison.OrdinalIgnoreCase)) return null;

        return sequenceName[..^length] + baseBody;
    }

    /* An animation of this name: beside the sequence first, since that is where one nearly always
     * sits, and then anywhere the game keeps one -- nearest to the sequence first, so a name used
     * in several places resolves to the one it was cooked alongside. */
    private static string? FindNamedBasePose(BaseProfile profile, string name, string path)
    {
        var askedFrom = path.SubstringBeforeLast('/');

        var beside = askedFrom + "/" + name;

        if (LoadExportOfType<UAnimSequence>(profile.Provider, beside) is not null) return beside;

        var matches = new List<string>();

        CollectByName(profile, name, matches);

        if (matches.Count == 0) return null;

        matches.Sort((left, right) => SharedDepth(right, askedFrom).CompareTo(SharedDepth(left, askedFrom)));

        return matches[0];
    }

    /* The animations named for this one, in the order to try them, or nothing when it is not one
     * of them */
    private static string[] FindAdditiveBasePoses(BaseProfile profile, string sequenceName) =>
        AdditiveRulesFor(profile).For(sequenceName);
}
