using System;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net.Http;
using System.Reflection;
using System.Threading;

using Serilog;

namespace Mirror.Resources.Utilities;

public static class AudioUtilities
{
    /* Formats anything downstream can be expected to open on its own */
    private const string Wav = "wav";
    private const string Ogg = "ogg";

    /* Covers the formats without a decoder of their own, when one has been put in the folder */
    private static string ExecutableSuffix => OperatingSystem.IsWindows() ? ".exe" : string.Empty;
    private static string VgmStream => "vgmstream-cli" + ExecutableSuffix;

    /* The ones this build carries a decoder for, and that nothing else reads */
    private static readonly string[] RadFormats = ["rada", "binka"];

    public static DirectoryInfo DecodersFolder => Globals.AudioDecodersFolder;

    private static readonly object DecodersLock = new();
    private static bool ExtractedDecoders;

    /* What the format actually is, as a file extension */
    public static string ExtensionFor(string? audioFormat)
    {
        return audioFormat?.ToUpperInvariant() switch
        {
            "RADA" => "rada",
            "BINKA" => "binka",
            "WEM" => "wem",
            "AT9" => "at9",
            "OPUS" => "opus",
            "ADPCM" => "adpcm",
            "PCM" or "WAV" => Wav,
            "OGG" => Ogg,
            null or "" => Ogg,
            _ => audioFormat.ToLowerInvariant()
        };
    }

    /* Whether the format is already something to hand over as it is */
    public static bool IsReadable(string? audioFormat)
    {
        var extension = ExtensionFor(audioFormat);

        return extension is Wav or Ogg;
    }

    /* Writes out the decoders that ship inside the build, once per run.
     *
     * Carried as embedded resources rather than fetched, so a first import doesn't depend on the
     * network or on anything being put in place by hand. */
    private static void ExtractShippedDecoders()
    {
        if (!OperatingSystem.IsWindows() || ExtractedDecoders) return;
        ExtractedDecoders = true;

        var assembly = Assembly.GetExecutingAssembly();

        foreach (var resource in assembly.GetManifestResourceNames().Where(name => name.EndsWith("dec.exe", StringComparison.OrdinalIgnoreCase)))
        {
            var name = resource[(resource.LastIndexOf("Dependencies.", StringComparison.OrdinalIgnoreCase) + "Dependencies.".Length)..];
            var target = new FileInfo(Path.Combine(DecodersFolder.FullName, name));

            try
            {
                using var stream = assembly.GetManifestResourceStream(resource);
                if (stream is null) continue;

                /* Length is enough to notice a build carrying a newer one */
                if (target.Exists && target.Length == stream.Length) continue;

                DecodersFolder.Create();

                using var file = new FileStream(target.FullName, FileMode.Create, FileAccess.Write);
                stream.CopyTo(file);

                Log.Information($"Wrote out audio decoder {target.Name}");
            }
            catch (Exception exception)
            {
                /* One already in place and locked is not worth failing an import over */
                Log.Warning($"Failed to write out {target.Name}: {exception.Message}");
            }
        }
    }

    /* Decoder for a format, null when there isn't one to be found. */
    private static (FileInfo File, bool UsesVgmStream)? FindDecoder(string extension)
    {
        lock (DecodersLock)
        {
            ExtractShippedDecoders();

            var dedicated = FindExecutable($"{extension}dec" + ExecutableSuffix);
            if (dedicated is not null) return (dedicated, false);

            /* RAD's formats read by their own decoder and by nothing else, so handing one to
             * vgmstream is a crash and a misleading failure rather than a fallback */
            if (RadFormats.Contains(extension))
            {
                Log.Warning($"Missing {extension}dec{ExecutableSuffix}, .{extension} can only be decoded by it");

                return null;
            }

            var vgmStream = FindExecutable(VgmStream);
            return vgmStream is not null ? (vgmStream, true) : null;
        }
    }

