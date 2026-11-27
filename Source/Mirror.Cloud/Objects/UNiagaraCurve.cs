using CUE4Parse.UE4.Assets.Exports;
using CUE4Parse.UE4.Assets.Objects.Properties;
using CUE4Parse.UE4.Assets.Readers;

namespace Mirror.Cloud.Objects;

public sealed class UNiagaraCurve : UObject
{
    public override void Deserialize(FAssetArchive archive, long validPosition)
    {
        try
        {
            base.Deserialize(archive, validPosition);
        }
        finally
        {
            RemoveInvalidLookupTable();
        }
    }

    private void RemoveInvalidLookupTable()
    {
        // Mismatched unversioned mappings can read adjacent bytes as a huge lookup table.
        // Check the serialized sample count before constructing a JSON tree for that table.
        var samplesMinusOne = GetOrDefault<float>("LUTNumSamplesMinusOne", -1);
        var channels = ExportType switch
        {
            "NiagaraDataInterfaceCurve" => 1,
            "NiagaraDataInterfaceVector2DCurve" => 2,
            "NiagaraDataInterfaceVectorCurve" => 3,
            "NiagaraDataInterfaceColorCurve" or "NiagaraDataInterfaceVector4Curve" => 4,
            _ => 0
        };

        if (channels == 0) return;

        Properties.RemoveAll(property =>
            property.Name.Text == "ShaderLUT" && property.Tag is ArrayProperty { Value.Properties.Count: > 4096 } table &&
            (!float.IsFinite(samplesMinusOne) || samplesMinusOne < 0 ||
             samplesMinusOne != MathF.Truncate(samplesMinusOne) ||
             ((double) samplesMinusOne + 1) * channels != table.Value.Properties.Count));
    }
}
