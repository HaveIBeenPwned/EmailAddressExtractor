using System.Buffers;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Channels;

using HaveIBeenPwned.AddressExtractor.Objects;
using HaveIBeenPwned.AddressExtractor.Objects.Performance;
using HaveIBeenPwned.AddressExtractor.Objects.Readers;

namespace HaveIBeenPwned.AddressExtractor;

public class AddressExtractorMonitor : IAsyncDisposable
{
    private readonly Runtime _runtime;
    private Config Config => _runtime.Config;
    private readonly Channel<LineBatch> _channel;
    private ChannelReader<LineBatch> Reader => _channel.Reader;
    private ChannelWriter<LineBatch> Writer => _channel.Writer;
    private readonly List<Task> _tasks = [];
    private readonly SingleFileAddressSet? _singleFileAddresses;

    private readonly IPerformanceStack _stack;

    protected readonly IDictionary<string, Count> Files = new ConcurrentDictionary<string, Count>();
    protected readonly ConcurrentDictionary<string, byte> Addresses = new(StringComparer.OrdinalIgnoreCase);

    // ReadLine count
    protected long Lines => _lineCounter;
    private long _lineCounter;

    private long _quickScanCheckedFiles;
    private long _quickScanSkippedFiles;
    private long _quickScanBytesRead;
    private long _quickScanSavedBytes;
    private long _quickScanTicks;

    protected readonly Stopwatch Stopwatch = Stopwatch.StartNew();
    private readonly Timer _timer;
    private readonly Lock _progressLock = new();
    private readonly Stopwatch _phaseStopwatch = Stopwatch.StartNew();
    private ProgressPhase _phase;
    private int _addressesToWrite;
    private int _addressesWritten;

    private enum ProgressPhase
    {
        Reading,
        Processing,
        ExtractionComplete,
        Preparing,
        Sorting,
        Writing,
        WritingReport,
        Complete
    }

    public AddressExtractorMonitor(
        Runtime runtime,
        IPerformanceStack stack
    ) : this(runtime, stack, false) { }

    internal AddressExtractorMonitor(Runtime runtime, IPerformanceStack stack, bool singleInput)
        : this(runtime, stack, TimeSpan.FromMinutes(1), singleInput) { }

    public AddressExtractorMonitor(
        Runtime runtime,
        IPerformanceStack stack,
        TimeSpan iterate
    ) : this(runtime, stack, iterate, false) { }

    private AddressExtractorMonitor(Runtime runtime, IPerformanceStack stack, TimeSpan iterate, bool singleInput)
    {
        _singleFileAddresses = singleInput ? new SingleFileAddressSet() : null;
        _runtime = runtime;
        _channel = Config.CreateChannel();
        _stack = stack;
        _timer = new Timer(_ => Log(), null, iterate, iterate);

        for (var i = 0; i < Config.Threads; i++)
        {
            var task = Task.Run(() => ReadAsync(_runtime.CancellationToken));
            _tasks.Add(task);
        }
    }

