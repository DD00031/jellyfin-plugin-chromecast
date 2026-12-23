using System;
using System.IO;
using System.Text;
using System.Threading.Tasks;
using Jellyfin.Plugin.Chromecast.Session;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyfin.Plugin.Chromecast.Tests;

public class ReceiverReportTests
{
    private static readonly Guid Movie = Guid.NewGuid();
    private static readonly Guid Other = Guid.NewGuid();

    [Fact]
    public void ZeroAfterStop_IsMeaningless_ButNotWhilePlaying()
    {
        var reports = new ReceiverReports();
        Assert.False(reports.IsMeaningless(Movie, 0)); // unknown: let it through
        reports.Started(Movie);
        Assert.False(reports.IsMeaningless(Movie, 0));
        Assert.True(reports.IsMeaningless(Other, 0)); // still loading
        reports.Stopped(Movie);
        Assert.True(reports.IsMeaningless(Movie, 0));
        Assert.False(reports.IsMeaningless(Movie, 10)); // a real position always counts
    }

    [Fact]
    public void LateStopOfThePreviousItem_DoesNotHideTheCurrentOne()
    {
        var reports = new ReceiverReports();
        reports.Started(Movie);
        reports.Started(Other);
        reports.Stopped(Movie);
        Assert.False(reports.IsMeaningless(Other, 0));
    }

    [Fact]
    public async Task Filter_StopsTheReportThatWouldEraseTheResumePoint_AlsoForTheNextUser()
    {
        var reports = new ReceiverReports();
        ReceiverReports.AddToken("first", reports);
        ReceiverReports.AddToken("second", reports);

        Assert.True(await SendAsync("/Sessions/Playing", "first", Movie, 0));
        Assert.True(await SendAsync("/Sessions/Playing/Progress", "first", Movie, 500));
        Assert.True(await SendAsync("/Sessions/Playing/Stopped", "first", Movie, 500));
        Assert.False(await SendAsync("/Sessions/Playing/Progress", "first", Movie, 0));
        Assert.False(await SendAsync("/jellyfin/Sessions/Playing/Progress", "second", Movie, 0));
        Assert.True(await SendAsync("/Sessions/Playing/Progress", "a-browser", Movie, 0));
        Assert.True(await SendAsync("/Sessions/Playing", "second", Movie, 0));
        Assert.True(await SendAsync("/Sessions/Playing/Progress", "second", Movie, 0));
    }

    /// <returns>Whether Jellyfin got to see the request, with its body intact.</returns>
    private static async Task<bool> SendAsync(string path, string token, Guid itemId, long position)
    {
        var json = $"{{\"ItemId\":\"{itemId:N}\",\"PositionTicks\":{position}}}";
        var context = new DefaultHttpContext();
        context.Request.Method = "POST";
        context.Request.Path = path;
        context.Request.Headers.Authorization = $"MediaBrowser Client=\"Chromecast\", Device=\"TV\", Token=\"{token}\"";
        context.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes(json));
        var reached = false;
        await new ReceiverReportFilter(NullLogger<ReceiverReportFilter>.Instance).InvokeAsync(context, async () =>
        {
            reached = true;
            Assert.Equal(json, await new StreamReader(context.Request.Body).ReadToEndAsync());
        });
        Assert.Equal(reached ? 200 : 204, context.Response.StatusCode);
        return reached;
    }
}
