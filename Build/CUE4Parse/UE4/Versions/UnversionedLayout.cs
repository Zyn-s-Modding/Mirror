// Mirror addition to CUE4Parse (Apache-2.0), compiled into it through Directory.Build.targets.
namespace CUE4Parse.UE4.Versions;

/* For the few structures the engine changed without a version to mark the change.
 *
 * CUE4Parse reads a structure the way the engine version it is given writes it. That only holds
 * while every build reporting that version writes the same thing, and for these structures they
 * don't: the change went in partway through a version's development, or depends on a cook
 * setting, and an unversioned package carries nothing else to go on. Their readers take the
 * version's layout as a first guess and let the data settle it, by checking each candidate layout
 * against what has to come after it.
 *
 * A game CUE4Parse has an entry of its own for already has its layout worked out, so its readers
 * keep to that. A plain engine version is shared by every build that reports it, which is where
 * the data decides. */
internal static class UnversionedLayout
{
    /* GAME_UE5_4 and the like, rather than a game of its own built on one */
    public static bool IsPlainEngineVersion(EGame game) => ((int) game & 0xFFFF) == 0;
}
