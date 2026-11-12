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

## External audio decoders

PCM/OGG export and cooked audio export are available directly. Other cooked codecs can be converted to WAV with a matching native decoder. Windows `.exe` decoders cannot execute on macOS.

Mirror searches for native executable tools in:

1. `~/Library/Application Support/Mirror/.installations/.decoders`
2. The app bundle's `Contents/MacOS/Decoders` folder
3. `PATH`, `/opt/homebrew/bin`, and `/usr/local/bin`

`vgmstream-cli` handles the formats supported by that tool. Install it with `brew install vgmstream` if needed. Dedicated `radadec` and `binkadec` tools use the existing `-i <input> -o <output>` interface and must be macOS executables with execute permission. They are not included in this repository. Without the appropriate decoder, the original cooked RADA/BINKA file is retained and returned instead of WAV; vgmstream is not used as a RAD fallback.

## Windows builds

On Windows, with the .NET 10 SDK and the C++ build tools installed:

```powershell
dotnet build Mirror.sln -c Release -r win-x64
```

Windows builds retain the existing CMake/MSVC native build.
