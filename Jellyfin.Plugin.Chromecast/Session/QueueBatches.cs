using System;
using System.Collections.Generic;

namespace Jellyfin.Plugin.Chromecast.Session;

/// <summary>
/// Splits a play queue over several messages. A Chromecast closes the connection when it gets a
/// CastV2 message over 64 KB, so a long queue is sent as a PlayNow with the items around the one to
/// start with, followed by PlayLast messages that add the rest.
/// </summary>
internal static class QueueBatches
{
    /// <summary>The most bytes of items in one message; leaves room for the rest of the message.</summary>
    internal const int MaxBytes = 48 * 1024;

    /// <summary>
    /// Divides the queue. The first batch always contains <paramref name="startIndex"/>, because the
    /// receiver starts playing from the first message. When the item to start with is too far down
    /// the list for that, the items furthest before it are left out.
    /// </summary>
    /// <param name="sizes">The size in bytes of each item.</param>
    /// <param name="startIndex">The item to start with.</param>
    /// <param name="maxBytes">The most bytes in one batch.</param>
    /// <returns>Consecutive batches that together run to the end of the queue.</returns>
    public static IReadOnlyList<(int Start, int Count)> Split(IReadOnlyList<int> sizes, int startIndex, int maxBytes = MaxBytes)
    {
        ArgumentNullException.ThrowIfNull(sizes);

        // Everything before the item to start with if that fits, otherwise half a message of it,
        // so there is something to go back to and something to go on with.
        var first = StartFor(sizes, startIndex, maxBytes);
        if (first > 0)
        {
            first = StartFor(sizes, startIndex, maxBytes / 2);
        }

        var batches = new List<(int Start, int Count)>();
        var start = first;
        var bytes = 0;
        for (var i = first; i < sizes.Count; i++)
        {
            if (i > start && bytes + sizes[i] > maxBytes)
            {
                batches.Add((start, i - start));
                start = i;
                bytes = 0;
            }

            bytes += sizes[i];
        }

        if (start < sizes.Count)
        {
            batches.Add((start, sizes.Count - start));
        }

        return batches;
    }

    /// <summary>The earliest item from which everything up to and including the start item fits.</summary>
    private static int StartFor(IReadOnlyList<int> sizes, int startIndex, int maxBytes)
    {
        var bytes = sizes[startIndex];
        var first = startIndex;
        while (first > 0 && bytes + sizes[first - 1] <= maxBytes)
        {
            first--;
            bytes += sizes[first];
        }

        return first;
    }
}
