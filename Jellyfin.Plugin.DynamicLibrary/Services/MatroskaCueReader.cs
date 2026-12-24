using System.Net;
using System.Net.Http.Headers;

namespace Jellyfin.Plugin.DynamicLibrary.Services;

/// <summary>
/// Reads the keyframe times from the index (Cues) of a remote MKV file with two small range requests.
/// Jellyfin's own reader only opens local files.
/// </summary>
public static class MatroskaCueReader
{
    private const int HeadSize = 256 * 1024;
    private const int MaxCuesSize = 16 * 1024 * 1024;

    private const uint Segment = 0x18538067, SeekHead = 0x114D9B74, Seek = 0x4DBB, SeekId = 0x53AB, SeekPosition = 0x53AC;
    private const uint Info = 0x1549A966, TimestampScale = 0x2AD7B1, Tracks = 0x1654AE6B, TrackEntry = 0xAE, TrackNumber = 0xD7, TrackType = 0x83;
    private const uint Cues = 0x1C53BB6B, CuePoint = 0xBB, CueTime = 0xB3, CueTrackPositions = 0xB7, CueTrack = 0xF7;

    /// <summary>
    /// Gets the keyframe times of the first video track in ticks; empty when the file has no usable index.
    /// </summary>
    public static async Task<List<long>> ReadAsync(HttpClient client, string url, CancellationToken cancellationToken)
    {
        var none = new List<long>();
        var head = await GetRangeAsync(client, url, 0, HeadSize, cancellationToken);
        var segment = Children(head, 0, head.Length).FirstOrDefault(e => e.Id == Segment);
        if (segment.Id == 0)
        {
            return none;
        }

        long cuesPosition = -1;
        long scale = 1_000_000;
        ulong? videoTrack = null;
        foreach (var element in Children(head, segment.Start, head.Length))
        {
            switch (element.Id)
            {
                case SeekHead:
                    foreach (var seek in Children(head, element).Where(e => e.Id == Seek))
                    {
                        var entry = Children(head, seek).ToList();
                        if (Value(head, entry, SeekId) == Cues && Value(head, entry, SeekPosition) is { } position)
                        {
                            cuesPosition = segment.Start + (long)position;
                        }
                    }

                    break;
                case Info:
                    scale = (long)(Value(head, Children(head, element), TimestampScale) ?? 1_000_000);
                    break;
                case Tracks:
                    videoTrack ??= Children(head, element).Where(e => e.Id == TrackEntry)
                        .Select(e => Children(head, e).ToList())
                        .Where(t => Value(head, t, TrackType) == 1)
                        .Select(t => Value(head, t, TrackNumber))
                        .FirstOrDefault();
                    break;
            }
        }

        if (cuesPosition < 0 || videoTrack == null)
        {
            return none;
        }

        // The size comes first, so that the video after an index at the front is not downloaded
        var header = await GetRangeAsync(client, url, cuesPosition, 12, cancellationToken);
        var cues = Children(header, 0, header.Length).FirstOrDefault();
        if (cues.Id != Cues || cues.Size is <= 0 or > MaxCuesSize)
        {
            return none;
        }

        var data = await GetRangeAsync(client, url, cuesPosition + cues.Start, (int)cues.Size, cancellationToken);
        if (data.Length < cues.Size)
        {
            return none;
        }

        return Children(data, 0, data.Length).Where(e => e.Id == CuePoint)
            .Select(e => Children(data, e).ToList())
            .Where(point => point.Any(e => e.Id == CueTrackPositions && Value(data, Children(data, e), CueTrack) == videoTrack))
            .Select(point => (long)(Value(data, point, CueTime) ?? 0) * scale / 100)
            .Distinct()
            .Order()
            .ToList();
    }

    private static async Task<byte[]> GetRangeAsync(HttpClient client, string url, long start, int length, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Range = new RangeHeaderValue(start, start + length - 1);
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        response.EnsureSuccessStatusCode();
        if (response.StatusCode != HttpStatusCode.PartialContent && start > 0)
        {
            throw new InvalidDataException("the source does not support range requests");
        }

        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        var buffer = new byte[length];
        var read = await stream.ReadAtLeastAsync(buffer, length, throwOnEndOfStream: false, cancellationToken);
        return buffer[..read];
    }

    private static IEnumerable<Element> Children(byte[] data, Element parent) =>
        Children(data, parent.Start, (int)Math.Min(data.Length, parent.Start + parent.Size));

    private static IEnumerable<Element> Children(byte[] data, int position, int end)
    {
        while (position < end)
        {
            var idLength = Length(data[position]);
            if (idLength > 4 || position + idLength >= end)
            {
                yield break;
            }

            var id = (uint)Number(data, position, idLength);
            position += idLength;
            var sizeLength = Length(data[position]);
            if (sizeLength > 8 || position + sizeLength > end)
            {
                yield break;
            }

            // The first set bit only marks the length of the number
            var size = (long)(Number(data, position, sizeLength) & ((1UL << (7 * sizeLength)) - 1));
            position += sizeLength;
            yield return new Element(id, position, size);
            if (size > end - position)
            {
                yield break;
            }

            position += (int)size;
        }
    }

    private static ulong? Value(byte[] data, IEnumerable<Element> elements, uint id)
    {
        var element = elements.FirstOrDefault(e => e.Id == id);
        return element.Id == id && element.Size is > 0 and <= 8 && element.Start + element.Size <= data.Length
            ? Number(data, element.Start, (int)element.Size)
            : null;
    }

    private static int Length(byte first) => System.Numerics.BitOperations.LeadingZeroCount((uint)first) - 23;

    private static ulong Number(byte[] data, int start, int length)
    {
        ulong value = 0;
        for (var i = 0; i < length; i++)
        {
            value = (value << 8) | data[start + i];
        }

        return value;
    }

    private readonly record struct Element(uint Id, int Start, long Size);
}
