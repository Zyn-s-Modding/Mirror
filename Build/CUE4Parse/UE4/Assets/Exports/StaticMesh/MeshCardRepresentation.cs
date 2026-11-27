// Adapted from CUE4Parse, licensed under Apache-2.0.
using System;
using CUE4Parse.UE4.Objects.Core.Math;
using CUE4Parse.UE4.Readers;
using CUE4Parse.UE4.Versions;

namespace CUE4Parse.UE4.Assets.Exports.StaticMesh
{
    public class FLumenCardBuildData
    {
        public FLumenCardOBB OBB;
        public byte LODLevel;
        public byte AxisAlignedDirectionIndex;

        public FLumenCardBuildData(FArchive Ar)
        {
            OBB = Ar.Read<FLumenCardOBB>();
            LODLevel = Ar.Game < GAME_UE5_1 ? Ar.Read<byte>() : (byte) 0x00;
            AxisAlignedDirectionIndex = Ar.Read<byte>();
        }

        /* A card faces one of the six axis directions, and its box is turned by a rotation: three
         * unit axes, and a finite origin and extent */
        internal bool IsPlausible =>
            AxisAlignedDirectionIndex < 6 &&
            OBB.AxisX.IsNormalized() && OBB.AxisY.IsNormalized() && OBB.AxisZ.IsNormalized() &&
            !OBB.Origin.ContainsNaN() && !OBB.Extent.ContainsNaN();
    }

    public struct FLumenCardOBB
    {
        public FVector AxisX, AxisY, AxisZ, Origin, Extent;
    }

    public class FCardRepresentationData
    {
        public FBox Bounds;
        public int MaxLodLevel;
        public bool bMostlyTwoSided;
        public FLumenCardBuildData[] CardBuildData;

        public FCardRepresentationData(FArchive Ar) : this(Ar, HasMostlyTwoSidedByVersion(Ar)) { }

        public FCardRepresentationData(FArchive Ar, bool hasMostlyTwoSided)
        {
            Bounds = Ar.Game != GAME_Highguard ? new FBox(Ar) : Ar.Read<FBox>();
            MaxLodLevel = Ar.Game < GAME_UE5_1 || Ar.Game == GAME_WorldofJadeDynasty ? Ar.Read<int>() : 0;
            bMostlyTwoSided = hasMostlyTwoSided && Ar.ReadBoolean();
            CardBuildData = Ar.ReadArray(() => new FLumenCardBuildData(Ar));
        }

        public static bool HasMostlyTwoSidedByVersion(FArchive Ar) => Ar.Game >= GAME_UE5_2;

        /* Whether the card data of a mesh's LODs, each a bValid and the data when it is set, starting
         * at the archive's position, carries bMostlyTwoSided.
         *
         * The engine added the field during 5.1's development without versioning it, so builds
         * reporting 5.1 can be without or with it (see UnversionedLayout).
         * The LODs are read both ways, and the other way wins over the version's only when it reads
         * more cards, and at least one: a card has a shape a misplaced read keeps missing, and
         * reading the field's 0 as an empty card list must not count. Nothing is consumed. */
        public static bool HasMostlyTwoSided(FArchive Ar, int lods)
        {
            var byVersion = HasMostlyTwoSidedByVersion(Ar);
            if (!UnversionedLayout.IsPlainEngineVersion(Ar.Game)) return byVersion;

            var asVersion = CardsReadAs(Ar, lods, byVersion);
            var otherWay = CardsReadAs(Ar, lods, !byVersion);

            return otherWay > Math.Max(asVersion, 0) ? !byVersion : byVersion;
        }

        /* How many cards the LODs hold read this way, or -1 when they don't read this way */
        private static int CardsReadAs(FArchive Ar, int lods, bool hasMostlyTwoSided)
        {
            var start = Ar.Position;

            try
            {
                var cards = 0;
                for (var lod = 0; lod < lods; lod++)
                {
                    var valid = Ar.Read<uint>();
                    if (valid > 1) return -1;
                    if (valid == 0) continue;

                    var bounds = new FBox(Ar);
                    if (bounds.IsValid > 1 || bounds.Min.ContainsNaN() || bounds.Max.ContainsNaN()) return -1;
                    if (Ar.Game < GAME_UE5_1) Ar.Position += 4; // MaxLodLevel
                    if (hasMostlyTwoSided && Ar.Read<uint>() > 1) return -1;

                    var count = Ar.Read<int>();
                    if (count < 0 || count > (Ar.Length - Ar.Position) / 61) return -1;

                    for (var i = 0; i < count; i++)
                    {
                        if (!new FLumenCardBuildData(Ar).IsPlausible) return -1;
                    }

                    cards += count;
                }

                return cards;
            }
            catch (Exception)
            {
                return -1;
            }
            finally
            {
                Ar.Position = start;
            }
        }
    }
}
