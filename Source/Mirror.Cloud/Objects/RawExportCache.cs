using System.Text;

using Microsoft.AspNetCore.Mvc;

namespace Mirror.Cloud.Objects;

/* Raw export answers already written, kept so a package asked for again costs nothing.
 *
 * The editor asks for the same package more than once in ordinary use: an answer fetched ahead
 * and let go before the import reached it is asked for again, references shared by many assets
 * come up in every import that reaches them, and reflecting a folder a second time asks for all of
 * it again. Each of those used to read the package, turn every export into json and encode it
 * again from scratch.
 *
 * Least recently used goes first once the whole lot passes the limit. Only the answer is kept,
 * never the package it came out of, so the provider and everything it mounts stay collectable. */
internal static class RawExportCache
{
    /* What the cache may hold in all, and the largest single answer worth keeping */
    private const long CapacityBytes = 256L * 1024 * 1024;
    private const long LargestEntryBytes = 48L * 1024 * 1024;

    private sealed record Entry(string Key, byte[]? Bytes, string? Text, string ContentType, long Size);

    private static readonly object Gate = new();
    private static readonly Dictionary<string, LinkedListNode<Entry>> ByKey = new(StringComparer.Ordinal);
    private static readonly LinkedList<Entry> Recency = new();
    private static long held;

    public static ActionResult? TryGet(string key)
    {
        lock (Gate)
        {
            if (!ByKey.TryGetValue(key, out var node)) return null;

            Recency.Remove(node);
            Recency.AddFirst(node);

            var entry = node.Value;

            return entry.Bytes is not null
                ? new FileContentResult(entry.Bytes, entry.ContentType)
                : new ContentResult { Content = entry.Text, ContentType = entry.ContentType, StatusCode = 200 };
        }
    }

    /* Kept where it is a whole answer, handed back either way */
    public static ActionResult Remember(string key, ActionResult result)
    {
        Entry? entry = result switch
        {
            FileContentResult file => new Entry(key, file.FileContents, null, file.ContentType, file.FileContents.LongLength),
            ContentResult { StatusCode: 200 or null, Content: { } text } content =>
                new Entry(key, null, text, content.ContentType ?? "application/json", Encoding.UTF8.GetMaxByteCount(text.Length)),
            _ => null
        };

        if (entry is null || entry.Size > LargestEntryBytes) return result;

        lock (Gate)
        {
            if (ByKey.Remove(key, out var stale))
            {
                Recency.Remove(stale);
                held -= stale.Value.Size;
            }

            ByKey[key] = Recency.AddFirst(entry);
            held += entry.Size;

            while (held > CapacityBytes && Recency.Last is { } oldest)
            {
                Recency.RemoveLast();
                ByKey.Remove(oldest.Value.Key);
                held -= oldest.Value.Size;
            }
        }

        return result;
    }

    public static void Clear()
    {
        lock (Gate)
        {
            ByKey.Clear();
            Recency.Clear();
            held = 0;
        }
    }
}