    private async Task ReadAsync(CancellationToken cancellation)
    {
        // Owned by this task rather than shared with every other one
        Regex? matcher = null;
        var found = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var additions = new List<string>();
        ReadOnlyMemory<char> lastDomain = default;

        while (!cancellation.IsCancellationRequested)
        {
            LineBatch batch = default;
            var index = 0;
            var inserted = 0L;

            try
            {
                // Get a batch of lines from the Channel
                batch = await Reader.ReadAsync(cancellation).ConfigureAwait(false);

                // Check for pauses. Once per batch rather than once per line
                await _runtime.AwaitContinuationAsync(cancellation).ConfigureAwait(false);

                var lines = batch.Lines;
                found.Clear();
                for (index = 0; index < batch.Count; index++)
                {
                    // Extract addresses from the line
                    additions.Clear();
                    AddressExtractor.ExtractInto(ref matcher, lines[index], found, ref lastDomain, additions: additions);
                    foreach (var email in additions)
                    {
                        if (_singleFileAddresses is not null)
                        {
                            // For one input the global union and the file's distinct set are identical.
                            if (_singleFileAddresses.Add(email))
                            {
                                inserted++;
                            }
                        }
                        else if (batch.Counter.TryAdd(email))
                        {
                            Addresses.TryAdd(email, 0);
                        }
                    }
                    // Do not retain a pathological line's bucket array for the rest of the run.
                    if (found.Count > 1024)
                    {
                        if (additions.Count > 1024)
                        {
                            found = new(StringComparer.OrdinalIgnoreCase);
                            additions = [];
                        }
                        else
                        {
                            found.Clear();
                        }
                    }
                }

                // One contended write per batch rather than one per address
                Interlocked.Add(ref _lineCounter, batch.Count);
            }
            catch (ChannelClosedException)
            {
                break; // Break the Task when Channel closed
            }
            catch (TaskCanceledException)
            {
                break; // Break the Task when Tasks are cancelled
            }
            catch (Exception ex)
            {
                var number = batch.StartNumber + index;
                if (Config.Debug)
                {
                    Output.Exception(new FormatException($"An error occurred while parsing '{batch.File}'L{number}:", ex));
                }
                else
                {
                    Output.Error($"An error occurred while parsing '{batch.File}'L{number}: {ex.Message}");
                }

                if (!await _runtime.WaitOnExceptionAsync(cancellation).ConfigureAwait(false))
                {
                    break;
                }
            }
            finally
            {
                if (inserted != 0)
                {
                    batch.Counter.Add(inserted);
                }
            }
        }
    }

