# Cooked Material Reconstruction (UE 5.7, BET)

Goal: importing a cooked `UMaterial` through Reflection yields a material whose node graph is
functionally equivalent to the original. The original node layout, comments, reroutes and function
boundaries are not recoverable; settings, parameters, textures and per-pin math are.

## Verified facts (Backrooms: Escape Together, UE 5.7.4)

- Packages are unversioned. Mappings: `D:/UE/Mappings/Backrooms Escape Together.usmap`.
- Shader maps parse with `Provider.ReadShaderMaps = true`. Each cooked material carries one
  `FMaterialResource` per platform: `SP_PCD3D_SM5` and `SP_PCD3D_SM6`.
- `CachedExpressionData` survives: parameter names per type (`RuntimeEntries[n]`), default values,
  referenced textures, function infos, `PropertyConnectedMask` (bit per `EMaterialProperty`).
- `MaterialCompilationOutput.UniformExpressionSet` survives: UE5 preshader bytecode
  (`UniformPreshaderData`), `UniformNumericParameters` with defaults and buffer offsets, texture
  parameter tables.
- Shader code lives in IoStore shader libraries
  `BET/Content/ShaderArchive-<Chunk>-PCD3D_SM5-PCD3D_SM5.ushaderbytecode` (and SM6). The shader map
  is found by `ShaderMap.ResourceHash` in `FIoStoreShaderCodeArchive.ShaderMapHashes`; shader
  `ResourceIndex` i is `ShaderIndices[entry.ShaderIndicesOffset + i]`. Code is in Oodle-compressed
  shader-group IoStore chunks (`ShaderGroupIoHashes`), sliced by `UncompressedOffsetInGroup`.
- Each blob is a UE header, a standard `DXBC` container (size at +24), then UE optional data.
  SM5 is DXBC/SM5.0 bytecode, SM6 is DXIL inside a DXBC container.
- BET uses the legacy deferred GBuffer (no Substrate): `SV_Target0` scene color (emissive),
  `1` GBufferA (normal, per-object data), `2` GBufferB (metallic, specular, roughness, shading
  model), `3` GBufferC (base color, AO). Encoding: `Engine/Shaders/Private/DeferredShadingCommon.ush`
  `EncodeGBuffer`.
- The Material uniform buffer is the cbuffer whose row count equals
  `UniformPreshaderBufferSize`; preshader fields map buffer offsets to parameters.
- Engine code around the material math: DBuffer decal blending (`t1..t3` + primitive flag),
  View debug overrides (`DiffuseOverrideParameter`, `SpecularOverrideParameter`), dithered
  quantization, normal encoding. These are removed by evaluating engine uniforms at their runtime
  defaults and taking the no-decal path.

## Phase 1 implementation (CUE4Parse)

| File | Purpose |
| --- | --- |
| `UE4/Shaders/FShaderLibraryResolver.cs` | shader map + resource index -> shader blob from IoStore libraries |
| `UE4/Assets/Exports/Material/MaterialPreshader.cs` | UE 5.7 preshader decoder (expression trees, buffer slot map, evaluation) |
| `UE4/Shaders/Dxbc/DxbcShader.cs` | UE D3D blob: resource table maps, ISGN/OSGN, SHEX, uniform buffer names (`u` optional data) |
| `UE4/Shaders/Dxbc/DxbcProgram.cs` | SM5 instruction decoder (relative indices, icb, extended tokens) |
| `UE4/Shaders/Dxbc/ShaderExpression.cs` | hash-consed scalar expression DAG with folding/simplification and rewriting |
| `UE4/Shaders/Dxbc/DxbcSymbolicExecutor.cs` | symbolic execution with if/else merge, loop unrolling, early return, discard |
| `UE4/Shaders/Dxbc/ViewUniformLayout57.cs` | `FViewUniformShaderParameters` layout generated from `SceneView.h` |
| `UE4/Assets/Exports/Material/Reconstruction/MaterialShaderBinder.cs` | engine defaults, material buffer, texture registers, GPUScene primitive fields |
| `UE4/Assets/Exports/Material/Reconstruction/MaterialShaderAnalyzer.cs` | base pass PS choice, engine idioms, VT idiom, GBuffer -> pins |

Verified encodings:

- Preshader: opcode byte; `Parameter` uint16 index; `Constant` = `EValueType` byte + components;
  names are uint16 indices into `Names`; `ComponentSwizzle` = count + 4 indices; texture
  properties = name, int32 index, uint8 association, int32 texture index. All 762 BET material
  resources decode.
- UE header before DXBC: `ResourceTableBits`, then count-prefixed maps (SRV, Sampler, UAV,
  layout hashes, texture, uniform buffer). Tokens are `ub:8 | resource:16 | bind:8`. Optional
  data `u` lists bound uniform buffers (`View`, `Material`, `Scene`, `OpaqueBasePass`, ...).
