# Measuring extraction

Run `dotnet run -c Release --project benchmarks\ExtractionBenchmarks.csproj` from the repository root.
For a like-for-like baseline, run the same command in a worktree at `230ee69` (benchmark harness on merged main `a2264f2`, before optimization).
Compare runs on the same machine without concurrent builds or tests.

Each case checks exact, case-sensitive outputs on 256 generated lines before timing.
The timed loop calls the production single-worker extraction path with a private matcher and fixed offline TLD set.
It doubles the passes per sample until a warm sample takes at least 120 ms, then reports the median of nine samples, relative median absolute deviation (MAD), UTF-16 input throughput, and managed bytes allocated on that thread.
Inputs are reused, server GC is requested, and tiered compilation is disabled in this harness.
These are warm, in-memory numbers: they do not include startup, network access, decoding, sorting, or disk writes.

## Initial results

Windows x64, Ryzen Threadripper 9970X, .NET SDK 11.0.100 / runtime 11.0.0.
Times are median nanoseconds per line; lower is better.

| Synthetic workload | Merged main | ASCII scanner | Scanner + validation/dedup | Speedup |
|---|---:|---:|---:|---:|
| 2 KiB, no `@` | 5,172 | 82 | 79 | 65.4× |
| 2 KiB, address on 1 in 16 lines | 4,836 | 83 | 76 | 63.5× |
| CSV, one mixed-case address | 622 | 338 | 292 | 2.1× |
| 24 distinct addresses | 9,856 | 6,396 | 5,797 | 1.7× |
| 24 occurrences of one address, mixed case | 8,636 | 5,607 | 1,602 | 5.4× |
| Invalid candidates and overlong alias | 9,997 | 641 | 484 | 20.7× |
| Unicode text, escaped Kelvin-sign alias | 737 | 815 | 677 | 1.1× |

Duplicate-heavy allocation fell from 2,405 to 269 B/line; other workloads were unchanged.
The Unicode result is close enough to run-to-run variation that it should not be treated as a material gain.

## Measure the file pipeline separately

```powershell
$dir = New-Item -ItemType Directory (Join-Path ([IO.Path]::GetTempPath()) ([guid]::NewGuid()))
dotnet run -c Release --project benchmarks\ExtractionBenchmarks.csproj -- --write-corpus "$dir\input.txt"
dotnet run -c Release --project src\AddressExtractor.csproj -- "$dir\input.txt" --yes --debug --threads 4 -o "$dir\before.txt"
# Repeat from the other revision using the same input, writing after.txt instead.
Get-FileHash "$dir\before.txt","$dir\after.txt"
Get-FileHash "$dir\before.txt.report.txt","$dir\after.txt.report.txt"
```

The CLI uses production TLD lookup and needs network access.
On the 58,028,949-byte mixed corpus, five fresh CLI processes per revision reported median **extraction** times of 941 ms before and 753 ms after (1.25×).
The ranges overlapped (714 ms–2 s and 572–909 ms); this is an indicative pipeline measurement, not a 25% guarantee.
That timer excludes saving. Both sorted output and per-file report were byte-identical: 221,696 unique addresses from 57,344 lines.

## Second pass: measure the time until the results are on disk

These comparisons use the first optimized revision (`27c10ca`), **not** merged main, as the baseline.
Publish each revision with `dotnet publish src\AddressExtractor.csproj -c Release -o <separate-directory>`.
Generate the corpus as above and run the paired comparison in PowerShell 7.3 or later:

```powershell
.\benchmarks\Compare-Pipeline.ps1 -BeforeDll "$dir\before\AddressExtractor.dll" -AfterDll "$dir\after\AddressExtractor.dll" -InputFiles "$dir\input.txt"
```

The script discards a warm-up pair, alternates launch order, times each CLI invocation through exit, and compares SHA-256 hashes of both output files on every run.
Use inputs with distinct per-file counts: the report does not promise a stable order for ties.
It uses the production TLD fetch in each fresh process; network latency, disk caching and host load are part of the observed spread.

| Input, four workers | Prior median | New median | Speedup including save |
|---|---:|---:|---:|
| 58 MB mixed corpus | 1,157 ms | 888 ms | 1.30× |
| Same corpus plus its first 14,336 lines as a second file | 1,135 ms | 980 ms | 1.16× |

Each row is a separate seven-pair experiment; compare within rows, not between them.
In the offline per-line benchmark, 24 distinct addresses sharing one host fell from 5,450 to 3,097 ns/line and from 3,853 to 2,893 B/line.
That workload benefits from domain reuse; unrelated domains do not get cache hits.

## Third pass: plain-text reading and distinct-address insertion

These are whole-process medians against `328ef4c`, including sorting and saving.
The comparison used seven alternating pairs after warm-up with `-NoDebug`, so the results do not depend on debug instrumentation getting cheaper.
Each pair produced byte-identical addresses and per-file reports.

| Corpus | 4 workers, before → after | 64 workers, before → after |
|---|---:|---:|
| Sparse log: 131,072 lines of 2 KiB, one address every 1,024 lines | 808 → 555 ms | 719 → 498 ms |
| Original 58 MB mixed corpus | 894 → 769 ms | 715 → 552 ms |
| One million CSV records, 64 distinct addresses | 991 → 598 ms | 736 → 540 ms |
| One million CSV records, all addresses distinct | 1,385 → 991 ms | 1,262 → 958 ms |

Generate each input with `--write-corpus <new-file> sparse`, `mixed`, `repeated`, or `distinct`.
Pass `-Threads 4` or `-Threads 64` and `-NoDebug` to `Compare-Pipeline.ps1`.
Use paired runs on the target machine: fresh-process TLD lookup and host load still account for variation, and these numbers are for plain text, not compressed document readers.
