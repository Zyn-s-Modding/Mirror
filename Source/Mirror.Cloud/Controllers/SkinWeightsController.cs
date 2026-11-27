using CUE4Parse.UE4.Assets.Exports.SkeletalMesh;
using CUE4Parse.Utils;

using Microsoft.AspNetCore.Mvc;

using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

using Serilog;

/* ~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~ */
/* Mirror Cloud Controller: Skin Weights                                                                                            */
/*                                                                                                                                  */
/* A skeletal mesh's skin weight profiles, out of the cooked render data. A cooked profile is only what it changes: for each vertex   */
/* it overrides, that vertex's bones and weights, keyed by the vertex's index in its LOD. The bones are indices into the bone map of  */
/* the section the vertex is drawn in, which only means something next to that mesh's sections, so they are named here: each LOD     */
/* lists the mesh's bone names, and each override's bones index that list. Vertices is the LOD's vertex count, which an importer     */
/* needs to match before the indices line up with anything (export/lodmodel serves the same vertices in the same order).            */
/*                                                                                                                                  */
/* { "profiles": [ { "Name", "Lods": [ { "Index", "Vertices", "Bones": [name], "Overrides": [ { "Vertex", "Bones": [i], "Weights" } ] } ] } ] } */
/* ~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~ */

namespace Mirror.Cloud.Controllers;

public partial class CloudApiController
{
    [HttpGet("export/skinweights")]
    public ActionResult GetSkinWeights(string? path)
    {
        if (!IsBaseProfileReady || MainProfile is null) return NotInitializedResponse;

        if (string.IsNullOrWhiteSpace(path)) return BadRequest(new
        {
            errorCode = "cloud.skinweights.no_path",
            errorMessage = "No asset supplied",
            numericErrorCode = 1005
        });

        path = path.SubstringBefore('.');

        var profile = FindBaseProfileForPath(path, found: out var found);
        if (!found || profile is null) return NotFoundResponse;

        if (LoadExportOfType<USkeletalMesh>(profile.Provider, path) is not { LODModels: { } lodModels } skeletalMesh)
        {
            return NotFoundResponse;
        }

        var boneNames = new JArray((skeletalMesh.ReferenceSkeleton?.FinalRefBoneInfo ?? []).Select(bone => bone.Name.Text));

        /* Name -> its LODs, in the order the profiles first appear */
        var profiles = new Dictionary<string, JArray>(StringComparer.Ordinal);

        for (var lodIndex = 0; lodIndex < lodModels.Length; lodIndex++)
        {
            var lodModel = lodModels[lodIndex];
            if (lodModel?.SkinWeightProfiles?.OverrideData is not { Count: > 0 } overrides) continue;

            var vertexCount = GetVertices(lodModel)?.Length ?? lodModel.NumVertices;

            foreach (var (name, data) in overrides)
            {
                var lod = BuildSkinWeightLod(lodModel, data, lodIndex, vertexCount, boneNames, name.Text, path);
                if (lod is null) continue;

                if (!profiles.TryGetValue(name.Text, out var lods)) profiles[name.Text] = lods = [];
                lods.Add(lod);
            }
        }

        var answer = new JObject
        {
            ["profiles"] = new JArray(profiles.Select(pair => new JObject { ["Name"] = pair.Key, ["Lods"] = pair.Value }))
        };

        return new ContentResult
        {
            Content = answer.ToString(Formatting.None),
            ContentType = "application/json",
            StatusCode = 200
        };
    }

