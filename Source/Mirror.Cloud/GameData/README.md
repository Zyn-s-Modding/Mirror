# Game data

What Mirror knows about games and engine classes that their files don't say themselves, kept here
as data so Mirror's code names no particular game, asset or class.

| File | Applies to |
| --- | --- |
| `Engine.json` | Every game. Rules for engine classes, such as how an editor companion's Niagara objects merge into the cooked ones. |
| `<Project>.json` | One game, picked by the project its files belong to (`FortniteGame.json` for Fortnite). Merged over `Engine.json`. |

A game with no file of its own gets only `Engine.json`, and everything game-specific (curve mapping,
widget tree sources, additive base poses) is simply absent for it.

The files are built into Mirror.Cloud. Comments (`//`) are allowed and say why each entry is there.

## Changing them without rebuilding

Put a file of the same name in a `GameData` folder inside Mirror's data folder
(`~/Library/Application Support/Mirror/GameData` on macOS, `%AppData%\Mirror\GameData` on Windows).
It is merged over the built-in one and read again whenever it changes:

- its values win over the built-in ones,
- its list entries go ahead of the built-in ones, so a rule there is matched first,
- an object with `"$replace": true` replaces the built-in object of that name whole.

For example, to describe another game's curve mapping, save `ShooterGame.json` there with
`{ "curveMapping": "/Game/Path/To/Mapping" }`.

## What each file can hold

| Key | Used by | Meaning |
| --- | --- | --- |
| `companionMerge.skipTypes` | raw exports | Cooked objects of these classes keep nothing from their editor companion. |
| `companionMerge.replacePropertiesTypes` | raw exports | Classes whose companion properties replace the cooked ones instead of filling gaps. |
| `companionMerge.unreliableWithoutEditorLayout` | raw exports | Properties, by class, left out when the build's editor layout is unknown. |
| `companionMerge.arrayKeys` | raw exports | Array properties merged by a key inside each entry (`key`, a path such as `Version.VersionGuid`). |
| `companionMerge.editorOnlyDataSuffix` | raw exports | Name suffix of an export holding another object's editor-only fields. |
| `preferSecondaryBuildFor` | build routing | Classes a secondary build answers for when it has the path too. |
| `curveMapping` | `/metadata`, DNA poses and morphs, curve mapping | Asset mapping an older head's curves to the current rig, when the caller names none. |
| `widgetTreeSources` | `/metadata` | Assets holding the widget trees of widgets only ever cooked inside them. |
| `additiveBasePoses` | animations | What additive animations were made over: `rules` (name pattern to poses, first match wins), `poseSets` (named lists a rule can use), and the naming habits `coreSuffix`, `aimOffsetMarker` and `baseBody`. |
