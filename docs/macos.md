# Mirror on macOS

Mirror uses the existing Avalonia views, styles, assets, and application logic on macOS. The build supports Apple Silicon (`osx-arm64`) and Intel (`osx-x64`) on macOS 14 or later.

## Build and launch

Install the .NET 10 SDK and Xcode Command Line Tools (`xcode-select --install`), then from the repository root:

```sh
git submodule update --init --recursive
bash Build/publish-macos.sh
open artifacts/osx-arm64/Mirror.app
```

The script selects the current Mac's architecture by default. To build explicitly:

```sh
bash Build/publish-macos.sh osx-arm64
bash Build/publish-macos.sh osx-x64
```

Each produces `artifacts/<runtime>/Mirror.app` and `Mirror-<runtime>.zip`. The app includes its .NET runtime; users do not need an SDK to run it. It can be copied into Applications. Local bundles are ad hoc signed, not notarized. Public distribution requires Developer ID signing and notarization.

For development:

```sh
dotnet run --project Source/Mirror
```

Settings, profiles, downloads, and logs live under `~/Library/Application Support/Mirror`.

## Platform integration

- File and folder pickers use Avalonia's native storage provider. Reveal-profile actions use Finder.
- The dark palette is fixed independently of the system theme, including the default text foreground. Fluent icons use outlines from the original pinned fonts so macOS color-font rendering cannot paint them black.
- The existing title bar and UI styling are retained. Command+E opens the profile editor on macOS; Control+E remains available.
- Windows taskbar progress and jump lists run only on Windows. Recent profiles remain available through the Profiles screen on macOS.
- Epic launcher manifests and Unreal's `~/Library/Application Support/Epic/UnrealEngine/Install.ini` are used for discovery. Standard shared engine install locations and the existing manual engine selection are also supported.
- Unreal plugins compile through `Engine/Build/BatchFiles/Mac/Build.sh` with the `Mac` target. Compiling a real project still requires its matching Unreal installation and Xcode toolchain.
- Valorant's Windows registry detector runs only on Windows. Profiles can still be created manually for accessible game archives.
- Updates select the matching Mac architecture or a universal package. When a release has no compatible package, the button opens its release page. ZIP updates preserve app permissions and launch `Mirror.app`.

## Native asset support

The app downloads the universal macOS Oodle SDK library on first launch, verifies its SHA-256, and caches it in the data directory's `.runtime` folder. Profile loading waits for initialization and retries a failed download on the next attempt. An internet connection is needed for this first download; subsequent launches use the cached library. Zlib and textures use CUE4Parse's portable decoding paths.

The universal macOS ACL animation library is compiled from the pinned CUE4Parse/ACL sources using Apple's compiler. `Build/MacNatives.targets` overrides the Windows-oriented native build from the parent repository, writes output under `.artifacts`, and copies the dylib into the app. The old ACL headers need a narrowly scoped Clang diagnostic compatibility flag; no source patches are applied.

**No submodule revisions or files are changed by this port. No dependency fork is required.**

## RADA audio

Mirror converts cooked Unreal Engine RADA SoundWaves to 16-bit PCM WAV during saved audio exports, including Reflection imports, when the native `radadec` helper is bundled. The helper supports both Apple Silicon and Intel. Published apps with the helper can decode RADA offline without an Unreal Engine installation.

To include the helper in a build, use `Engine/Source/Runtime/RadAudioCodec/SDK` from an Unreal Engine source checkout. The build uses the SDK's macOS static libraries when present and otherwise compiles the decoder sources with Xcode's compiler. [Unreal Engine source access](https://www.unrealengine.com/ue-on-github)

```sh
MIRROR_RADA_SDK=/path/to/UnrealEngine/Engine/Source/Runtime/RadAudioCodec/SDK \
  bash Build/publish-macos.sh
```

For repeat local builds, the build also looks in `.artifacts/rada-sdk` for the SDK. A build without the SDK can use an external `radadec`. The standalone helper accepts `radadec -i input.rada -o output.wav`.

## BINKA audio

Bink Audio SoundWaves, which most Fortnite builds up to UE 5.4 cook, convert the same way through the bundled `binkadec` helper. It reads Unreal's cooked BINKA container, including the seek tables at the start of each streamed chunk, and writes 16-bit PCM WAV. It supports both Apple Silicon and Intel.

To include the helper in a build, use `Engine/Source/Runtime/BinkAudioDecoder/SDK/BinkAudio` from an Unreal Engine installation or source checkout. The build uses the SDK's universal `Lib/libbinka_ue_decode_osx_static.a` when present and otherwise compiles the decoder sources in `Src` with Xcode's compiler.

```sh
MIRROR_BINKA_SDK=/path/to/UnrealEngine/Engine/Source/Runtime/BinkAudioDecoder/SDK/BinkAudio \
  bash Build/publish-macos.sh
```

For repeat local builds, copy the SDK's decoder headers (`Include/binka_ue_decode.h`, `Include/binka_ue_file_header.h`), its macOS library, and its decoder sources into `.artifacts/binka-sdk`, which the build checks when `MIRROR_BINKA_SDK` is not set. The standalone helper accepts `binkadec -i input.binka -o output.wav`. Sounds with more than two channels follow Unreal's stereo-pair stream layout. Only mono and stereo have been checked against cooked game data.

## External audio decoders

PCM/OGG export and cooked audio export are available directly. Other cooked codecs can be converted to WAV with a matching native decoder. Windows `.exe` decoders cannot execute on macOS.

Mirror searches for native executable tools in:

1. `~/Library/Application Support/Mirror/.installations/.decoders`
2. The app bundle's `Contents/MacOS/Decoders` folder
3. `PATH`, `/opt/homebrew/bin`, and `/usr/local/bin`

`vgmstream-cli` handles the formats supported by that tool. Install it with `brew install vgmstream` if needed. A build without the bundled helpers can use an external `radadec` or `binkadec` with the same `-i <input> -o <output>` interface. Dedicated decoders must be macOS executables with execute permission. Mirror uses dedicated decoders for RADA and BINKA. If the decoder is unavailable or conversion fails, Mirror returns the original cooked file.

## Windows builds

On Windows, with the .NET 10 SDK and the C++ build tools installed:

```powershell
dotnet build Mirror.sln -c Release -r win-x64
```

Windows builds retain the existing CMake/MSVC native build.
