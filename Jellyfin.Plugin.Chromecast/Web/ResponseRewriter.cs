using System;
using System.IO;
using System.Text;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;

namespace Jellyfin.Plugin.Chromecast.Web;

/// <summary>
/// Changes a text response on its way out.
/// </summary>
internal static class ResponseRewriter
{
    /// <summary>
    /// Runs the rest of the pipeline and sends <paramref name="rewrite"/>'s version of its text.
    /// Anything other than a complete 200 response is passed on as it is.
    /// </summary>
    /// <param name="context">The request.</param>
    /// <param name="next">The rest of the pipeline.</param>
    /// <param name="rewrite">Makes the new text. If it throws, the original is sent.</param>
    /// <param name="onError">Told about an exception from <paramref name="rewrite"/>.</param>
    public static async Task RewriteAsync(HttpContext context, Func<Task> next, Func<string, string> rewrite, Action<Exception> onError)
    {
        // A complete, uncompressed text is needed to change it, not a part or "not modified".
        foreach (var header in new[] { "Accept-Encoding", "Range", "If-Range", "If-None-Match", "If-Modified-Since" })
        {
            context.Request.Headers.Remove(header);
        }

        var body = context.Response.Body;
        using var buffer = new MemoryStream();
        context.Response.Body = buffer;
        try
        {
            await next().ConfigureAwait(false);
        }
        finally
        {
            context.Response.Body = body;
        }

        var content = buffer.ToArray();
        if (context.Response.StatusCode == StatusCodes.Status200OK)
        {
            try
            {
                content = Encoding.UTF8.GetBytes(rewrite(Encoding.UTF8.GetString(content)));
                context.Response.Headers.Remove("ETag");
                context.Response.Headers.Remove("Last-Modified");
                context.Response.Headers.Remove("Accept-Ranges");
                context.Response.ContentLength = content.Length;
            }
            catch (Exception ex)
            {
                onError(ex);
            }
        }

        await body.WriteAsync(content).ConfigureAwait(false);
    }
}
