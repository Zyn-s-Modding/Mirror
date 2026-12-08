# CUE4Parse overrides

Mirror's changes to CUE4Parse. The submodule in `Dependencies/CUE4Parse` stays exactly at the
upstream commit it is pinned to, and nothing in it is edited.

Each file here sits at the path it has inside the CUE4Parse project, and `Directory.Build.targets`
compiles it in place of the upstream file at that path (or adds it, when upstream has none). To
change another CUE4Parse file, copy it here at the same path, start it with
`// Adapted from CUE4Parse, licensed under Apache-2.0.`, and edit the copy.

`bash Build/cue4parse-overrides.sh` lists the overrides and `bash Build/cue4parse-overrides.sh diff`
shows each one against upstream. Run it after moving the submodule to a newer CUE4Parse: the copies
have to pick up whatever upstream changed in the same files, and one upstream has caught up with can
be deleted.

## Layouts the data decides

A few structures changed in the engine without a version to mark the change, or depend on a cook
setting, so builds that report the same engine version write them differently and an unversioned
package says nothing about which. CUE4Parse reads them the way the version it is given writes them.

The overrides below read them the same way at every version: the version's layout is the first
guess, each candidate layout is checked against what has to come after it, and the version's layout
stands whenever the data doesn't clearly say otherwise. None of them names a game, a build or a
package version, and none of them is limited to one engine version. A game CUE4Parse has an entry
of its own for keeps the layout that entry gives it (`UE4/Versions/UnversionedLayout.cs`).

| File | Why |
| --- | --- |
| `UE4/Versions/UnversionedLayout.cs` (added) | Where the rule above is written down, and the test for a plain engine version. |
| `UE4/Assets/Exports/StaticMesh/DistanceFieldAtlas.cs` | The distance field's bounds and mips can each be FReal or float. FReal is tried before float, and the first layout that reads as a distance field is taken. |
| `UE4/Assets/Exports/StaticMesh/FStaticMeshRenderData.cs` | Render data can end with strip flags or not: whichever leaves UStaticMesh's tail where it should be. A mesh can start with a mobile minimum LOD that no config announces. |
| `UE4/Assets/Exports/StaticMesh/MeshCardRepresentation.cs` | Lumen card data can carry `bMostlyTwoSided` or not: the reading with more well-formed cards wins. |
| `UE4/Assets/Exports/SkeletalMesh/USkeletalMesh.cs` | The same mobile minimum LOD check for skeletal meshes, and LODs with or without the half-edge buffer: whichever ends the mesh where the export ends. |
| `UE4/Assets/Exports/SkeletalMesh/FStaticLODModel.cs` | Lets the skeletal mesh say whether the half-edge buffer is there. |
| `UE4/Assets/Exports/MobileMinLod.cs` (added) | Tells from the data whether a mesh's render data starts with a mobile minimum LOD. |
| `UE4/Assets/Exports/Nanite/FCluster.cs` | Nanite vertices in byte streams can come with precision and gap UV ranges (32 bytes a texture coordinate, its bits in the cluster) or packed float ones (8 bytes): the precision ones when they run up to the next cluster's ranges and their bits end the byte streams where the next cluster's start. |

## Other changes

| File | Why |
| --- | --- |
| `UE4/Assets/Exports/Nanite/FNaniteVertex.cs` | Unpacks a texture coordinate from precision and gap UV ranges in integers as the shader does, so a gap written with a length of -1 takes 1 off instead of adding 2^32. |
| `UE4/Objects/ControlRig/RigHierarchyElements.cs` | Reads control settings and parent constraints in the order rigs saved after the topology/data split write them (ControlRig `RigHierarchyTopology` on), so those rigs keep their bone parents. Control settings, offset and shape are public, and each parent constraint keeps its `ParentKey`. |
| `UE4/Objects/RigVM/ERigVMOpCode.cs` | Adds the `ExecuteCallable` op. |
| `UE4/Objects/RigVM/FRigVMByteCode.cs` | Reads `ExecuteCallable`, and callable names as FNames from `NativizedFunctionAsCallables` on. |
| `UE4/Objects/RigVM/FRigVMMemoryStorageStruct.cs` | Asks the property bag below for its values. |
| `UE4/Objects/StructUtils/FInstancedPropertyBag.cs` | Reads a property bag's values (RigVM memory) instead of skipping them. |

All of these are general fixes, so they could also be offered to CUE4Parse upstream. Each one that
lands there can be deleted here.
