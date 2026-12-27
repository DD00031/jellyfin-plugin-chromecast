using System;
using System.Threading.Tasks;
using Jellyfin.Plugin.Chromecast.Session;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyfin.Plugin.Chromecast.Tests;

public class ReadyScreenFilterTests
{
    private const string Backdrops = "?userId=1&imageTypes=Backdrop&includeItemTypes=Movie&includeItemTypes=Series&limit=1&maxOfficialRating=PG-13&recursive=true&sortBy=Random";
    private static readonly Guid Hidden = Guid.NewGuid();
    private static readonly Guid Item = Guid.NewGuid();

    public ReadyScreenFilterTests() => ReceiverReports.AddToken("ready-screen", new ReceiverReports());

    [Theory]
    [InlineData("/Items", Backdrops, "ready-screen", true)]
    [InlineData("/jellyfin/Items", Backdrops, "ready-screen", true)]
    [InlineData("/Items", Backdrops, "a-browser", false)]
    [InlineData("/Items", "?sortBy=Random&limit=300", "ready-screen", false)] // shuffle
    [InlineData("/Items", "?imageTypes=Backdrop&sortBy=SortName", "ready-screen", false)]
    [InlineData("/Items/Latest", Backdrops, "ready-screen", false)]
    public async Task OnlyTheReadyScreen_IsChanged(string path, string query, string token, bool changed)
    {
        var sent = await SendAsync(path, query, token, [Hidden], () => Item);
        Assert.Equal(changed ? Item.ToString("N") : string.Empty, sent.Query["ids"].ToString());
    }

    [Fact]
    public async Task TheRestOfTheRequest_IsKept()
    {
        var sent = await SendAsync("/Items", Backdrops, "ready-screen", [Hidden], () => Item);
        Assert.Equal(new[] { "Movie", "Series" }, sent.Query["includeItemTypes"].ToArray());
        Assert.Equal("PG-13", sent.Query["maxOfficialRating"].ToString());
        Assert.Equal("1", sent.Query["userId"].ToString());
    }

    [Fact]
    public async Task WithNothingHidden_NothingChanges()
        => Assert.Equal(Backdrops, (await SendAsync("/Items", Backdrops, "ready-screen", [], () => Item)).QueryString.Value);

    [Fact]
    public async Task NothingToShow_OrAnError_ShowsNothingRatherThanAHiddenLibrary()
    {
        Assert.True(Guid.TryParse((await SendAsync("/Items", Backdrops, "ready-screen", [Hidden], () => null)).Query["ids"], out _));
        Assert.True(Guid.TryParse((await SendAsync("/Items", Backdrops, "ready-screen", [Hidden], () => throw new InvalidOperationException())).Query["ids"], out _));
    }

    [Fact]
    public void AllowedFolders_LeavesOutHiddenLibraries_AndFoldersTheyShare()
    {
        Guid movies = Guid.NewGuid(), own = Guid.NewGuid(), shared = Guid.NewGuid(), secret = Guid.NewGuid();
        Assert.Equal(
            [own],
            ReadyScreenFilter.AllowedFolders([(movies, [own, shared]), (Hidden, [shared, secret])], [shared, secret], [Hidden]));
        Assert.Empty(ReadyScreenFilter.AllowedFolders([(Hidden, [secret])], [secret], [Hidden]));
    }

    private static async Task<HttpRequest> SendAsync(string path, string query, string token, Guid[] hidden, Func<Guid?> pick)
    {
        var context = new DefaultHttpContext();
        context.Request.Method = "GET";
        context.Request.Path = path;
        context.Request.QueryString = new QueryString(query);
        context.Request.Headers.Authorization = $"MediaBrowser Client=\"Chromecast\", Token=\"{token}\"";
        var reached = false;
        await new ReadyScreenFilter(null!, null!, null!, NullLogger<ReadyScreenFilter>.Instance).InvokeAsync(
            context,
            () =>
            {
                reached = true;
                return Task.CompletedTask;
            },
            hidden,
            (_, _) => Task.FromResult(pick()));
        Assert.True(reached);
        return context.Request;
    }
}