    public async ValueTask RunAsync(long fileCount, FileInfo file, CancellationToken cancellation = default)
    {
        using var stack = _stack.CreateStack("Read file");

        // Compressed containers and encoded text can contain addresses without a literal '@' in the file.
        if (file.Length >= Config.MinimumFileSizeForAtSymbolQuickScan
            && !file.Extension.Equals(".tds", StringComparison.OrdinalIgnoreCase)
            && !file.Extension.Equals(".tdsx", StringComparison.OrdinalIgnoreCase)
            && !file.Extension.Equals(".xlsx", StringComparison.OrdinalIgnoreCase)
            && !file.Extension.Equals(".xlsm", StringComparison.OrdinalIgnoreCase)
            && !file.Extension.Equals(".xls", StringComparison.OrdinalIgnoreCase)
            && !file.Extension.Equals(".xlsb", StringComparison.OrdinalIgnoreCase)
            && !file.Extension.Equals(".pptx", StringComparison.OrdinalIgnoreCase)
            && !file.Extension.Equals(".potx", StringComparison.OrdinalIgnoreCase)
            && !file.Extension.Equals(".msg", StringComparison.OrdinalIgnoreCase)
            && !file.Extension.Equals(".eml", StringComparison.OrdinalIgnoreCase)
            && !file.Extension.Equals(".ppt", StringComparison.OrdinalIgnoreCase)
            && !file.Extension.Equals(".mbox", StringComparison.OrdinalIgnoreCase))
        {
            var quickScanStopwatch = Stopwatch.StartNew();
            var quickScan = await QuickScanForAtSymbolAsync(file, cancellation).ConfigureAwait(false);
            quickScanStopwatch.Stop();

            stack.Step("Quick '@' scan");

            Interlocked.Increment(ref _quickScanCheckedFiles);
            Interlocked.Add(ref _quickScanBytesRead, quickScan.BytesRead);
            Interlocked.Add(ref _quickScanTicks, quickScanStopwatch.Elapsed.Ticks);

            if (!quickScan.ContainsAtSymbol)
            {
                Interlocked.Increment(ref _quickScanSkippedFiles);
                Interlocked.Add(ref _quickScanSavedBytes, file.Length);

                Output.FileResult(fileCount, file.FullName, file.Length, "skipped due to no @ symbol");

                return;
            }
        }

        var lines = 0L;
        var count = new Count();

        Files.Add(file.FullName, count);

        var parser = _runtime.GetExtension(file);
        await using var reader = parser.GetReader(file.FullName);
        // Await any 'continue' prompts
        await _runtime.AwaitContinuationAsync(cancellation).ConfigureAwait(false);

        Output.FileResult(fileCount, file.FullName, file.Length);

        var batchSize = Config.BatchSize;
        if (reader is PlainTextReader text)
        {
            await foreach (var batch in text.ReadExtractionBatchesAsync(batchSize, cancellation).ConfigureAwait(false))
            {
                stack.Step("Read text batch");
                await Writer.WriteAsync(new LineBatch
                {
                    File = file.FullName,
                    Lines = batch.Lines,
                    Count = batch.Count,
                    Counter = count,
                    StartNumber = lines + 1
                }, cancellation).ConfigureAwait(false);
                var previous = lines;
                lines += batch.Count;
                if (!Config.Quiet && previous / 250000 != lines / 250000)
                {
                    Output.WriteTime($"Read {lines / 250000 * 250000:n0} lines from \"{file.Name}\"");
                }
            }
            return;
        }
        var buffer = new string[batchSize];
        var buffered = 0;
        var batchStart = 1L;

        await foreach (var line in reader.ReadLineAsync(cancellation).ConfigureAwait(false))
        {
            stack.Step("Read line");
            if (line is not null)
            {
                buffer[buffered++] = line;
                lines++;

                if (buffered == batchSize)
                {
                    await Writer.WriteAsync(new LineBatch
                    {
                        File = file.FullName,
                        Lines = buffer,
                        Count = buffered,
                        Counter = count,
                        StartNumber = batchStart
                    }, cancellation).ConfigureAwait(false);

                    // The published buffer stays with the reader, so start a fresh one
                    buffer = new string[batchSize];
                    batchStart = lines + 1;
                    buffered = 0;
                }

                if (!Config.Quiet && lines % 250000 is 0)
                {
                    Output.WriteTime($"Read {lines:n0} lines from \"{file.Name}\"");
                }
            }
        }

        // Flush whatever did not fill a whole batch
        if (buffered > 0)
        {
            await Writer.WriteAsync(new LineBatch
            {
                File = file.FullName,
                Lines = buffer,
                Count = buffered,
                Counter = count,
                StartNumber = batchStart
            }, cancellation).ConfigureAwait(false);
        }
    }

    public virtual void Log()
    {
        lock (_progressLock)
        {
            switch (_phase)
            {
                case ProgressPhase.Reading:
                    LogExtraction();
                    break;
                case ProgressPhase.Processing:
                    Output.Write($"Finished reading files. Processing remaining batches... {Lines:n0} lines processed; elapsed: {_phaseStopwatch.Format()}");
                    break;
                case ProgressPhase.Preparing:
                    Output.Write($"Preparing addresses for sorting... elapsed: {_phaseStopwatch.Format()}");
                    break;
                case ProgressPhase.Sorting:
                    Output.Write($"Sorting {_addressesToWrite:n0} addresses... elapsed: {_phaseStopwatch.Format()}");
                    break;
                case ProgressPhase.Writing:
                    var written = Volatile.Read(ref _addressesWritten);
                    var percent = _addressesToWrite == 0 ? 100 : 100.0 * written / _addressesToWrite;
                    Output.Write($"Writing addresses: {written:n0} of {_addressesToWrite:n0} ({percent:n1}%)... elapsed: {_phaseStopwatch.Format()}");
                    break;
                case ProgressPhase.WritingReport:
                    Output.Write($"Writing per-file report... elapsed: {_phaseStopwatch.Format()}");
                    break;
            }
        }
    }

