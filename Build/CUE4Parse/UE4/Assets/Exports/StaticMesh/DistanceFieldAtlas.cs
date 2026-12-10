// Adapted from CUE4Parse, licensed under Apache-2.0.
using System;
using CUE4Parse.UE4.Assets.Objects;
using CUE4Parse.UE4.Assets.Readers;
using CUE4Parse.UE4.Objects.Core.Math;
using CUE4Parse.UE4.Readers;
using CUE4Parse.UE4.Versions;

namespace CUE4Parse.UE4.Assets.Exports.StaticMesh
{
    public static class DistanceField
    {
        public const int NumMips = 3;

        /* DistanceFieldAtlas.h: a mip is one uint32 per indirection cell, at most 1024 cells a side,
         * followed by its bricks of 8x8x8 PF_G8 voxels */
        internal const int IndirectionCellBytes = 4;
        internal const int BrickBytes = 8 * 8 * 8;
        internal const int MaxIndirectionDimension = 1024;
    }

    public class FSparseDistanceFieldMip
    {
        public FIntVector IndirectionDimensions;
        public int NumDistanceFieldBricks;
        public FVector VolumeToVirtualUVScale;
        public FVector VolumeToVirtualUVAdd;
        public FVector2D DistanceFieldToVolumeScaleBias;
        public uint BulkOffset;
        public uint BulkSize;

        public FSparseDistanceFieldMip(FArchive Ar) : this(Ar, Ar.Game < GAME_UE5_4) { }

        /* Wide is the engine's FVector/FVector2D, written as FReal (doubles under large world
         * coordinates); narrow is FVector3f/FVector2f, which 5.4 switched the mip to */
        public FSparseDistanceFieldMip(FArchive Ar, bool wide)
        {
            IndirectionDimensions = Ar.Read<FIntVector>();
            NumDistanceFieldBricks = Ar.Read<int>();

            if (!wide)
            {
                VolumeToVirtualUVScale = Ar.Read<FVector>();
                VolumeToVirtualUVAdd = Ar.Read<FVector>();
                DistanceFieldToVolumeScaleBias = Ar.Read<FVector2D>();
            }
            else
            {
                VolumeToVirtualUVScale = new FVector(Ar);
                VolumeToVirtualUVAdd = new FVector(Ar);
                DistanceFieldToVolumeScaleBias = new FVector2D(Ar);
            }

            BulkOffset = Ar.Read<uint>();
            BulkSize = Ar.Read<uint>();
        }
    }

    public class FDistanceFieldVolumeData
    {
        public ushort[] DistanceFieldVolume; // LegacyIndices
        public FIntVector Size;
        public FBox LocalBoundingBox;
        public bool bMeshWasClosed;
        public bool bBuiltAsIfTwoSided;
        public bool bMeshWasPlane;

        public byte[] CompressedDistanceFieldVolume;
        public FVector2D DistanceMinMax;

        public FDistanceFieldVolumeData(FArchive Ar)
        {
            if (Ar.Game >= GAME_UE4_16)
            {
                CompressedDistanceFieldVolume = Ar.ReadArray<byte>();
                Size = Ar.Read<FIntVector>();
                LocalBoundingBox = Ar.Read<FBox>();
                DistanceMinMax = Ar.Read<FVector2D>();
                bMeshWasClosed = Ar.ReadBoolean();
                bBuiltAsIfTwoSided = Ar.ReadBoolean();
                bMeshWasPlane = Ar.Game != GAME_FragPunk && Ar.ReadBoolean();
                DistanceFieldVolume = [];
                if (Ar.Game == GAME_Psychonauts2) Ar.Position += 22;
            }
            else
            {
                DistanceFieldVolume = Ar.ReadArray<ushort>();
                Size = Ar.Read<FIntVector>();
                LocalBoundingBox = Ar.Read<FBox>();
                bMeshWasClosed = Ar.ReadBoolean();
                bBuiltAsIfTwoSided = Ar.Ver >= EUnrealEngineObjectUE4Version.RENAME_CROUCHMOVESCHARACTERDOWN && Ar.ReadBoolean();
                bMeshWasPlane = Ar.Ver >= EUnrealEngineObjectUE4Version.DEPRECATE_UMG_STYLE_ASSETS && Ar.ReadBoolean();
                CompressedDistanceFieldVolume = [];
                DistanceMinMax = new FVector2D(0f, 0f);
            }
        }
    }

