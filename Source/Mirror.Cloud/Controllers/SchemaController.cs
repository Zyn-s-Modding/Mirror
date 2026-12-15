using Microsoft.AspNetCore.Mvc;
using Mirror.Cloud.Objects;

/* ~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~ */
/* Schema                                                                                                                           */
/*                                                                                                                                  */
/* What the mappings say a type is, as they say it after everything has been put over them.                                          */
/*                                                                                                                                  */
/* An unversioned property is a number counted through a class's properties, so a property read off the wrong place is a schema that */
/* disagrees with the package by one entry somewhere. Finding which entry means looking at the list, and the list is otherwise only   */
/* visible from inside a read that has already gone wrong.                                                                          */
/* ~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~ */

namespace Mirror.Cloud.Controllers;

public partial class CloudApiController
{
    [HttpGet("companion")]
    public ActionResult GetCompanion(string? path)
    {
        if (!IsBaseProfileReady || path is null) return NotInitializedResponse;

        var profile = FindBaseProfileForPath(path, found: out var found);
        if (!found || profile is null) return NotFoundResponse;

        var provider = profile.Provider;

        /* Opened before the editor's layout is turned on, so only this package reads with it and
         * anything it reaches for is read the way the game wrote it (see HandleRawExport) */
        var editorAsset = FindEditorCompanion(path, provider);
        if (editorAsset is null) return NotFoundResponse;

        /* Each read says whether it broke and where, the way the export answer flags it */
        CompanionRead read;

        using (provider.UseMappings(EditorSchemaFor(provider)))
        {
            read = CompanionRead.Of(editorAsset);
        }

        return new JsonResult(read.Exports.Select(one => new
        {
            name = one.Name,
            type = one.ExportType,
            properties = one.Properties.Select(held => held.Name.Text).ToArray(),
            readFailed = read.Failed.ContainsKey(one),
            failedInProperties = read.Failed.TryGetValue(one, out var inProperties) && inProperties
        }).ToArray());
    }

    [HttpGet("schema")]
    public ActionResult GetSchema(string? type, bool? cooked)
    {
        if (!IsBaseProfileReady || MainProfile is null) return NotInitializedResponse;

        if (string.IsNullOrWhiteSpace(type)) return BadRequest(new
        {
            errorCode = "cloud.schema.no_type",
            errorMessage = "No type supplied",
            numericErrorCode = 1004
        });

        var asked = RouteBuild(out var routeError) ?? MainProfile;

        if (routeError is not null) return routeError;

        /* The editor copy by default, since that is the one an editor saved package is read
         * through and the only one an editor only property is in. Pass cooked=true for the other. */
        var editor = EditorSchemaFor(asked.Provider);

        var container = cooked == true ? asked.Provider.MappingsContainer : editor ?? asked.Provider.MappingsContainer;

        var mappings = container?.MappingsForGame;

        if (mappings is null || !mappings.Types.TryGetValue(type, out var schema))
        {
            return NotFoundResponse;
        }

        var properties = new List<object>();

        for (var index = 0; index < schema.PropertyCount; index++)
        {
            if (!schema.Properties.TryGetValue(index, out var property))
            {
                properties.Add(new { index, name = "<none>" });

                continue;
            }

            properties.Add(new
            {
                index,
                name = property.Name,
                type = property.MappingType.Type,
                structType = property.MappingType.StructType,
                enumName = property.MappingType.EnumName,
                inner = property.MappingType.InnerType?.Type,
                innerStruct = property.MappingType.InnerType?.StructType,
                value = property.MappingType.ValueType?.Type,
                arraySize = property.ArraySize
            });
        }

        return new JsonResult(new
        {
            build = asked.Name,
            mappings = asked.LoadedMappingsFile,
            editorSchema = editor is not null,
            name = schema.Name,
            super = schema.SuperType,
            count = schema.PropertyCount,
            total = schema.CountProperties(true),
            properties
        });
    }
}
