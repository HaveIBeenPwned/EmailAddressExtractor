using System.Collections.Frozen;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Extractor = HaveIBeenPwned.AddressExtractor.AddressExtractor;

#if DEBUG
throw new InvalidOperationException("Run the benchmarks in Release configuration.");
#endif

var tlds = new[] { "org", "com", "net" }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);
var matcher = Extractor.CreateMatcher();
var noise = new string('x', 2048);
var workloads = new (string Name, Func<int, (string Text, string[] Expected)> Row)[]
{
    ("absent", i => ($"{noise},{i}", [])),
    ("sparse", i => i % 16 == 0 ? ($"{noise},u{i}@host.net", [$"u{i}@host.net"]) : (noise, [])),
    ("csv", i => ($"{i},\"User{i}@Example.ORG\",active", [$"user{i}@example.org"])),
    ("dense", i =>
    {
        var addresses = Enumerable.Range(0, 24).Select(j => $"u{i}+{j}@host.com").ToArray();
        return (string.Join(';', addresses), addresses);
    }),
    ("duplicates", i => (string.Join(',', Enumerable.Repeat($"Id{i}@HOST.com,id{i}@host.COM", 12)), [$"id{i}@host.com"])),
    ("invalid", i => ($"{i}@bad..com;a@b.zzz;a..b@host.com;{noise}@ok.org;a@127.0.0.1", [])),
    ("unicode", i => ($"記録 {i}: \\nKate{i}@Mail.NET", [$"kate{i}@mail.net"]))
};

if (args is ["--write-corpus", var path, ..] && args.Length <= 3)
{
    var shape = args.Length == 3 ? args[2] : "mixed";
    if (shape is not ("mixed" or "sparse" or "repeated" or "distinct"))
    {
        throw new ArgumentException("Expected mixed, sparse, repeated or distinct.");
    }
    using var writer = new StreamWriter(new FileStream(path, FileMode.CreateNew, FileAccess.Write));
    if (shape == "mixed")
    {
        for (var i = 0; i < 8192; i++)
        {
            foreach (var workload in workloads)
            {
                writer.WriteLine(workload.Row(i).Text);
            }
        }
    }
    else if (shape == "sparse")
    {
        for (var i = 0; i < 131072; i++)
        {
            writer.WriteLine(i % 1024 == 0 ? $"{noise},user{i}@example.com" : noise);
        }
    }
    else
    {
        for (var i = 0; i < 1000000; i++)
        {
            writer.WriteLine($"record-{i},User{(shape == "repeated" ? i % 64 : i)}@Example.COM,active");
        }
    }
    return;
}
if (args.Length != 0)
{
    throw new ArgumentException("Expected no arguments or --write-corpus <new file> [mixed|sparse|repeated|distinct].");
}

Console.WriteLine($"{RuntimeInformation.FrameworkDescription}, {RuntimeInformation.OSDescription}, {RuntimeInformation.ProcessArchitecture}, server GC: {System.Runtime.GCSettings.IsServerGC}");
Console.WriteLine("workload      ns/line     MAD%   MiB/s (UTF-16)   B/line");
foreach (var workload in workloads)
{
    var rows = Enumerable.Range(0, 256).Select(workload.Row).ToArray();
    foreach (var (text, expected) in rows)
    {
        var actual = Extractor.ExtractAddresses(matcher, text, tlds);
        if (actual.Count != expected.Length || !expected.ToHashSet(StringComparer.Ordinal).SetEquals(actual))
        {
            throw new InvalidOperationException($"Unexpected extraction in {workload.Name}: {text}");
        }
    }

    var count = rows.Sum(row => row.Expected.Length);
    var chars = rows.Sum(row => row.Text.Length);
    var passes = 1;
    while (Measure(passes).Ms < 120)
    {
        passes *= 2;
    }
    var samples = Enumerable.Range(0, 9).Select(_ => Measure(passes)).ToArray();
    var ms = samples.Select(s => s.Ms).Order().ElementAt(4);
    var mad = samples.Select(s => Math.Abs(s.Ms - ms)).Order().ElementAt(4);
    var bytes = samples.Select(s => s.Bytes).Order().ElementAt(4);
    Console.WriteLine($"{workload.Name,-12} {ms * 1e6 / passes / rows.Length,8:F1} {100 * mad / ms,8:F1} {2d * chars * passes / 1048576 / (ms / 1000),16:F1} {bytes / (double)passes / rows.Length,8:F1}");

    (double Ms, long Bytes) Measure(int repetitions)
    {
        var observed = 0L;
        var allocated = GC.GetAllocatedBytesForCurrentThread();
        var start = Stopwatch.GetTimestamp();
        for (var pass = 0; pass < repetitions; pass++)
        {
            foreach (var row in rows)
            {
                observed += Extractor.ExtractAddresses(matcher, row.Text, tlds).Count;
            }
        }
        var elapsed = Stopwatch.GetElapsedTime(start);
        var bytes = GC.GetAllocatedBytesForCurrentThread() - allocated;
        if (observed != (long)count * repetitions)
        {
            throw new InvalidOperationException($"Unstable result in {workload.Name}");
        }
        return (elapsed.TotalMilliseconds, bytes);
    }
}