    public class FDistanceFieldVolumeData5
    {
        /** Local space bounding box of the distance field volume. */
        public FBox LocalSpaceMeshBounds;

        /** Whether most of the triangles in the mesh used a two-sided material. */
        public bool bMostlyTwoSided;

        public FSparseDistanceFieldMip[] Mips;

        // Lowest resolution mip is always loaded so we always have something
        public byte[] AlwaysLoadedMip;

        // Remaining mips are streamed
        public FByteBulkData StreamableMips;

        public FDistanceFieldVolumeData5(FAssetArchive Ar)
        {
            var mips = Ar.Game switch
            {
                GAME_TheFinals or GAME_TheFinalsTencent or GAME_ArcRaiders => 2,
                _ => DistanceField.NumMips
            };

            var (wideBounds, wideMips) = Layout(Ar, mips);

            LocalSpaceMeshBounds = wideBounds ? new FBox(Ar) : Ar.Read<FBox>();
            bMostlyTwoSided = Ar.ReadBoolean();
            Mips = Ar.ReadArray(mips, () => new FSparseDistanceFieldMip(Ar, wideMips));
            AlwaysLoadedMip = Ar.ReadArray<byte>();
            if (Ar.Game is GAME_TheFinals or GAME_TheFinalsTencent or GAME_ArcRaiders)
                Ar.Position += 6;
            StreamableMips = new FByteBulkData(Ar);
        }

        /* Which widths the bounds and the mips were written in.
         *
         * The engine moved the distance field from FReal (FBox bounds, FVector/FVector2D mips) to
         * float (FBox3f, FVector3f/FVector2f), and did it in more than one step: some builds write
         * float bounds with FReal mips. It keeps the field as derived data and never versions it, so
         * builds reporting the same engine version can write either, and nothing in an unversioned
         * package says which.
         *
         * So the field decides (see UnversionedLayout). The layouts are tried at the archive's
         * position, all FReal first, then all float, then the two mixed ones, and the first under
         * which it reads as a real distance field is taken. FReal before float because the check is
         * lopsided: a mesh with no field writes the field's defaults, all zero, and a float read of
         * FReal zeros holds just as well as the right one, while an FReal read of a float field runs
         * into the data after it, which does not read as mips. The mixed layouts come last because a
         * read of them over zeros holds just as easily and few builds wrote them. When no layout
         * holds, or the game has an entry of its own, the field is read the way CUE4Parse reads it
         * for that version. Nothing is consumed. */
        private static (bool WideBounds, bool WideMips) Layout(FAssetArchive Ar, int mips)
        {
            var byVersion = (Ar.Game < GAME_UE5_4 && Ar.Game is not GAME_Highguard, Ar.Game < GAME_UE5_4);
            if (!UnversionedLayout.IsPlainEngineVersion(Ar.Game)) return byVersion;

            ReadOnlySpan<(bool, bool)> candidates = [(true, true), (false, false), (false, true), (true, false)];
            foreach (var (wideBounds, wideMips) in candidates)
            {
                if (Fits(Ar, mips, wideBounds, wideMips)) return (wideBounds, wideMips);
            }

            return byVersion;
        }

