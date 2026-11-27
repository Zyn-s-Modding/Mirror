using System.Buffers.Binary;
using System.Runtime.InteropServices;
using AssetRipper.TextureDecoder.Bc;
using AssetRipper.TextureDecoder.Rgb.Formats;
using CUE4Parse_Conversion.Textures.BC;
using CUE4Parse.UE4.Assets.Exports.Texture;
using CUE4Parse.UE4.Versions;

namespace Mirror.Cloud.Objects;

internal static class VolumeTextureSource
{
    public const string ContentType = "application/x-reflection-volume";

    // RVT version 1, then width, height, depth and source format as little-endian uint32s.
    private const int HeaderSize = 20;

    private enum SourceFormat : uint { Bgra8 = 1, G8 = 2, Rgba16 = 3, Rgba16F = 4, Rgba32F = 5 }

    public static byte[]? Encode(UVolumeTexture texture)
    {
        var format = texture.Format;
        var (sourceFormat, bytesPerVoxel) = format switch
        {
            EPixelFormat.PF_G8 => (SourceFormat.G8, 1),
            EPixelFormat.PF_G16 or EPixelFormat.PF_G16R16 or EPixelFormat.PF_A16B16G16R16 => (SourceFormat.Rgba16, 8),
            EPixelFormat.PF_R16F or EPixelFormat.PF_R16F_FILTER or EPixelFormat.PF_G16R16F or EPixelFormat.PF_G16R16F_FILTER
                or EPixelFormat.PF_FloatRGBA or EPixelFormat.PF_BC6H or EPixelFormat.PF_BC6H_Signed => (SourceFormat.Rgba16F, 8),
            EPixelFormat.PF_R32_FLOAT or EPixelFormat.PF_G32R32F or EPixelFormat.PF_A32B32G32R32F => (SourceFormat.Rgba32F, 16),
            EPixelFormat.PF_B8G8R8A8 or EPixelFormat.PF_R8G8B8A8 or EPixelFormat.PF_A8R8G8B8
                or EPixelFormat.PF_DXT1 or EPixelFormat.PF_DXT3 or EPixelFormat.PF_DXT5
                or EPixelFormat.PF_BC4 or EPixelFormat.PF_BC5 or EPixelFormat.PF_BC7 => (SourceFormat.Bgra8, 4),
            _ => throw new NotSupportedException($"Unsupported volume texture pixel format {format}")
        };

        var layout = PixelFormatUtils.PixelFormats[format];
        var hasMipDepth = texture.Owner?.Provider?.Versions.Game is >= EGame.GAME_UE4_20;
        for (var index = 0; index < texture.PlatformData.Mips.Length; index++)
        {
            var mip = texture.GetMip(index);
            if (mip?.BulkData?.Data is not { Length: > 0 } bytes || mip.SizeX <= 0 || mip.SizeY <= 0) continue;

            var blocksX = (mip.SizeX - 1L) / layout.BlockSizeX + 1;
            var blocksY = (mip.SizeY - 1L) / layout.BlockSizeY + 1;
            var blocksPerSlice = blocksX * blocksY;
            if (blocksPerSlice > bytes.Length / layout.BlockBytes) continue;
            var sliceSize = (int) blocksPerSlice * layout.BlockBytes;
            if (bytes.Length % sliceSize != 0) continue;

            // Early mips can omit depth. The byte count gives the depth of this mip, even if
            // the top mip was stripped or missing. Check it against explicit depth when present.
            var depth = bytes.Length / sliceSize;
            if ((mip.SizeZ > 1 || hasMipDepth && mip.SizeZ == 1) && depth != mip.SizeZ) continue;

            var voxelCount = (long) mip.SizeX * mip.SizeY * depth;
            if (voxelCount > (Array.MaxLength - HeaderSize) / bytesPerVoxel) continue;

            var payload = GC.AllocateUninitializedArray<byte>(HeaderSize + (int) voxelCount * bytesPerVoxel);
            "RVT\u0001"u8.CopyTo(payload);
            BinaryPrimitives.WriteInt32LittleEndian(payload.AsSpan(4), mip.SizeX);
            BinaryPrimitives.WriteInt32LittleEndian(payload.AsSpan(8), mip.SizeY);
            BinaryPrimitives.WriteInt32LittleEndian(payload.AsSpan(12), depth);
            BinaryPrimitives.WriteUInt32LittleEndian(payload.AsSpan(16), (uint) sourceFormat);

            var destination = payload.AsSpan(HeaderSize);
            if (layout.BlockSizeX == 1)
            {
                WriteUncompressed(format, layout.NumComponents, bytes, destination);
                return payload;
            }

            var decodedSliceSize = destination.Length / depth;
            var normalMap = texture.IsNormalMap;
            for (var slice = 0; slice < depth; slice++)
            {
                var input = bytes.AsSpan(slice * sliceSize, sliceSize);
                var output = destination.Slice(slice * decodedSliceSize, decodedSliceSize);
                DecodeSlice(format, input, output, mip.SizeX, mip.SizeY, normalMap);
            }

            return payload;
        }

        return null;
    }

