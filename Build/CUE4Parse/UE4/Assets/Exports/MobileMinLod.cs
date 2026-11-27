// Mirror addition to CUE4Parse (compiled in through Directory.Build.targets, the submodule is untouched).
using CUE4Parse.UE4.Assets.Readers;

namespace CUE4Parse.UE4.Assets.Exports;

/* Whether a cooked mesh's render data starts with a MinMobileLODIdx.
 *
 * The engine writes it only when r.StaticMesh.KeepMobileMinLODSettingOnDesktop (or the SkeletalMesh
 * one) is on for the cook, and CUE4Parse reads it only when the matching version option is set, which it
 * takes from the game's DefaultEngine.ini. A game whose files don't carry its config leaves the option
 * off whatever it cooked with, and when it did cook with the setting, every static and skeletal mesh
 * reads its LOD count from the wrong four bytes: a count of 0, and everything after it, Nanite first,
 * off by four.
 *
 * So where the option is off, the start of the render data is read both ways. The integer the field
 * would be is followed by a LOD count (1 to 8) and then by the start of the first LOD, and that LOD has
 * a shape the reader can check. With the field missing, the first integer is the LOD count itself.
 * The field is taken as there only when its reading holds and the plain reading doesn't. A first
 * integer of 0 is never a LOD count, which settles the usual case (MinMobileLODIdx 0) outright.
 * Decided per mesh and never written back to the version options, so one odd mesh can't change how
 * the rest of the build is read. Only in a plain engine version (see UnversionedLayout): a game of
 * its own may put something else first, which CUE4Parse's entry for it already reads. */
internal static class MobileMinLod
{
    private const int MaxLods = 8;

    /* A static mesh LOD starts with its strip flags (2 bytes) and its section count */
    public static bool StaticLodAt(FAssetArchive Ar, long position)
    {
        Ar.Position = position + 2;
        var sections = Ar.Read<int>();

        return sections is >= 1 and <= 4096;
    }

    /* A cooked skeletal mesh LOD starts with its strip flags (2 bytes), bIsLODCookedOut and bInlined
     * (4-byte bools) and its required bones */
    public static bool SkeletalLodAt(FAssetArchive Ar, long position)
    {
        Ar.Position = position + 2;
        var cookedOut = Ar.Read<int>();
        var inlined = Ar.Read<int>();
        var requiredBones = Ar.Read<int>();

        return cookedOut is 0 or 1 && inlined is 0 or 1 && requiredBones is >= 0 and <= 65536;
    }

    public static bool IsInFront(FAssetArchive Ar, Func<FAssetArchive, long, bool> lodStartsAt)
    {
        var start = Ar.Position;
        if (start + 32 > Ar.Length) return false;

        try
        {
            var first = Ar.Read<int>();
            var second = Ar.Read<int>();

            var withField = first is >= 0 and < MaxLods && second is >= 1 and <= MaxLods && lodStartsAt(Ar, start + 8);
            var withoutField = first is >= 1 and <= MaxLods && lodStartsAt(Ar, start + 4);

            return withField && !withoutField;
        }
        catch (Exception)
        {
            return false;
        }
        finally
        {
            Ar.Position = start;
        }
    }
}