    private void SetPhase(ProgressPhase phase)
    {
        lock (_progressLock)
        {
            _phase = phase;
            _phaseStopwatch.Restart();
            Log();
        }
    }

    private void LogExtraction()
    {
        Output.Write($"Extraction time: {Stopwatch.Format()}");
        Output.Write($"Files parsed: {Files.Count:n0}");

        var checkedFiles = Interlocked.Read(ref _quickScanCheckedFiles);
        var skippedFiles = Interlocked.Read(ref _quickScanSkippedFiles);
        var bytesRead = Interlocked.Read(ref _quickScanBytesRead);
        var savedBytes = Interlocked.Read(ref _quickScanSavedBytes);
        var quickScanTime = TimeSpan.FromTicks(Interlocked.Read(ref _quickScanTicks));
        var scanRate = quickScanTime > TimeSpan.Zero
            ? (long)(bytesRead / quickScanTime.TotalSeconds)
            : 0L;

        Output.Write($"Quick '@' scan threshold: {ByteExtensions.Format(Config.MinimumFileSizeForAtSymbolQuickScan)}");
        Output.Write($"Quick '@' scans: {checkedFiles:n0} files in {quickScanTime.Format()}");
        Output.Write($"Quick '@' scan bytes read: {ByteExtensions.Format(bytesRead)} ({ByteExtensions.Format(scanRate)}/s)");
        Output.Write($"Quick '@' scan skips: {skippedFiles:n0} files, avoided parsing {ByteExtensions.Format(savedBytes)}");

        Output.Write($"Addresses extracted: {_singleFileAddresses?.Count ?? Addresses.Count:n0}");
        var rate = Stopwatch.ElapsedMilliseconds == 0 ? 0L : (long)(Lines / (Stopwatch.ElapsedMilliseconds / 1000.0));
        Output.Write($"Read lines total: {Lines:n0}");
        Output.Write($"Read lines rate: {rate:n0}/s\n");

        _stack.Log();
    }

    internal async ValueTask AwaitCompletionAsync()
    {
        SetPhase(ProgressPhase.Processing);
        Writer.Complete();
        await Task.WhenAll(_tasks).ConfigureAwait(false);
        await Reader.Completion.ConfigureAwait(false);

        lock (_progressLock)
        {
            Stopwatch.Stop();
            LogExtraction();
            _phase = ProgressPhase.ExtractionComplete;
            Output.Write("Extraction complete.");
        }
    }

    internal async ValueTask SaveAsync(CancellationToken cancellation = default)
    {
        var output = Config.OutputFilePath;
        var report = Config.ReportFilePath;
        if (!string.IsNullOrWhiteSpace(output))
        {
            SetPhase(ProgressPhase.Preparing);
            var sorted = _singleFileAddresses?.ToArrayAfterCompletion() ?? Addresses.Keys.ToArray();
            _addressesToWrite = sorted.Length;
            Volatile.Write(ref _addressesWritten, 0);
            SetPhase(ProgressPhase.Sorting);

            sorted = AddressSort.Sort(sorted);

            SetPhase(ProgressPhase.Writing);

            // File.WriteAllLinesAsync buffers 4 KB at a time, which is a lot of flushes across a result set this size.
            await using (var stream = new FileStream(output, FileMode.Create, FileAccess.Write, FileShare.None, WriteBufferSize, FileOptions.Asynchronous | FileOptions.SequentialScan))
            {
                if (sorted.Length >= AddressSort.ParallelThreshold)
                {
                    await WriteBatchesAsync(stream, sorted, cancellation).ConfigureAwait(false);
                }
                else
                {
                    await using var writer = new StreamWriter(stream, OutputEncoding, WriteBufferSize, leaveOpen: true);
                    for (var index = 0; index < sorted.Length; index++)
                    {
                        cancellation.ThrowIfCancellationRequested();
                        await writer.WriteLineAsync(sorted[index]).ConfigureAwait(false);
                        if ((index + 1) % 4096 == 0)
                        {
                            Volatile.Write(ref _addressesWritten, index + 1);
                        }
                    }
                }
                Volatile.Write(ref _addressesWritten, sorted.Length);
            }

            Log();
        }

        if (!string.IsNullOrWhiteSpace(report))
        {
            SetPhase(ProgressPhase.WritingReport);
            var reportContent = new StringBuilder("Unique addresses per file:\n");

            foreach ((var file, var count) in Files.OrderByDescending(f => f.Value.Value))
            {
                reportContent.AppendLine(CultureInfo.InvariantCulture, $"{file}: {count}");
            }

            await File.WriteAllTextAsync(report, reportContent.ToString(), cancellation).ConfigureAwait(false);
        }

        SetPhase(ProgressPhase.Complete);
    }

