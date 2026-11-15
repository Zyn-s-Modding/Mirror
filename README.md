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


## Editor package mappings

Mirror uses the profile's cooked mappings for game packages. For optional editor
packages it looks for a second mapping beside that file. For example, a profile
using `Fortnite-24.20-24939793-Android.usmap` loads
`Fortnite-24.20-24939793-Android.editor.usmap` for the editor companion packages.
Use editor mappings from the same build as the companion packages.

The repository includes an extractor for the Win64 Unreal 5.1 registration
layout used by the Fortnite 24.20 editor. Run it with Python 3.9 or later.

```sh
python3 Build/extract-editor-usmap.py \
  /path/to/UnrealEditorFortnite-Win64-Shipping.exe \
  /path/to/Fortnite-24.20-24939793-Android.usmap
```

Reload the profile after generating the sidecar. The extractor reports native
registrations it cannot resolve. Use `--show-unresolved` to see their names.
Mirror also reads custom serialization versions embedded in the sidecar.
For a matching cooked build, `--cooked-output /path/to/build.usmap` writes a
second mapping with editor-only fields filtered out and a matching editor
sidecar. Select `build.usmap` in the profile to use the pair. For Fortnite
24.20, use `GAME_UE5_1` with `PackageVersionUE5` set to `1009` in the profile.
For other engine builds, supply matching editor mappings directly or use
Reflection's `SchemaDump` commandlet with the matching editor.
