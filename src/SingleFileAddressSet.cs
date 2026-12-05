namespace HaveIBeenPwned.AddressExtractor;

// Workers only add; sorting/saving starts after all workers have completed.
// Each partition can resize independently without stalling unrelated insertions.
internal sealed class SingleFileAddressSet
{
    private readonly HashSet<string>[] _partitions = Enumerable.Range(0, 256)
        .Select(_ => new HashSet<string>(StringComparer.Ordinal)).ToArray();

    internal bool Add(string normalized)
    {
        var set = _partitions[(uint)normalized.GetHashCode() >> 24];
        lock (set)
        {
            return set.Add(normalized);
        }
    }

    internal long Count
    {
        get
        {
            var total = 0L;
            foreach (var set in _partitions)
            {
                lock (set)
                {
                    total += set.Count;
                }
            }
            return total;
        }
    }

    internal string[] ToArrayAfterCompletion()
    {
        var offsets = new int[_partitions.Length + 1];
        for (var i = 0; i < _partitions.Length; i++)
        {
            offsets[i + 1] = checked(offsets[i] + _partitions[i].Count);
        }
        var addresses = new string[offsets[^1]];
        if (addresses.Length >= AddressSort.ParallelThreshold)
        {
            Parallel.For(0, _partitions.Length, i => _partitions[i].CopyTo(addresses, offsets[i]));
        }
        else
        {
            for (var i = 0; i < _partitions.Length; i++)
            {
                _partitions[i].CopyTo(addresses, offsets[i]);
            }
        }
        return addresses;
    }
}
