using System.IO;
using System.Text;
using System.Threading.Tasks;
using Jellyfin.Plugin.Chromecast.Web;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyfin.Plugin.Chromecast.Tests;

public class RemoteScreenTests
{
    private const string Page = "<html><body><script>var a = '</body>';</script></body></html>";

    [Theory]
    [InlineData("artwork")]
    [InlineData("neutralfin")]
    public void Script_IsAddedAtTheEndOfThePage(string look)
    {
        var html = RemoteScreen.AddTo(Page, look, castAs: false);
        Assert.StartsWith("<html><body><script>var a = '</body>';</script><script defer src=\"../Chromecast/Remote/Script.js?v=", html);
        Assert.EndsWith($"data-look=\"{look}\"></script></body></html>", html);
    }

    [Theory]
    [InlineData("off")]
    [InlineData("")]
    [InlineData(null)]
    [InlineData("\"><script>")]
    public void OtherSettings_LeaveThePageAlone(string? look) => Assert.Equal(Page, RemoteScreen.AddTo(Page, look, castAs: false));

    [Theory]
    [InlineData("off", false)]
    [InlineData("artwork", true)]
    public void CastAs_IsSeparateFromTheRemote(string look, bool remote)
    {
        var html = RemoteScreen.AddTo(Page, look, castAs: true);
        Assert.Contains("../Chromecast/Remote/CastAs.js?v=", html);
        Assert.Equal(remote, html.Contains("Remote/Script.js"));
    }

    [Theory]
    [InlineData("/web/", true)]
    [InlineData("/web/index.html", true)]
    [InlineData("/jellyfin/web/index.html", true)]
    [InlineData("/web/main.js", false)]
    [InlineData("/web", false)]
    [InlineData(null, false)]
    public void Page_IsRecognized(string? path, bool expected) => Assert.Equal(expected, RemoteScreen.IsPage(path));

    [Fact]
    public void Scripts_AreInThePlugin()
    {
        Assert.NotEmpty(RemoteScreen.Script.Content);
        Assert.NotEmpty(RemoteScreen.CastAsScript.Content);
    }

    [Theory]
    [InlineData("artwork", 200, true)]
    [InlineData("artwork", 404, false)]
    [InlineData("off", 200, false)]
    public async Task Filter_ChangesOnlyACompletePageWhenTurnedOn(string look, int status, bool changed)
    {
        var context = new DefaultHttpContext();
        using var sent = new MemoryStream();
        context.Response.Body = sent;
        context.Request.Method = "GET";
        context.Request.Path = "/web/";
        context.Request.Headers.IfNoneMatch = "\"1\"";
        await new RemoteScreenFilter(NullLogger<RemoteScreenFilter>.Instance).InvokeAsync(
            context,
            async () =>
            {
                context.Response.StatusCode = status;
                context.Response.Headers.ETag = "\"1\"";
                await context.Response.Body.WriteAsync(Encoding.UTF8.GetBytes(Page));
            },
            look,
            castAs: false);

        var html = Encoding.UTF8.GetString(sent.ToArray());
        Assert.Equal(changed, html != Page);
        Assert.Equal(changed, context.Response.Headers.ETag.Count == 0);
        if (changed)
        {
            // Otherwise the browser would be told its unchanged copy is still good.
            Assert.Equal(0, context.Request.Headers.IfNoneMatch.Count);
            Assert.Equal(sent.Length, context.Response.ContentLength);
        }
    }
}
