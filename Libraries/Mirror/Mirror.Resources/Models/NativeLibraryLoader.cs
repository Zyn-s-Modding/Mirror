using System;
using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Threading.Tasks;

using CUE4Parse.Compression;
using CUE4Parse_Conversion.Textures;
using CUE4Parse_Conversion.Textures.BC;
using OodleDotNet;
using Serilog;

namespace Mirror.Resources.Models;

public static class NativeLibraryLoader
{
    // The SDK binary is universal (arm64 and x86_64). OodleUE's clang release archives
    // contain Linux ELF libraries, so they must not be used on macOS.
    public const string MacOodleFileName = "liboo2coremac64.2.9.10.dylib";
    private const string MacOodleUrl = "https://raw.githubusercontent.com/WorkingRobot/OodleUE/main/Engine/Source/Programs/Shared/EpicGames.Oodle/Sdk/2.9.10/mac/lib/" + MacOodleFileName;
    private const string MacOodleSha256 = "b09af35f6b84a61e2b6488495c7927e1cef789b969128fa1c845e51a475ec501";
    private static readonly HttpClient Client = new() { Timeout = TimeSpan.FromSeconds(60) };
    private static readonly object LoadLock = new();
    private static Task? loadTask;

    public static Task Load(DirectoryInfo runtimeFolder)
    {
        lock (LoadLock)
        {
            // Allow a failed download to be retried by the next profile load.
            if (loadTask is null || loadTask.IsFaulted || loadTask.IsCanceled)
                loadTask = LoadCore(runtimeFolder);
            return loadTask;
        }
    }

    public static async Task Preload(DirectoryInfo runtimeFolder)
    {
        try { await Load(runtimeFolder); }
        catch (Exception exception) { Log.Warning(exception, "Native libraries will be retried when a profile is loaded"); }
    }

    private static async Task LoadCore(DirectoryInfo runtimeFolder)
    {
        runtimeFolder.Create();
        // Keep the volume-aware managed decoders. CUE4Parse automatically uses its
        // portable AssetRipper decoder for formats that need Detex on Windows.
        TextureDecoder.UseAssetRipperTextureDecoder = false;

        if (OperatingSystem.IsMacOS())
        {
            var path = Path.Combine(runtimeFolder.FullName, MacOodleFileName);
            if (!File.Exists(path))
            {
                var data = await Client.GetByteArrayAsync(MacOodleUrl);
                var hash = Convert.ToHexString(SHA256.HashData(data));
                if (!hash.Equals(MacOodleSha256, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("The downloaded macOS Oodle library failed its checksum check.");

                var temporaryPath = path + ".download";
                await File.WriteAllBytesAsync(temporaryPath, data);
                File.Move(temporaryPath, path, overwrite: true);
            }
            OodleHelper.Initialize(new Oodle(path));
            // CUE4Parse's default zlib decompressor is portable; no Windows zlib DLL
            // or Detex DLL is needed on macOS.
            return;
        }

        var oodlePath = Path.Combine(runtimeFolder.FullName, OodleHelper.OodleFileName);
        if (!File.Exists(oodlePath)) await OodleHelper.DownloadOodleDllAsync(ref oodlePath);
        OodleHelper.Initialize(oodlePath);

        if (OperatingSystem.IsWindows())
        {
            var zlibPath = Path.Combine(runtimeFolder.FullName, ZlibHelper.DllName);
            if (!File.Exists(zlibPath)) await ZlibHelper.DownloadDllAsync(zlibPath);
            ZlibHelper.Initialize(zlibPath);

            var detexPath = Path.Combine(runtimeFolder.FullName, DetexHelper.DLL_NAME);
            if (!File.Exists(detexPath)) await DetexHelper.LoadDllAsync(detexPath);
            DetexHelper.Initialize(detexPath);
        }
    }
}