- Material buffer resources: standard texture/sampler pairs (Standard2D, Cube, Array2D, ArrayCube,
  Volume), external textures, VT page tables (PageTable0, [PageTable1], Indirection per stack),
  VT physical SRV/sampler pairs per virtual parameter, then the two world-group samplers.
- Material constants: VT uniforms (2 rows per stack + 1 row per virtual texture) precede the
  preshader block.
- View rows: `PreExposure` c156.z, `DiffuseOverrideParameter` c157, `SpecularOverrideParameter`
  c158, `NormalOverrideParameter` c159, `RoughnessOverrideParameter` c160.xy,
  `AmbientOcclusionOverrideParameter` c160.zw, `ShowDecalsMask` c219.w,
  `MaterialMaxEmissiveValue` c319.z.

### Translucent and special cases (371 BET materials: all clean)

| File | Purpose |
| --- | --- |
| `UE4/Shaders/Dxbc/UniformLayout.cs` | shared member/resource layout + row/component resolver |
| `UE4/Shaders/Dxbc/PassUniformLayouts57.cs` | `TranslucentBasePass`, `OpaqueBasePass`, `VirtualShadowMap` layouts generated from Renderer headers (nested structs flattened) |

- Pass UB resource indices follow member order (verified: `r22` = `Shared.Fog.IntegratedLightScattering`,
  `r88` = `EyeAdaptationBuffer`); row 80.x = `Shared.Fog.ApplyVolumetricFog`.
- Fog: `ApplyVolumetricFog`, local fog volume count = 0; vertex fog interpolant is detected as the
  `TEXCOORDn` whose `.w` scales every color channel and is replaced by (0,0,0,1).
- Forward light counts (`NumLocalLights`, `NumReflectionCaptures`, directional) = 0 so light loops vanish
  (`umin(x,0)`, `ult(x,0)`, `uge(x,0)` fold).
- Base pass selection skips `DistortionPass`/velocity/depth shaders.
- Lit translucency: the dev-shader override factors are kept symbolic as anchors
  (`DiffuseOverrideParameter.w`, `SpecularOverrideParameter.w`, `RoughnessOverrideParameter.y`,
  `AmbientOcclusionOverrideParameter.y`, `NormalOverrideParameter.w`). `X * anchor.w + anchor.xyz[c]`
  yields DiffuseColor/SpecularColor/Roughness/AO per channel. SpecularColor `K + M*(B - K)` gives
  BaseColor, Metallic and Specular (`K = 0.08 * Specular`). Emissive = color with anchor scales 0 and
  engine lighting sources (lighting volume, Lumen GI, sky light, reflection, forward shadows) 0.
- Without anchors (volumetric non-directional), lighting is removed and a warning is recorded.
- `View.MinRoughness` clamp is stripped from Roughness.
- Material sources that are real nodes, not leaks: `View.PerlinNoise*` (Noise), SceneDepth/SceneColor/
  CustomDepth, `EyeAdaptationBuffer`, `MaterialCollectionN` (MPC), `Primitive` UB,
  `PerInstanceCustomData[i]` (GPUScene payload `Scene.r1[CUSTOM_DATA_OFFSET + k]`, default value carried
  as the leaf argument).
- Thin translucent: Opacity/TransmittanceColor are folded by the compiler into the transmittance;
  exposed as `DualBlendTransmittance` with a warning.
- Loops with a data-dependent exit become pure functions: every value the loop writes is
  `loop(id, slot, live-ins...)`, where live-ins are the temps read before a definite write in the body.
  `DxbcExecutionResult.Loops` keeps the body range, live-in registers and written slots so phase 2 can
  emit the body as a Custom node. Loops touching UAVs or indexable temps stay opaque.
- `PoolRoomsWater_Material`: the loop is the Water plugin's `GetAllGerstnerWavesNew`; live-ins are
  WaveDataIndex/NumWaves from `View.WaterIndirection[WAVE_PARAM_INDEX * 2]`, the wave data offset from
  `View.WaterData[0].y`, time (MPC) and world position. `View.WaterData`/`WaterIndirection` count as
  material sources (Water plugin nodes).

## Phase 2: graph emission and import

| File | Purpose |
| --- | --- |
| `UE4/Assets/Exports/Material/Reconstruction/MaterialGraphEmitter.cs` | pin DAG -> editor-format `MaterialEditorOnlyData` + `MaterialExpression*` exports |
| `Source/Mirror.Cloud/Controllers/MaterialController.cs` | `GET /api/export/material/reconstructed?path=...&refresh=` (cached per build/path) |
| Reflection `Private/Importers/Types/Materials/MaterialImporter.cpp` | asks for the reconstruction when the cooked material lists no expressions |
| Reflection `Modules/Cloud/Cloud.h` | `Cloud::Export::GetReconstructedMaterialBlocking` |

