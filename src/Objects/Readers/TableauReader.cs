using System.ComponentModel;
using System.Diagnostics;
using System.IO.Compression;
using System.Runtime.CompilerServices;
using System.Text;
using System.Xml;

using HaveIBeenPwned.AddressExtractor.Objects.Attributes;

namespace HaveIBeenPwned.AddressExtractor.Objects.Readers;

[ExtensionTypes(".tds", ".tdsx")]
internal sealed class TableauReader(string path, Runtime runtime) : ILineReader
{
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    public async IAsyncEnumerable<string?> ReadLineAsync([EnumeratorCancellation] CancellationToken cancellation = default)
    {
        cancellation.ThrowIfCancellationRequested();
        await using var file = File.OpenRead(path);
        var header = new byte[2];
        await file.ReadAtLeastAsync(header, header.Length, throwOnEndOfStream: false, cancellation).ConfigureAwait(false);
        file.Position = 0;

        // Tableau packages can be named .tds even though the usual extension is .tdsx.
        if (!header.AsSpan().SequenceEqual("PK"u8))
        {
            await foreach (var value in ReadXmlAsync(file, cancellation).ConfigureAwait(false))
            {
                yield return value;
            }
            yield break;
        }

        using var archive = new ZipArchive(file, ZipArchiveMode.Read);
        foreach (var entry in archive.Entries)
        {
            cancellation.ThrowIfCancellationRequested();
            var extension = Path.GetExtension(entry.FullName).ToLowerInvariant();
            switch (extension)
            {
                case ".tds":
                case ".xml":
                    await using (var stream = entry.Open())
                    {
                        await foreach (var value in ReadXmlAsync(stream, cancellation).ConfigureAwait(false))
                        {
                            yield return value;
                        }
                    }
                    break;
                case ".csv":
                case ".tsv":
                case ".txt":
                    using (var reader = new StreamReader(entry.Open()))
                    {
                        while (await reader.ReadLineAsync(cancellation).ConfigureAwait(false) is { } line)
                        {
                            yield return line;
                        }
                    }
                    break;
                case ".hyper":
                case ".xlsx":
                case ".xlsm":
                case ".xls":
                case ".xlsb":
                    await foreach (var value in ReadExtractAsync(entry, extension, cancellation).ConfigureAwait(false))
                    {
                        yield return value;
                    }
                    break;
                case ".tde":
                    Output.Notice($"Skipping legacy Tableau .tde extract in '{path}'. Convert it to .hyper first.");
                    break;
            }
        }
    }

    private static async IAsyncEnumerable<string> ReadXmlAsync(Stream stream, [EnumeratorCancellation] CancellationToken cancellation)
    {
        using var reader = XmlReader.Create(stream, new XmlReaderSettings { Async = true });
        while (await reader.ReadAsync().ConfigureAwait(false))
        {
            cancellation.ThrowIfCancellationRequested();
            if (reader.NodeType is (XmlNodeType.Text or XmlNodeType.CDATA or XmlNodeType.Comment) && reader.Value.Contains('@'))
            {
                yield return reader.Value;
            }
            while (reader.MoveToNextAttribute())
            {
                cancellation.ThrowIfCancellationRequested();
                if (reader.Value.Contains('@'))
                {
                    yield return reader.Value;
                }
            }
        }
    }

    private async IAsyncEnumerable<string?> ReadExtractAsync(ZipArchiveEntry entry, string extension,
        [EnumeratorCancellation] CancellationToken cancellation)
    {
        // These readers require seekable files. Never use a path supplied by the archive.
        var directory = Directory.CreateTempSubdirectory("AddressExtractor-Tableau-");
        var tempPath = Path.Combine(directory.FullName, "data" + extension);
        try
        {
            await using (var source = entry.Open())
            await using (var target = File.Create(tempPath))
            {
                await source.CopyToAsync(target, cancellation).ConfigureAwait(false);
            }

            if (extension == ".hyper")
            {
                await foreach (var value in ReadHyperAsync(tempPath, cancellation).ConfigureAwait(false))
                {
                    yield return value;
                }
            }
            else
            {
                await using var reader = runtime.GetExtension(extension).GetReader(tempPath);
                await foreach (var value in reader.ReadLineAsync(cancellation).ConfigureAwait(false))
                {
                    yield return value;
                }
            }
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    // Resolve from PATH explicitly so Windows cannot pick up python.exe from a data directory.
    internal static string? FindPython()
    {
        var executable = OperatingSystem.IsWindows() ? "python.exe" : "python3";
        return Environment.GetEnvironmentVariable("PATH")?.Split(Path.PathSeparator)
            .Where(Path.IsPathFullyQualified)
            .Select(directory => Path.Combine(directory, executable))
            .FirstOrDefault(File.Exists);
    }

    private static async IAsyncEnumerable<string> ReadHyperAsync(string database, [EnumeratorCancellation] CancellationToken cancellation)
    {
        var python = FindPython() ?? throw new FileNotFoundException("Tableau extracts require Python 3.11+ on PATH and the tableauhyperapi package.");
        var start = new ProcessStartInfo(python)
        {
            WorkingDirectory = AppContext.BaseDirectory,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
            ArgumentList = { "-E", "-P", "-X", "utf8", Path.Combine(AppContext.BaseDirectory, "read_hyper.py"), database }
        };
        using var process = new Process { StartInfo = start };
        try
        {
            process.Start();
        }
        catch (Win32Exception ex)
        {
            throw new IOException($"Tableau extracts require Python 3.11+ on PATH and '{python} -m pip install tableauhyperapi'.", ex);
        }

        try
        {
            var errors = process.StandardError.ReadToEndAsync(cancellation);
            while (await process.StandardOutput.ReadLineAsync(cancellation).ConfigureAwait(false) is { } line)
            {
                cancellation.ThrowIfCancellationRequested();
                yield return line;
            }

            await process.WaitForExitAsync(cancellation).ConfigureAwait(false);
            var message = await errors.ConfigureAwait(false);
            if (process.ExitCode != 0)
            {
                throw new InvalidDataException($"Tableau Hyper reader failed (exit {process.ExitCode}): {message.Trim()}");
            }
        }
        finally
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
            }
        }
    }
}
