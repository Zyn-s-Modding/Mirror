using System.Runtime.CompilerServices;
using System.Text;

using Microsoft.AspNetCore.Mvc;

using Mirror.Cloud.Objects;

namespace Mirror.Cloud.Controllers;

public partial class CloudApiController
{
    /* The key a plain raw export is kept under, or null where this request is not one.
     *
     * Only the plain form is kept: a raw export of the whole package, asked for by path alone. It
     * names the build asked for, the answer's form (binary or json) and, so that nothing kept can
     * outlive what it was read from, which profiles are loaded and how much each has mounted. A
     * profile opened, swapped, let go or still mounting gives every key a new spelling, so what
     * was kept before is simply never asked for again and ages out.
     *
     * ?nocache=true, or Cache-Control: no-cache, asks around it, for testing an exporter change
     * without restarting the app. */
    private string? RawCacheKey(bool raw, string path, string? exportName, string? exportType, bool? metadata, bool? save, int? exportIndex = null)
    {
        if (!raw || !string.IsNullOrEmpty(exportName) || !string.IsNullOrEmpty(exportType) || exportIndex is not null || metadata is true || save is true) return null;

        if (Request.Query.TryGetValue("nocache", out var bypass) && bypass.ToString() is "true" or "1") return null;
        if (Request.Headers.CacheControl.ToString().Contains("no-cache", StringComparison.OrdinalIgnoreCase)) return null;

        if (MainProfile is not { } main) return null;

        var key = new StringBuilder(path.Length + 96);

        key.Append(RouteData.Values.TryGetValue("build", out var build) ? build as string : null).Append('|');
        key.Append(BinaryJson.Accepts(Request) ? 'b' : 'j').Append('|');

        foreach (var profile in new[] { main }.Concat(SecondaryBaseProfiles))
        {
            /* Not yet given a provider is a state of its own, the same as any other */
            var provider = (object?) profile.Provider;

            key.Append(provider is null ? 0 : RuntimeHelpers.GetHashCode(provider)).Append(':')
                .Append(profile.IsInitialized ? '1' : '0').Append(':')
                .Append(provider is null ? 0 : profile.Provider.Files.Count).Append(';');
        }

        key.Append('|').Append(path.ToLowerInvariant());

        return key.ToString();
    }
}
