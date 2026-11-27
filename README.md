### Description
Mirror is an **extension** of [Reflection](https://github.com/JsonAsAsset/Reflection) that fetches almost every referenced asset for you, hands-free.

<div> 
   
   [![Discord](https://img.shields.io/badge/Join%20Discord-Collector?color=black&logo=discord&logoColor=white&style=for-the-badge)](https://discord.gg/xXEw4jc2UT)
   [![Buy Me a Coffee](https://img.shields.io/badge/Buy%20Me%20a%20Coffee-Ko--fi?color=black&logo=ko-fi&logoColor=white&style=for-the-badge)](https://ko-fi.com/tectory)
   [![Releases](https://img.shields.io/github/downloads/JsonAsAsset/Mirror/total?style=for-the-badge&color=black&label=Downloads)](https://github.com/JsonAsAsset/Mirror/releases)
</div>

<a name="installation"></a>
1. **Visit the Releases Page:**  
   Go to the [Releases page](/../../releases), and download the latest release.
2. **Setup the Application:**  
   Follow the setup process.
3. **Start a new Profile:**  
   Go to the Profiles tab (bottom left) and load a profile, or create one.
4. **Profit.**  

<a name="commands"></a>
## Git Commands
#### Clone
```
git clone https://github.com/JsonAsAsset/Mirror --recursive
```
#### Build
```
dotnet publish Source/Mirror -c Release --no-self-contained -r win-x64 -o "./Release" -p:PublishSingleFile=true -p:DebugType=None -p:DebugSymbols=false -p:IncludeNativeLibrariesForSelfExtract=true
```
#### macOS
```sh
git submodule update --init --recursive
bash Build/publish-macos.sh
```
Builds a self-contained app and ZIP for the current Mac. Use `bash Build/publish-macos.sh osx-x64` for Intel or `osx-arm64` for Apple Silicon. See [macOS setup, native codecs, and build instructions](docs/macos.md).

#### Update Libraries
```
Dependencies\update_libraries.bat
```
#### Update Lisence After Changes
```
python .github/Licensing/main.py
```


## CUE4Parse changes

Mirror never edits the CUE4Parse submodule. Its changes live in `Build/CUE4Parse`, each file at
the path it has inside CUE4Parse, and replace or add to the upstream files when CUE4Parse builds.
See [Build/CUE4Parse/README.md](Build/CUE4Parse/README.md). After updating the submodule, run
`bash Build/cue4parse-overrides.sh` to see what each override changes against upstream.

## Game data

What Mirror knows about one game (Fortnite's curve mapping, widget tree sources and additive base
poses) and the merge rules for engine classes are data in `Source/Mirror.Cloud/GameData`, not code.
A file of the same name in a `GameData` folder inside Mirror's data folder is merged over the
built-in one. See [Source/Mirror.Cloud/GameData/README.md](Source/Mirror.Cloud/GameData/README.md).

## Editor package mappings

Mirror uses the profile's cooked mappings for game packages. For optional editor
packages it looks for a second mapping beside that file: a profile using
`Game.usmap` loads `Game.editor.usmap` for the editor companion packages. Use
editor mappings from the same build as the companion packages.

When a build ships its editor beside the game (`<Project>/Binaries/Win64/UnrealEditor*`),
Mirror makes that file itself the first time the profile loads. It reads the
reflected types out of the editor binaries without loading or running them, and
works out from the binaries how their tables are laid out, so it isn't tied to
one engine version. The result is reused until the binaries change.

An `.editor.usmap` put there by hand is always used as it is. For a build without
its editor, dump one with Reflection's `SchemaDump` commandlet in the matching
editor.