    private static FileInfo? FindExecutable(string name)
    {
        // Finder-launched applications do not inherit a shell's Homebrew PATH.
        var folders = new[] { DecodersFolder.FullName, Path.Combine(AppContext.BaseDirectory, "Decoders") }
            .Concat((Environment.GetEnvironmentVariable("PATH") ?? string.Empty).Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            .Concat(OperatingSystem.IsMacOS() ? new[] { "/opt/homebrew/bin", "/usr/local/bin" } : Array.Empty<string>());
        foreach (var folder in folders.Distinct())
        {
            var file = new FileInfo(Path.Combine(folder, name));
            if (!file.Exists) continue;
            if (!OperatingSystem.IsWindows() && (File.GetUnixFileMode(file.FullName) &
                (UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute)) == 0) continue;
            return file;
        }
        return null;
    }

    /* Converts a cooked sound to wav next to where it came from. */
    public static bool TryConvertToWav(string sourcePath, out string wavPath)
    {
        wavPath = string.Empty;

        if (!File.Exists(sourcePath)) return false;

        var extension = Path.GetExtension(sourcePath).TrimStart('.').ToLowerInvariant();

        if (extension == "opus" && TryUe4OpusToWav(sourcePath, out wavPath)) return true;

        var decoder = FindDecoder(extension);
        if (decoder is null)
        {
            Log.Warning($"No decoder for .{extension} in {DecodersFolder.FullName}, left as it was cooked");

            return false;
        }

        var target = Path.ChangeExtension(sourcePath, ".wav");

        try
        {
            /* vgmstream takes its output first and the input last, the dedicated decoders are -i/-o */
            var start = new ProcessStartInfo
            {
                FileName = decoder.Value.File.FullName,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            if (!decoder.Value.UsesVgmStream)
            {
                start.ArgumentList.Add("-i");
                start.ArgumentList.Add(sourcePath);
            }
            start.ArgumentList.Add("-o");
            start.ArgumentList.Add(target);
            if (decoder.Value.UsesVgmStream) start.ArgumentList.Add(sourcePath);
            using var process = Process.Start(start);

            if (process is null) return false;

            /* Bounded because a decoder that never returns would hold the request open with it */
            if (!process.WaitForExit(30_000))
            {
                process.Kill(true);
                Log.Warning($"{decoder.Value.File.Name} timed out on {Path.GetFileName(sourcePath)}");

                return false;
            }

            if (process.ExitCode != 0 || !File.Exists(target))
            {
                /* A negative code is the process ending on a Windows status rather than answering,
                 * which usually means it never started: 0xC0000135 is a missing dll beside it */
                var reason = process.ExitCode < 0
                    ? $"didn't start (0x{process.ExitCode:X8}), check its dependencies are beside it"
                    : $"exited {process.ExitCode}";

                Log.Warning($"{decoder.Value.File.Name} {reason} on {Path.GetFileName(sourcePath)}");

                return false;
            }
        }
        catch (Exception exception)
        {
            Log.Warning($"Failed to decode {Path.GetFileName(sourcePath)}: {exception.Message}");

            return false;
        }

        wavPath = target;

        return true;
    }

    /* Decodes an Ogg Vorbis file to 16-bit PCM wav beside it. UE4's sound factory reads wav and
     * nothing else (Ogg import only arrived in UE5), and Vorbis is what UE4 titles cook, so this is
     * done here rather than left to a decoder that has to be installed by hand. */
    public static bool TryVorbisToWav(string sourcePath, out string wavPath)
    {
        wavPath = string.Empty;
        if (!File.Exists(sourcePath)) return false;

        var target = Path.ChangeExtension(sourcePath, ".wav");
        try
        {
            using var reader = new NVorbis.VorbisReader(sourcePath);
            var channels = reader.Channels;
            var sampleRate = reader.SampleRate;
            if (channels <= 0 || sampleRate <= 0) return false;

            using var output = new FileStream(target, FileMode.Create, FileAccess.Write);
            using var writer = new BinaryWriter(output);

            /* RIFF header, sizes patched once the data length is known */
            writer.Write("RIFF"u8);
            writer.Write(0);
            writer.Write("WAVE"u8);
            writer.Write("fmt "u8);
            writer.Write(16);
            writer.Write((short) 1);
            writer.Write((short) channels);
            writer.Write(sampleRate);
            writer.Write(sampleRate * channels * 2);
            writer.Write((short) (channels * 2));
            writer.Write((short) 16);
            writer.Write("data"u8);
            writer.Write(0);

            var buffer = new float[sampleRate * channels];
            long dataBytes = 0;
            int read;
            while ((read = reader.ReadSamples(buffer, 0, buffer.Length)) > 0)
            {
                for (var i = 0; i < read; i++)
                    writer.Write((short) Math.Round(Math.Clamp(buffer[i], -1f, 1f) * short.MaxValue));
                dataBytes += read * 2L;
            }

            writer.Seek(4, SeekOrigin.Begin);
            writer.Write((int) (36 + dataBytes));
            writer.Seek(40, SeekOrigin.Begin);
            writer.Write((int) dataBytes);
        }
        catch (Exception exception)
        {
            Log.Warning($"Failed to decode {Path.GetFileName(sourcePath)} as Vorbis: {exception.Message}");
            try { File.Delete(target); } catch { /* a partial file is only left behind */ }
            return false;
        }

        wavPath = target;
        return true;
    }

    public static bool TryUe4OpusToWav(string sourcePath, out string wavPath)
    {
        wavPath = string.Empty;
        if (!File.Exists(sourcePath)) return false;

        var data = File.ReadAllBytes(sourcePath);
        if (data.Length < 17 || !data.AsSpan(0, 8).SequenceEqual("UE4OPUS\0"u8)) return false;

        var sampleRate = BitConverter.ToUInt16(data, 8);
        var trueSampleCount = BitConverter.ToUInt32(data, 10);
        var channels = data[14];
        var frames = BitConverter.ToUInt16(data, 15);
        if (channels is < 1 or > 2 || sampleRate == 0) return false;

        var target = Path.ChangeExtension(sourcePath, ".wav");
        try
        {
            var decoder = Concentus.OpusCodecFactory.CreateDecoder(sampleRate, channels);
            var maxFrame = sampleRate * 120 / 1000;
            var pcm = new short[maxFrame * channels];
            var totalSamples = (long) trueSampleCount * channels;

            using var output = new FileStream(target, FileMode.Create, FileAccess.Write);
            using var writer = new BinaryWriter(output);

            writer.Write("RIFF"u8);
            writer.Write(0);
            writer.Write("WAVE"u8);
            writer.Write("fmt "u8);
            writer.Write(16);
            writer.Write((short) 1);
            writer.Write((short) channels);
            writer.Write((int) sampleRate);
            writer.Write(sampleRate * channels * 2);
            writer.Write((short) (channels * 2));
            writer.Write((short) 16);
            writer.Write("data"u8);
            writer.Write(0);

            long written = 0;
            var position = 17;
            for (var frame = 0; frame < frames && position + 2 <= data.Length && written < totalSamples; frame++)
            {
                var size = BitConverter.ToUInt16(data, position);
                position += 2;
                if (position + size > data.Length) break;

                var decoded = decoder.Decode(data.AsSpan(position, size), pcm, maxFrame) * channels;
                position += size;

                var take = (int) Math.Min(decoded, totalSamples - written);
                for (var i = 0; i < take; i++) writer.Write(pcm[i]);
                written += take;
            }

            if (written == 0) throw new InvalidDataException("no frames decoded");

            writer.Seek(4, SeekOrigin.Begin);
            writer.Write((int) (36 + written * 2));
            writer.Seek(40, SeekOrigin.Begin);
            writer.Write((int) (written * 2));
        }
        catch (Exception exception)
        {
            Log.Warning($"Failed to decode {Path.GetFileName(sourcePath)} as UE4 Opus: {exception.Message}");
            try { File.Delete(target); } catch { }
            return false;
        }

        Log.Information($"Decoded UE4 Opus {Path.GetFileName(sourcePath)} to wav");
        wavPath = target;
        return true;
    }

    /* Mime type for a format, so a response says what it is carrying */
    public static string MimeTypeFor(string? audioFormat)
    {
        return ExtensionFor(audioFormat) switch
        {
            Wav => "audio/wav",
            "adpcm" => "audio/adpcm",
            "opus" => "audio/opus",
            "wem" => "application/vnd.wwise.wem",
            "rada" => "audio/vnd.rad.rada",
            "binka" => "audio/vnd.rad.binka",
            "at9" => "audio/vnd.sony.at9",
            _ => "audio/ogg"
        };
    }
}