    private static void WriteUncompressed(EPixelFormat format, int channels, ReadOnlySpan<byte> input, Span<byte> output)
    {
        switch (format)
        {
            case EPixelFormat.PF_R8G8B8A8:
            case EPixelFormat.PF_A8R8G8B8:
                input.CopyTo(output);
                for (var i = 0; i < output.Length; i += 4)
                    (output[i], output[i + 2]) = (output[i + 2], output[i]);
                break;
            case EPixelFormat.PF_G16:
            case EPixelFormat.PF_G16R16:
                ExpandChannels(input, output, channels, ushort.MaxValue);
                break;
            case EPixelFormat.PF_R16F:
            case EPixelFormat.PF_R16F_FILTER:
            case EPixelFormat.PF_G16R16F:
            case EPixelFormat.PF_G16R16F_FILTER:
                ExpandChannels(input, output, channels, (Half) 1);
                break;
            case EPixelFormat.PF_R32_FLOAT:
            case EPixelFormat.PF_G32R32F:
                ExpandChannels(input, output, channels, 1f);
                break;
            default:
                input.CopyTo(output);
                break;
        }
    }

    private static void ExpandChannels<T>(ReadOnlySpan<byte> input, Span<byte> output, int channels, T opaque) where T : unmanaged
    {
        var source = MemoryMarshal.Cast<byte, T>(input);
        var destination = MemoryMarshal.Cast<byte, T>(output);
        for (int i = 0, j = 0; i < source.Length; i += channels, j += 4)
        {
            destination[j] = source[i];
            destination[j + 1] = channels == 2 ? source[i + 1] : source[i];
            destination[j + 2] = channels == 2 ? default : source[i];
            destination[j + 3] = opaque;
        }
    }

    private static void DecodeSlice(EPixelFormat format, ReadOnlySpan<byte> input, Span<byte> output, int width, int height, bool normalMap)
    {
        switch (format)
        {
            case EPixelFormat.PF_DXT1:
                Bc1.Decompress<ColorBGRA<byte>, byte>(input, width, height, output);
                break;
            case EPixelFormat.PF_DXT3:
                Bc2.Decompress<ColorBGRA<byte>, byte>(input, width, height, output);
                break;
            case EPixelFormat.PF_DXT5:
                Bc3.Decompress<ColorBGRA<byte>, byte>(input, width, height, output);
                break;
            case EPixelFormat.PF_BC4:
                Bc4.Decompress<ColorBGRA<byte>, byte>(input, width, height, output);
                break;
            case EPixelFormat.PF_BC5:
                Bc5.Decompress<ColorBGRA<byte>, byte>(input, width, height, output);
                if (normalMap)
                {
                    for (var i = 0; i < output.Length; i += 4)
                    {
                        output[i] = BCDecoder.GetZNormal(output[i + 2], output[i + 1]);
                    }
                }
                break;
            case EPixelFormat.PF_BC6H:
            case EPixelFormat.PF_BC6H_Signed:
                Bc6h.Decompress<ColorRGBA<Half>, Half>(input, width, height, format == EPixelFormat.PF_BC6H_Signed, output);
                break;
            case EPixelFormat.PF_BC7:
                Bc7.Decompress<ColorBGRA<byte>, byte>(input, width, height, output);
                break;
        }
    }
}