        /* Whether what is at the archive's position reads as a distance field in these widths: a
         * bounding box of finite values with Min <= Max when it is valid, a bool, mips whose sizes are
         * what their indirection and bricks make, laid end to end in the streamed bulk data, and an
         * always-loaded mip the size of the last one */
        private static bool Fits(FAssetArchive Ar, int mips, bool wideBounds, bool wideMips)
        {
            var start = Ar.Position;

            try
            {
                Span<double> box = stackalloc double[6];
                for (var i = 0; i < box.Length; i++)
                {
                    box[i] = ReadReal(Ar, wideBounds);
                    if (!Plausible(box[i])) return false;
                }

                var isValid = Ar.Read<byte>();
                if (isValid > 1) return false;
                if (isValid == 1 && (box[0] > box[3] || box[1] > box[4] || box[2] > box[5])) return false;

                if (Ar.Read<uint>() > 1) return false; // bMostlyTwoSided

                long streamed = 0, alwaysLoaded = 0;
                for (var mip = 0; mip < mips; mip++)
                {
                    long cells = 1;
                    for (var axis = 0; axis < 3; axis++)
                    {
                        var dimension = Ar.Read<int>();
                        if (dimension is < 0 or > DistanceField.MaxIndirectionDimension) return false;
                        cells *= dimension;
                    }

                    var bricks = Ar.Read<int>();
                    if (bricks < 0 || bricks > cells) return false;

                    for (var i = 0; i < 8; i++) // UV scale, UV add, scale and bias
                    {
                        if (!Plausible(ReadReal(Ar, wideMips))) return false;
                    }

                    var offset = Ar.Read<uint>();
                    var size = Ar.Read<uint>();
                    var bytes = cells * DistanceField.IndirectionCellBytes + bricks * DistanceField.BrickBytes;

                    if (mip < mips - 1)
                    {
                        if (offset != streamed || size != bytes) return false;
                        streamed += size;
                    }
                    else
                    {
                        if (offset != 0 || size != 0) return false;
                        alwaysLoaded = bytes;
                    }
                }

                if (Ar.Read<int>() != alwaysLoaded || alwaysLoaded > Ar.Length - Ar.Position) return false;
                Ar.Position += alwaysLoaded;

                return BulkDataHolds(Ar, streamed);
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

        private static double ReadReal(FArchive Ar, bool wide) => wide ? Ar.ReadFReal() : Ar.Read<float>();

        // Finite, and within a million kilometres either side
        private static bool Plausible(double value) => double.IsFinite(value) && Math.Abs(value) <= 1e11;

        /* Whether the bulk data header at the archive's position describes this many bytes. A package
         * with a bulk data map names the payload by its index there, and an index outside the map
         * is no header at all. A compressed payload is only known to be empty or not. */
        private static bool BulkDataHolds(FAssetArchive Ar, long bytes)
        {
            long held;
            uint flags;

            switch (Ar.Owner)
            {
                /* The map a Zen package's bulk data is named by, kept on the archive since each realm
                 * (an optional segment) has its own; FByteBulkDataHeader looks it up the same way */
                case IoPackage ioPackage when (Ar.BulkDataMap ?? ioPackage.BulkDataLookupTable) is { Length: > 0 } bulkDataMap:
                {
                    var index = Ar.Read<int>();
                    if (index < 0 || index >= bulkDataMap.Length) return false;
                    held = (long) bulkDataMap[index].SerialSize;
                    flags = bulkDataMap[index].Flags;
                    break;
                }
                case Package { DataResourceMap.Length: > 0 } package:
                {
                    var index = Ar.Read<int>();
                    if (index < 0 || index >= package.DataResourceMap.Length) return false;
                    held = package.DataResourceMap[index].RawSize;
                    flags = 0; // the uncompressed size, whatever the payload's compression
                    break;
                }
                default:
                {
                    var header = new FByteBulkDataHeader(Ar);
                    held = header.ElementCount;
                    flags = (uint) header.BulkDataFlags;
                    break;
                }
            }

            const EBulkDataFlags compressed = EBulkDataFlags.BULKDATA_SerializeCompressedZLIB |
                                              EBulkDataFlags.BULKDATA_CompressedLZO |
                                              EBulkDataFlags.BULKDATA_SerializeCompressedBitWindow;

            return ((EBulkDataFlags) flags & compressed) != 0 ? held == 0 == (bytes == 0) : held == bytes;
        }
    }
}
