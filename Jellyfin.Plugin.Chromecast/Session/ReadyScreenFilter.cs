using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using Jellyfin.Data.Enums;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Database.Implementations.Enums;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Net;
using MediaBrowser.Model.Globalization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Primitives;

namespace Jellyfin.Plugin.Chromecast.Session;

/// <summary>
/// Keeps chosen libraries off the receiver's ready screen. Every 30 seconds the receiver asks the
/// server for one random movie or series to show there, from everything its user can see. With
/// libraries hidden, the plugin picks that item and adds its id to the request; Jellyfin still
/// answers it, with its own access checks. Requests from anything but a receiver this plugin
/// opened go straight through.
/// </summary>
public sealed class ReadyScreenFilter : IStartupFilter
{
    private readonly ILibraryManager _libraryManager;
    private readonly ILocalizationManager _localization;
    private readonly IAuthorizationContext _authorization;
    private readonly ILogger<ReadyScreenFilter> _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="ReadyScreenFilter"/> class.
    /// </summary>
    /// <param name="libraryManager">Instance of the <see cref="ILibraryManager"/> interface.</param>
    /// <param name="localization">Instance of the <see cref="ILocalizationManager"/> interface.</param>
    /// <param name="authorization">Instance of the <see cref="IAuthorizationContext"/> interface.</param>
    /// <param name="logger">The logger.</param>
    public ReadyScreenFilter(
        ILibraryManager libraryManager,
        ILocalizationManager localization,
        IAuthorizationContext authorization,
        ILogger<ReadyScreenFilter> logger)
    {
        _libraryManager = libraryManager;
        _localization = localization;
        _authorization = authorization;
        _logger = logger;
    }

    /// <inheritdoc />
    public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next)
        => app =>
        {
            app.Use((context, rest) => InvokeAsync(context, rest, Plugin.Instance?.Configuration.ReadyScreenHiddenLibraryIds ?? [], PickAsync));
            next(app);
        };

    /// <summary>Whether this is the receiver asking for something to show on its ready screen.</summary>
    /// <param name="request">The request.</param>
    /// <returns>True if it is; its other requests for items name no image type.</returns>
    internal static bool IsReadyScreenRequest(HttpRequest request)
        => HttpMethods.IsGet(request.Method)
            && request.Path.Value?.EndsWith("/Items", StringComparison.OrdinalIgnoreCase) == true
            && Has(request.Query["sortBy"], "Random")
            && Has(request.Query["imageTypes"], "Backdrop")
            && ReceiverReports.Find(ReceiverReportFilter.GetToken(request.Headers.Authorization.ToString())) is not null;

    /// <summary>The folders whose items may be shown.</summary>
    /// <param name="visible">The folders of each library the user can see, by library id.</param>
    /// <param name="hidden">The folders of the hidden libraries. A folder can be in two libraries; hiding one hides it.</param>
    /// <param name="hiddenIds">The ids of the hidden libraries.</param>
    /// <returns>The folder ids.</returns>
    internal static Guid[] AllowedFolders(IEnumerable<(Guid LibraryId, Guid[] Folders)> visible, IEnumerable<Guid> hidden, Guid[] hiddenIds)
        => visible.Where(l => !hiddenIds.Contains(l.LibraryId)).SelectMany(l => l.Folders).Except(hidden).ToArray();

    internal async Task InvokeAsync(HttpContext context, Func<Task> next, Guid[] hiddenIds, Func<HttpContext, Guid[], Task<Guid?>> pick)
    {
        if (hiddenIds.Length > 0 && IsReadyScreenRequest(context.Request))
        {
            Guid? itemId = null;
            try
            {
                itemId = await pick(context, hiddenIds).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Could not choose what to show on the Chromecast's ready screen, showing no picture");
            }

            // An id that doesn't exist gives an empty answer, which the receiver shows as a plain
            // background. Better than a picture from a library that was meant to stay hidden.
            var query = QueryHelpers.ParseQuery(context.Request.QueryString.Value);
            query["ids"] = new StringValues((itemId ?? Guid.NewGuid()).ToString("N", CultureInfo.InvariantCulture));
            context.Request.QueryString = QueryString.Create(query);
        }

        await next().ConfigureAwait(false);
    }

    private static bool Has(StringValues values, string value)
        => values.Any(v => v is not null && v.Split(',').Contains(value, StringComparer.OrdinalIgnoreCase));

    private async Task<Guid?> PickAsync(HttpContext context, Guid[] hiddenIds)
    {
        var user = (await _authorization.GetAuthorizationInfo(context).ConfigureAwait(false)).User;
        if (user is null)
        {
            return null;
        }

        var folders = AllowedFolders(
            _libraryManager.GetUserRootFolder().GetChildren(user, true).OfType<CollectionFolder>().Select(l => (l.Id, l.PhysicalFolderIds)),
            hiddenIds.Select(id => _libraryManager.GetItemById(id)).OfType<CollectionFolder>().SelectMany(l => l.PhysicalFolderIds),
            hiddenIds);
        if (folders.Length == 0)
        {
            return null;
        }

        // The same item the receiver asks for (its setRandomUserBackdrop), but only from there.
        var rating = context.Request.Query["maxOfficialRating"].ToString();
        return _libraryManager.GetItemList(new InternalItemsQuery(user)
        {
            TopParentIds = folders,
            IncludeItemTypes = [BaseItemKind.Movie, BaseItemKind.Series],
            ImageTypes = [MediaBrowser.Model.Entities.ImageType.Backdrop],
            MaxParentalRating = rating.Length > 0 ? _localization.GetRatingScore(rating) : null,
            Recursive = true,
            OrderBy = [(ItemSortBy.Random, SortOrder.Ascending)],
            Limit = 1
        }).FirstOrDefault()?.Id;
    }
}