Response: `{"exports":[MaterialEditorOnlyData, MaterialExpression...], "warnings":[...], "opacityMaskClipValue"?, "path"}`.
References are `{"ObjectName":"MaterialExpressionX'<Mat>:<Name>'","ObjectPath":"<pkg>.<n>"}`, resolved by name.

Mapping:

- Preshader trees -> Scalar/VectorParameter (defaults), constants, math nodes; `SelectionColor` -> 0.
- Material textures -> `TextureSample[Parameter2D|Cube|2DArray|Volume]` with the referenced texture,
  sampler type from compression/sRGB/VT, mip mode from `sample_l`/`sample_b`/`sample_d`; channel = output 1 + c.
  Normal-map unpack (`2x-1`, `sqrt(1-dot)`) and the engine normalize collapse to the sample's RGB.
- Interpolants: `TEXCOORD0..7` -> TextureCoordinate, `COLOR` -> VertexColor, `TEXCOORD9`
  (PixelPositionExcludingWPO) -> WorldPosition (camera relative, no offsets), `TEXCOORD10/11` -> tangent/normal.
- `SVPositionToTranslatedWorld * SvPosition / w` -> WorldPosition (camera relative); `+ -RelativePreViewTranslation`
  -> absolute WorldPosition; `ViewTilePosition` = 0 (BET maps sit in tile 0); camera origin -> CameraPositionWS.
- GPUScene/primitive -> ObjectPositionWS/ActorPositionWS/ObjectRadius; MPC rows -> CollectionParameter;
  `PerInstanceCustomData[i]` -> PerInstanceCustomData; `View.GameTime` -> Time.
- Float compares -> If; integer/bit ops, other View members and engine resources -> Custom HLSL (valid in any pass).
- Thin translucent: `DualBlendTransmittance` -> ThinTranslucentMaterialOutput.TransmittanceColor (exact when Opacity = 0).
- Layout: X = -320 * depth from the pins, Y stacked per column.

Survey (371 BET materials): all emit, 23 with warnings (13 thin translucent with Opacity folded into the
transmittance, 5 coverage-derived Opacity, 3 unanchored lit translucency, water loop placeholder, one Cascade SubUV).

## Phase 3: engine material functions

Cooked `MaterialFunction` packages are shells (name, `StateId`, `bExposeToLibrary`); the call graphs are
inlined into each shader. Each cooked material still lists every call site in
`CachedExpressionData.FunctionInfos` (one entry per call, nested ones included).

| File | Purpose |
| --- | --- |
| `Reconstruction/MaterialFunctionLibrary.cs` | loads uncooked `/Engine/Functions` graphs from the local engine install and evaluates each output into an `Sx` pattern (`fnin` wildcards per input lane, `sem` leaves for TexCoord/WorldPosition/VertexNormalWS/Time, wildcard textures); one pattern per static bool combination |
| `Reconstruction/MaterialFunctionMatcher.cs` | unifies a pattern with the material DAG (commutative ops, `dot` halves, `a/b` vs `a*rcp(b)`, preshader slots expanded), folded constant inputs become equations solved numerically and verified |
| `Reconstruction/MaterialGraphEmitter.Functions.cs` | candidate search over the listed functions, lane grouping into calls, `MaterialFunctionCall` emission with `FunctionInputs[].ExpressionInputId` / `FunctionOutputs[].ExpressionOutputId` |
| Reflection `MaterialGraph.cpp` `RebuildFunctionCalls` | `UpdateFromFunctionResource()`, then reconnects inputs and remaps output indices by id |

Rules: a call needs pattern ops >= 3 (negation not counted); calls per function are capped by the
material's `FunctionInfos` count, best coverage first; texture inputs bound to virtual textures are skipped;
an input equal to the function's preview default (value or semantic node) is left unconnected.
The engine is found through `MIRROR_ENGINE_DIR`, the launcher key, or the per-user Builds key for the game's version.

Pin order for equal `SortPriority` is not reproducible offline (128 tied lists in the engine content: reversed
expression order explains 104), hence the id remap on import.

Mounts: `/Engine/Functions/` -> `Engine/Content/Functions`, `/Water/` -> `Engine/Plugins/Experimental/Water/Content`,
`/InterchangeAssets/` -> `Engine/Plugins/Interchange/Assets/Content`. BET cooks Water content, so the project enables
the Water plugin (off by default) for the calls to load on import.

