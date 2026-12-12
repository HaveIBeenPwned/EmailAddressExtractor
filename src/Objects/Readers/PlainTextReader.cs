using System.Runtime.CompilerServices;
using System.Text;

using HaveIBeenPwned.AddressExtractor.Objects.Attributes;

namespace HaveIBeenPwned.AddressExtractor.Objects.Readers;

[ExtensionTypes(".log", ".json", ".jsonl", ".ndjson", ".txt", ".sql", ".xml", ".yaml", ".sample", ".csv", ".tsv", ".html", ".htm")]
internal sealed class PlainTextReader : ILineReader
{
    /// <summary>
    /// 4 KB buffers cost roughly one syscall per 40 lines on a dense address list.
    /// 64 KB amortises that without meaningfully raising the memory floor.
    /// </summary>
    private const int BufferSize = 64 * 1024;

    private readonly FileStream FileStream;
    private StreamReader? _reader;

    public PlainTextReader(string file)
    {
        FileStream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read, bufferSize: BufferSize, FileOptions.SequentialScan | FileOptions.Asynchronous);
    }

    /// <inheritdoc />
    public async IAsyncEnumerable<string?> ReadLineAsync([EnumeratorCancellation] CancellationToken cancellation = default)
    {
        // Testing EndOfStream before each line forces the reader to fault its buffer
        // in separately from the read that follows; reading until null is a single pass.
        _reader ??= new StreamReader(FileStream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true, bufferSize: BufferSize, leaveOpen: true);
        while (await _reader.ReadLineAsync(cancellation).ConfigureAwait(false) is { } line)
        {
            yield return line;
        }
    }

    // Extraction alone can substitute an empty line when UTF-8 bytes contain no '@'.
    // Keep ReadLineAsync lossless for callers that need the actual text.
    internal async IAsyncEnumerable<(string[] Lines, int Count)> ReadExtractionBatchesAsync(
        int batchSize, [EnumeratorCancellation] CancellationToken cancellation = default)
    {
        const int blockSize = 512 * 1024;
        var bytes = GC.AllocateUninitializedArray<byte>((int)Math.Min(FileStream.Length, blockSize - 1) + 1);
        var lines = new string[batchSize];
        var count = 0;
        var end = await FileStream.ReadAtLeastAsync(bytes, bytes.Length, false, cancellation).ConfigureAwait(false);
        var start = 0;
        var wide = bytes.AsSpan(0, end).StartsWith(Encoding.Unicode.Preamble)
            || bytes.AsSpan(0, end).StartsWith(Encoding.BigEndianUnicode.Preamble)
            || bytes.AsSpan(0, end).StartsWith((ReadOnlySpan<byte>)[0, 0, 0xfe, 0xff]);
        if (!wide)
        {
            start = bytes.AsSpan(0, end).StartsWith(Encoding.UTF8.Preamble) ? Encoding.UTF8.Preamble.Length : 0;
            var skipLf = false;
            while (true)
            {
                if (skipLf && start < end && bytes[start] == '\n')
                {
                    start++;
                }
                skipLf = false;
                while (start < end)
                {
                    var length = bytes.AsSpan(start, end - start).IndexOfAny((byte)'\r', (byte)'\n');
                    if (length < 0 && end == bytes.Length)
                    {
                        break;
                    }
                    var terminated = length >= 0;
                    if (!terminated)
                    {
                        length = end - start;
                    }
                    var line = bytes.AsSpan(start, length);
                    lines[count++] = line.Contains((byte)'@') ? Encoding.UTF8.GetString(line) : string.Empty;
                    start += length;
                    if (terminated && bytes[start++] == '\r')
                    {
                        if (start == end)
                        {
                            skipLf = true;
                        }
                        else if (bytes[start] == '\n')
                        {
                            start++;
                        }
                    }
                    if (count == batchSize)
                    {
                        cancellation.ThrowIfCancellationRequested();
                        yield return (lines, count);
                        lines = new string[batchSize];
                        count = 0;
                    }
                }
                if (end < bytes.Length)
                {
                    if (count > 0)
                    {
                        cancellation.ThrowIfCancellationRequested();
                        yield return (lines, count);
                    }
                    yield break;
                }
                if (start == 0)
                {
                    // This line exceeds the block; rewind only its unconsumed bytes
                    // and let StreamReader handle arbitrarily long lines from here.
                    break;
                }
                var tail = end - start;
                bytes.AsSpan(start, tail).CopyTo(bytes);
                start = 0;
                end = tail + await FileStream.ReadAtLeastAsync(bytes.AsMemory(tail), bytes.Length - tail, false, cancellation).ConfigureAwait(false);
            }
        }

        FileStream.Seek(start - end, SeekOrigin.Current);
        // A BOM at the start of a later long line is data, not an encoding switch.
        using var fallback = new StreamReader(FileStream, new UTF8Encoding(false), wide, BufferSize, leaveOpen: true);
        while (await fallback.ReadLineAsync(cancellation).ConfigureAwait(false) is { } line)
        {
            lines[count++] = line;
            if (count == batchSize)
            {
                yield return (lines, count);
                lines = new string[batchSize];
                count = 0;
            }
        }
        if (count > 0)
        {
            yield return (lines, count);
        }
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        _reader?.Dispose();
        await FileStream.DisposeAsync().ConfigureAwait(false);
    }
}