    private async Task WriteBatchesAsync(Stream stream, string[] addresses, CancellationToken cancellation)
    {
        const int batchSize = 8192;
        var buffers = Enumerable.Range(0, Math.Clamp(Environment.ProcessorCount, 1, 16))
            .Select(_ => new ArrayBufferWriter<byte>(WriteBufferSize)).ToArray();
        var newline = OutputEncoding.GetBytes(Environment.NewLine);
        var options = new ParallelOptions { CancellationToken = cancellation };
        for (var start = 0; start < addresses.Length;)
        {
            var count = Math.Min(addresses.Length - start, buffers.Length * batchSize);
            var batches = (count + batchSize - 1) / batchSize;
            Parallel.For(0, batches, options, batch =>
            {
                var buffer = buffers[batch];
                buffer.ResetWrittenCount();
                var end = start + Math.Min(count, (batch + 1) * batchSize);
                for (var i = start + batch * batchSize; i < end; i++)
                {
                    var address = addresses[i];
                    var dest = buffer.GetSpan(OutputEncoding.GetMaxByteCount(address.Length) + newline.Length);
                    var bytes = OutputEncoding.GetBytes(address, dest);
                    newline.CopyTo(dest[bytes..]);
                    buffer.Advance(bytes + newline.Length);
                }
            });
            for (var batch = 0; batch < batches; batch++)
            {
                await stream.WriteAsync(buffers[batch].WrittenMemory, cancellation).ConfigureAwait(false);
            }
            start += count;
            Volatile.Write(ref _addressesWritten, start);
        }
    }

    public async ValueTask DisposeAsync()
    {
        GC.SuppressFinalize(this);

        await _timer.DisposeAsync().ConfigureAwait(false);
        Stopwatch.Stop();
    }

    /// <summary>Buffer used when writing the collected addresses back out</summary>
    private const int WriteBufferSize = 256 * 1024;

    /// <summary>
    /// UTF-8 without a byte order mark, matching what <see cref="File.WriteAllLinesAsync(string, IEnumerable{string}, CancellationToken)"/>
    /// emits. <see cref="Encoding.UTF8"/> would prepend a BOM and change the output.
    /// </summary>
    private static readonly Encoding OutputEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);

    internal static async ValueTask<(bool ContainsAtSymbol, long BytesRead)> QuickScanForAtSymbolAsync(FileInfo file, CancellationToken cancellation = default)
    {
        const int bufferSize = 1024 * 64;

        var bytesRead = 0L;
        var buffer = ArrayPool<byte>.Shared.Rent(bufferSize);
        try
        {
            await using var stream = new FileStream(file.FullName, FileMode.Open, FileAccess.Read, FileShare.Read, bufferSize, FileOptions.SequentialScan | FileOptions.Asynchronous);
            while (true)
            {
                var read = await stream.ReadAsync(buffer.AsMemory(0, bufferSize), cancellation).ConfigureAwait(false);
                if (read == 0)
                {
                    return (false, bytesRead);
                }

                bytesRead += read;
                if (buffer.AsSpan(0, read).Contains((byte)'@'))
                {
                    return (true, bytesRead);
                }
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

}