Game (`/Game`) functions are not reconstructed: the cooked shell has no inputs, outputs or body, and nothing
but the call count ties a repeated computation to a name. Naming by count was tried and rejected: in
M_Head_Baked the only unique count match (7 calls of MF_Variation) was the Z reconstruction the normal sampler type adds to 7 normal-map
samples; scalarized vector lanes also repeat (2 or 3 copies) and collide with real call counts.

Survey: 371/371 emit, 57 calls in 32 materials (FlattenNormal, CheapContrast,
BlendAngleCorrectedNormals, WorldAlignedTexture, TextureVariation_RotateUV, CreateThirdOrthogonalVector, ...),
11,863 -> 11,541 expressions. WorldAlignedWalls: 54 -> 28.

## Native Noise expressions

`Reconstruction/MaterialGraphEmitter.Noise.cs` folds the inlined code of a Noise expression set to
"Fast Gradient - 3D Texture" back into one `MaterialExpressionNoise`. Each level is a `View.PerlinNoise3DTexture`
read whose coordinates are checked numerically against `FastGradientPerlinNoise3D_TEX` (Random.ush); the output is
the topmost node that is exactly affine in the level values (or their absolute values, for turbulence), and Levels,
LevelScale, FilterWidth, OutputMin/Max and Scale are solved from its weights (`MaterialExpressionNoise` in Common.ush).
The LWC tile demotion `Y - 2^21 * floor(0.5 + Y / 2^21)` on the position is dropped, since the engine writes it again
for an LWC input. Anything that does not check out exactly stays inline.

Survey: 371/371 emit; M_BP_EasyFog (the only user): 588 -> 184 expressions, two 3-level noises.

## Static switches from instances

A base material's shaders are compiled with every static switch at its default, so a branch behind a
switch that is off by default never reaches them. Two passes recover what the shaders leave out:

- `MaterialGraphEmitter.Parameters.cs` adds every parameter in the cooked parameter list
  (`CachedExpressionData.RuntimeEntries`) that the graph didn't produce, unconnected, with its default
  (`ScalarValues`, `VectorValues`, `TextureValues`, `StaticSwitchValues`).
- `MaterialPermutations.cs` finds the material's instances through the asset registry (`Parent` is
  `AssetRegistrySearchable`). Each one with `bHasStaticPermutationResource` carries its own shader maps,
  compiled with its switches: the base defaults overridden down its parent chain. One permutation is
  kept per distinct set of switch values, each is analysed and emitted like a base material, and
  `MaterialPermutationMerger.cs` lines their graphs up from each pin down. Where they agree, the node is
  kept once; where the nodes have one shape, the merge goes on below them (operands of Add, Multiply,
  Min and Max are turned to line up); where they part, a `StaticSwitchParameter` takes the switch whose
  values split the permutations the way their graphs split, its True input from the permutations with
  it on and its False input from the rest. Parameter values always come from the base material.

Only the switch combinations the game ships are known. When every instance sets two switches together,
the shaders can't tell which one gates a branch; the one whose name matches the pin or the parameters
it gates is taken, and a warning says so. The endpoint merges by default; `permutations=false` returns
the base material's graph alone.

Office `M_Master`: 24 instances, 10 permutations, `UseDiffuse`, `Use Colour Mask?`, `UseMetal`,
`UseRoughness`, `UseEmis`, `UseNormal` and `UseAO` rebuilt (`UseRoughness`/`UseNormal` are always set
together). BackroomsCamcorder `M_Master`: 21 instances, 8 permutations, `Desaturate?`, `UseDirt` and
`UseEmissive` rebuilt.

## Pipeline

1. CUE4Parse: shader library lookup (material resource + resource index -> DXBC), UE header strip,
   UE 5.7 preshader decoder.
2. Mirror.Cloud: `MaterialReconstructor`
   - settings and parameters from properties, `CachedExpressionData`, `UniformExpressionSet`;
   - symbolic execution of the SM5 `FLocalVertexFactory` base pass pixel shader into an expression
     DAG over material sources (material cbuffer fields, material textures, interpolants);
   - engine-uniform substitution and simplification, then per-pin roots from the GBuffer layout;
   - idiom recognition (lerp, one-minus, texcoord, panner, world position, camera vector, ...);
   - emission of editor-format JSON: a `Material` export with pin `Expression` references and an
     `ExpressionCollection`, plus `MaterialExpression*` exports, laid out left to right by depth.
   - endpoint `GET /api/export/material/reconstructed?path=...`.
3. Reflection: the material importer asks for the reconstructed export when the cooked one has no
   expressions, and builds it through the existing editor-data graph path.

## Probe harness

`C:\UE\Tools\_ext\MatProbe` (references this repo's CUE4Parse):
`dotnet MatProbe.dll json <package>`, `dotnet MatProbe.dll shader <package> <outdir>`; set
`PROBE_MAP` to the usmap path. Disassembly: `d3dcompiler_47!D3DDisassemble`.
