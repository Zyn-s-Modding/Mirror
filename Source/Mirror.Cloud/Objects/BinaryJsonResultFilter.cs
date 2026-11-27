using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.Net.Http.Headers;

namespace Mirror.Cloud.Objects;

internal sealed class BinaryJsonResultFilter : IAsyncAlwaysRunResultFilter
{
    public async Task OnResultExecutionAsync(ResultExecutingContext context, ResultExecutionDelegate next)
    {
        var response = context.HttpContext.Response;
        var mayWriteJson = context.Result is JsonResult or ObjectResult ||
            context.Result is ContentResult content && IsJson(content.ContentType);
        if (mayWriteJson || context.Result is FileContentResult { ContentType: BinaryJson.ContentType })
        {
            response.Headers.AppendCommaSeparatedValues(HeaderNames.Vary, HeaderNames.Accept);
        }

        // Let already encoded exports and other file responses write directly to the client.
        if (!mayWriteJson || !BinaryJson.Accepts(context.HttpContext.Request))
        {
            await next();
            return;
        }

        var body = response.Body;
        using var buffered = new MemoryStream();
        response.Body = buffered;
        try
        {
            var result = await next();
            if (result.Exception is not null && !result.ExceptionHandled) return;
        }
        finally
        {
            response.Body = body;
        }

        var written = buffered.GetBuffer().AsMemory(0, checked((int) buffered.Length));
        if (written.Length == 0) return;

        var cancellation = context.HttpContext.RequestAborted;
        if (IsJson(response.ContentType) && BinaryJson.TryTranscode(written.Span, out var encoded))
        {
            response.ContentType = BinaryJson.ContentType;
            response.ContentLength = encoded.Length;
            await body.WriteAsync(encoded, cancellation);
        }
        else
        {
            await body.WriteAsync(written, cancellation);
        }
    }

    private static bool IsJson(string? contentType) =>
        contentType is not null && MediaTypeHeaderValue.TryParse(contentType, out var value) &&
        string.Equals(value.MediaType.Value, "application/json", StringComparison.OrdinalIgnoreCase);
}