    /* One profile's overrides at one LOD, or null where the data doesn't add up */
    private static JObject? BuildSkinWeightLod(FStaticLODModel lodModel, FRuntimeSkinWeightProfileData data, int lodIndex,
        int vertexCount, JArray boneNames, string profileName, string path)
    {
        var offsets = data.VertexIndexToInfluenceOffset;
        if (offsets is not { Count: > 0 }) return null;

        if (data.BoneIDs is null || data.BoneWeights is null || data.NumWeightsPerVertex == 0)
        {
            /* Cooked before 4.26 (OverridesInfo/Weights): not read here */
            Log.Information("[Mirror.Cloud]: Skin weight profile {Profile} of {Path} LOD {Lod} is in the pre-4.26 layout, which isn't served", profileName, path, lodIndex);
            return null;
        }

        /* Influences are stored once per distinct set: vertices with the same weights share one,
         * each set NumWeightsPerVertex slots wide. So the widths of a bone index and of a weight (one
         * byte or two) are what the arrays' lengths say over the distinct sets, and the offsets count
         * whichever unit puts the last set at the end: influences, whole sets, or bytes. */
        int stride = data.NumWeightsPerVertex;
        var distinct = offsets.Values.Distinct().ToArray();
        long sets = distinct.Length;
        long maxOffset = distinct.Max();

        int WidthOf(int length) => length == sets * stride ? 1 : length == sets * stride * 2 ? 2 : 0;
        var indexBytes = WidthOf(data.BoneIDs.Length);
        var weightBytes = WidthOf(data.BoneWeights.Length);

        long influences = sets * stride;
        long unit;
        if (indexBytes == 0 || weightBytes == 0)
        {
            /* Not one set per distinct offset: read it as one set per vertex, if that fits */
            sets = offsets.Count;
            influences = sets * stride;
            indexBytes = data.BoneIDs.Length == influences ? 1 : data.BoneIDs.Length == influences * 2 ? 2 : 0;
            weightBytes = data.BoneWeights.Length == influences ? 1 : data.BoneWeights.Length == influences * 2 ? 2 : 0;
        }
        if (indexBytes == 0 || weightBytes == 0)
        {
            Log.Warning("[Mirror.Cloud]: Skin weight profile {Profile} of {Path} LOD {Lod}: {Ids} bone id byte(s) and {Weights} weight byte(s) don't fit {Sets} set(s) or {Count} vertices of {Stride}",
                profileName, path, lodIndex, data.BoneIDs.Length, data.BoneWeights.Length, distinct.Length, offsets.Count, stride);
            return null;
        }

        if (maxOffset == (sets - 1) * stride) unit = 1;
        else if (maxOffset == sets - 1) unit = stride;
        else if (indexBytes > 1 && maxOffset == (sets - 1) * stride * indexBytes) unit = -indexBytes;
        else if (maxOffset + stride <= influences) unit = 1;
        else
        {
            Log.Warning("[Mirror.Cloud]: Skin weight profile {Profile} of {Path} LOD {Lod}: offsets up to {Max} don't index {Sets} set(s) of {Stride}",
                profileName, path, lodIndex, maxOffset, sets, stride);
            return null;
        }

        var sections = lodModel.Sections ?? [];
        var overrides = new JArray();

        foreach (var (vertex, offset) in offsets.OrderBy(pair => pair.Key))
        {
            if (vertex >= vertexCount) continue;

            var section = sections.FirstOrDefault(each => vertex >= each.BaseVertexIndex && vertex < each.BaseVertexIndex + each.NumVertices);
            if (section?.BoneMap is not { Length: > 0 } boneMap) continue;

            var bones = new JArray();
            var weights = new JArray();
            var first = unit > 0 ? (long) offset * unit : (long) offset / -unit;
            if (first + stride > influences) continue;

            for (var influence = 0; influence < stride; influence++)
            {
                var at = first + influence;
                int local = indexBytes == 2 ? BitConverter.ToUInt16(data.BoneIDs, (int) (at * 2)) : data.BoneIDs[at];
                int weight = weightBytes == 2 ? BitConverter.ToUInt16(data.BoneWeights, (int) (at * 2)) : data.BoneWeights[at];
                if (weight == 0 || local >= boneMap.Length) continue;

                int bone = boneMap[local];
                if (bone < 0 || bone >= boneNames.Count) continue;

                bones.Add(bone);
                weights.Add(weight);
            }

            if (bones.Count == 0) continue;

            overrides.Add(new JObject { ["Vertex"] = vertex, ["Bones"] = bones, ["Weights"] = weights });
        }

        if (overrides.Count == 0) return null;

        return new JObject
        {
            ["Index"] = lodIndex,
            ["Vertices"] = vertexCount,
            ["Bones"] = boneNames,
            ["Overrides"] = overrides
        };
    }
}
