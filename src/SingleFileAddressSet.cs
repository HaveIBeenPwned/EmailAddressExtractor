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
        var addresses = new string[checked((int)Count)];
        var offset = 0;
        foreach (var set in _partitions)
        {
            set.CopyTo(addresses, offset);
            offset += set.Count;
        }
        return addresses;
    }
}
