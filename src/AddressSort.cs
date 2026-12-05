namespace HaveIBeenPwned.AddressExtractor;

internal static class AddressSort
{
    internal const int ParallelThreshold = 250_000;
    private const int ChunkSize = 256 * 1024;
    private const int BucketCount = 128 * 128;

    internal static string[] Sort(string[] addresses)
    {
        var comparer = StringComparer.OrdinalIgnoreCase;
        if (addresses.Length < ParallelThreshold)
        {
            Array.Sort(addresses, comparer);
            return addresses;
        }

        // Counting by chunk lets the scatter run in parallel without atomic increments.
        var chunks = 1 + (addresses.Length - 1) / ChunkSize;
        var offsets = new int[chunks][];
        var nonAsciiPrefix = 0;
        Parallel.For(0, chunks, chunk =>
        {
            var counts = offsets[chunk] = new int[BucketCount];
            var start = chunk * ChunkSize;
            var end = start + Math.Min(ChunkSize, addresses.Length - start);
            for (var i = start; i < end; i++)
            {
                var key = Prefix(addresses[i]);
                if (key < 0)
                {
                    Interlocked.Exchange(ref nonAsciiPrefix, 1);
                    return;
                }
                counts[key]++;
            }
        });

        if (nonAsciiPrefix != 0)
        {
            return addresses.AsParallel().OrderBy(address => address, comparer).ToArray();
        }

        var bounds = new int[BucketCount + 1];
        var position = 0;
        for (var bucket = 0; bucket < BucketCount; bucket++)
        {
            bounds[bucket] = position;
            foreach (var counts in offsets)
            {
                var size = counts[bucket];
                counts[bucket] = position;
                position += size;
            }
        }
        bounds[^1] = position;

        var sorted = new string[addresses.Length];
        Parallel.For(0, chunks, chunk =>
        {
            var cursor = offsets[chunk];
            var start = chunk * ChunkSize;
            var end = start + Math.Min(ChunkSize, addresses.Length - start);
            for (var i = start; i < end; i++)
            {
                var address = addresses[i];
                sorted[cursor[Prefix(address)]++] = address;
            }
        });
        Parallel.For(0, BucketCount, bucket =>
        {
            var size = bounds[bucket + 1] - bounds[bucket];
            if (size > 1)
            {
                SortBucket(sorted, addresses, bounds[bucket], size, 2);
            }
        });
        return sorted;
    }

    private static void SortBucket(string[] values, string[] scratch, int start, int count, int depth)
    {
        // The input array is no longer needed after scattering. Reuse its matching
        // range to subdivide hot prefixes without allocating another address array.
        if (count < 8192 || depth >= 12)
        {
            Array.Sort(values, start, count, StringComparer.OrdinalIgnoreCase);
            return;
        }
        Span<int> sizes = stackalloc int[129];
        sizes.Clear();
        for (var i = start; i < start + count; i++)
        {
            var value = values[i];
            if (depth < value.Length && value[depth] >= 128)
            {
                Array.Sort(values, start, count, StringComparer.OrdinalIgnoreCase);
                return;
            }
            sizes[depth == value.Length ? 0 : char.ToUpperInvariant(value[depth]) + 1]++;
        }
        Span<int> cursors = stackalloc int[sizes.Length];
        var next = start;
        for (var key = 0; key < sizes.Length; key++)
        {
            if (sizes[key] == count)
            {
                if (key != 0)
                {
                    SortBucket(values, scratch, start, count, depth + 1);
                }
                return;
            }
            cursors[key] = next;
            next += sizes[key];
        }
        for (var i = start; i < start + count; i++)
        {
            var value = values[i];
            var key = depth == value.Length ? 0 : char.ToUpperInvariant(value[depth]) + 1;
            scratch[cursors[key]++] = value;
        }
        Array.Copy(scratch, start, values, start, count);
        for (var key = 1; key < sizes.Length; key++)
        {
            if (sizes[key] > 1)
            {
                SortBucket(values, scratch, cursors[key] - sizes[key], sizes[key], depth + 1);
            }
        }
    }

    // OrdinalIgnoreCase compares ASCII as uppercase, including its order relative to punctuation.
    private static int Prefix(string address)
    {
        if (address.Length < 2)
        {
            return -1;
        }
        var first = address[0];
        var second = address[1];
        return (first | second) < 128 ? (char.ToUpperInvariant(first) << 7) + char.ToUpperInvariant(second) : -1;
    }
}
