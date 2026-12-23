using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.MediaEncoding;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.MediaInfo;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Chromecast.Session;

/// <summary>
/// Gets the server to extract an item's embedded text subtitles before the receiver asks for them.
/// </summary>
/// <remarks>
/// The receiver side-loads every text subtitle track as WebVTT (<c>/Subtitles/{index}/0/Stream.vtt</c>).
/// For a subtitle inside the video file, the server's first such request runs ffmpeg over the
/// whole file to extract all its text subtitles (<c>SubtitleEncoder.ExtractAllExtractableSubtitles</c>)
/// and only answers when that is done: on a hard disk or NAS that is a minute or more for a large
/// file, so the subtitles appeared that long after the video. The result is cached, and the server
/// serializes extraction per output file, so a request that arrives while this runs waits for it
/// instead of starting over.
/// </remarks>
public sealed class SubtitlePrefetcher : IDisposable
{
    private readonly ISubtitleEncoder _subtitleEncoder;
    private readonly ILibraryManager _libraryManager;
    private readonly IConfigurationManager _configurationManager;
    private readonly ILogger _logger;

    // One extraction at a time: each one reads a whole video file.
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly ConcurrentDictionary<Guid, byte> _pending = new();

    /// <summary>
    /// Initializes a new instance of the <see cref="SubtitlePrefetcher"/> class.
    /// </summary>
    public SubtitlePrefetcher(ISubtitleEncoder subtitleEncoder, ILibraryManager libraryManager, IConfigurationManager configurationManager, ILogger logger)
    {
        _subtitleEncoder = subtitleEncoder;
        _libraryManager = libraryManager;
        _configurationManager = configurationManager;
        _logger = logger;
    }

    /// <summary>
    /// Whether the server would have to extract this subtitle stream from the video file before
    /// it can send it as WebVTT.
    /// </summary>
    internal static bool NeedsExtraction(MediaStream stream)
        => stream.Type == MediaStreamType.Subtitle
           && stream.IsTextSubtitleStream
           && !stream.IsExternal
           && stream.SupportsExternalStream;

    /// <summary>
    /// Starts extracting the item's embedded text subtitles in the background, if it has any and
    /// the server delivers them as separate files. Returns immediately; never throws.
    /// </summary>
    /// <param name="itemId">The item.</param>
    /// <param name="delay">How long to wait before starting.</param>
    /// <param name="urgent">The item is starting now: don't wait for another item's extraction.</param>
    /// <param name="cancellationToken">Cancels the extraction (used when the user only looked at the item and moved on).</param>
    public void Prefetch(Guid itemId, TimeSpan delay = default, bool urgent = false, CancellationToken cancellationToken = default)
    {
        // An urgent request also goes ahead when the item is already waiting its turn. Starting
        // twice is harmless: the server runs one extraction per file and then uses its cache.
        var added = itemId != Guid.Empty && _pending.TryAdd(itemId, 0);
        if (itemId == Guid.Empty || (!added && !urgent))
        {
            return;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                if (delay > TimeSpan.Zero)
                {
                    await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
                }

                await PrefetchAsync(itemId, urgent, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }
            finally
            {
                if (added)
                {
                    _pending.TryRemove(itemId, out _);
                }
            }
        });
    }

    private async Task PrefetchAsync(Guid itemId, bool urgent, CancellationToken cancellationToken)
    {
        try
        {
            // With extraction off the server burns embedded subtitles into the video instead.
            if (!_configurationManager.GetEncodingOptions().EnableSubtitleExtraction)
            {
                return;
            }

            var item = _libraryManager.GetItemById(itemId);
            var source = item?.GetMediaSources(false).FirstOrDefault();
            if (item is null
                || source is null
                || source.Protocol != MediaProtocol.File
                || source.MediaStreams?.Any(NeedsExtraction) != true)
            {
                return;
            }

            if (!urgent)
            {
                await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            }

            try
            {
                var stopwatch = Stopwatch.StartNew();
                await _subtitleEncoder.ExtractAllExtractableSubtitles(source, cancellationToken).ConfigureAwait(false);

                // The server swallows the cancellation (after logging two warnings about it).
                if (cancellationToken.IsCancellationRequested)
                {
                    _logger.LogInformation("Stopped preparing the subtitles of {ItemName}: another item was opened instead", item.Name);
                    return;
                }

                // Already extracted earlier: the server just checks its cache.
                if (stopwatch.Elapsed >= TimeSpan.FromSeconds(1))
                {
                    _logger.LogInformation("Prepared the embedded subtitles of {ItemName} for the Chromecast in {Seconds:0.0} s", item.Name, stopwatch.Elapsed.TotalSeconds);
                }
            }
            finally
            {
                if (!urgent)
                {
                    _gate.Release();
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not prepare the subtitles of item {ItemId} ahead of time", itemId);
        }
    }

    /// <inheritdoc />
    public void Dispose() => _gate.Dispose();
}

/// <summary>
/// The plugin's idea of the receiver's play queue, to know which item comes next. The receiver
/// keeps the real queue; this only has to be right often enough to prepare the next item early.
/// </summary>
internal sealed class PlayQueue
{
    private readonly List<Guid> _items = new();

    /// <summary>The queued items, in order.</summary>
    public Guid[] ToArray() => _items.ToArray();

    /// <summary>Replaces the queue (PlayNow).</summary>
    public void Reset(IEnumerable<Guid> items)
    {
        _items.Clear();
        _items.AddRange(items);
    }

    /// <summary>Adds items at the end (PlayLast, and PlayNext: the receiver treats both the same).</summary>
    public void Append(IEnumerable<Guid> items) => _items.AddRange(items);

    /// <summary>The item after <paramref name="current"/>, if any.</summary>
    public Guid? NextAfter(Guid current)
    {
        var index = _items.IndexOf(current);
        return index >= 0 && index + 1 < _items.Count ? _items[index + 1] : null;
    }

    /// <summary>Empties the queue.</summary>
    public void Clear() => _items.Clear();
}
