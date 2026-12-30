using System.Diagnostics;
using System.IO.Compression;

using HaveIBeenPwned.AddressExtractor.Objects;
using HaveIBeenPwned.AddressExtractor.Objects.Readers;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace HaveIBeenPwned.AddressExtractor.Tests;

[TestClass]
public class TableauReaderTests
{
    private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("TableauReaderTests-");

    [TestCleanup]
    public void Cleanup() => _directory.Delete(recursive: true);

    [TestMethod]
    public async Task ReadsStandaloneXmlWithoutFollowingConnectionsAsync()
    {
        var path = Path.Combine(_directory.FullName, "plain.TDS");
        await File.WriteAllTextAsync(path, """
            <datasource>
              <connection dbname="outside.csv" username="OWNER&#64;example.com" />
              <caption>Call support@example.com</caption>
              <calculation><![CDATA[<other@example.com>]]></calculation>
            </datasource>
            """).ConfigureAwait(false);
        await File.WriteAllTextAsync(Path.Combine(_directory.FullName, "outside.csv"), "outside@example.com").ConfigureAwait(false);

        CollectionAssert.AreEquivalent(new[] { "owner@example.com", "support@example.com", "other@example.com" },
            await ExtractAsync(path).ConfigureAwait(false));
    }

    [TestMethod]
    [DataRow(".tds")]
    [DataRow(".TDSX")]
    public async Task ReadsPackagedXmlAndTextAsync(string extension)
    {
        var path = Path.Combine(_directory.FullName, "package" + extension);
        using (var archive = ZipFile.Open(path, ZipArchiveMode.Create))
        {
            WriteEntry(archive, "source.TDS", "<datasource owner='owner&#64;example.com'/>");
            WriteEntry(archive, "Data/contacts.CSV", "name,email\nAlice,alice@example.com");
            WriteEntry(archive, "Data/more.tsv", "more\tmore@example.com");
            WriteEntry(archive, "unknown.bin", "ignored@example.com");
        }

        CollectionAssert.AreEquivalent(new[] { "owner@example.com", "alice@example.com", "more@example.com" },
            await ExtractAsync(path).ConfigureAwait(false));
    }

    [TestMethod]
    public async Task LargeXmlBypassesRawAtSymbolScanAsync()
    {
        var path = Path.Combine(_directory.FullName, "large.TDS");
        var output = Path.Combine(_directory.FullName, "results.txt");
        await File.WriteAllTextAsync(path, "<datasource owner='encoded&#64;example.com'>" +
            new string(' ', (int)Config.Defaults.MINIMUM_FILE_SIZE_FOR_AT_SYMBOL_QUICK_SCAN) + "</datasource>").ConfigureAwait(false);

        Assert.AreEqual(0, await Program.Main([path, "-y", "-o", output]).ConfigureAwait(false));
        CollectionAssert.AreEqual(new[] { "encoded@example.com" }, await File.ReadAllLinesAsync(output).ConfigureAwait(false));
    }

    [TestMethod]
    public async Task CancellationReleasesArchiveAsync()
    {
        var path = Path.Combine(_directory.FullName, "cancel.tds");
        using (var archive = ZipFile.Open(path, ZipArchiveMode.Create))
        {
            WriteEntry(archive, "one.tds", "<source>first@example.com</source>");
            WriteEntry(archive, "two.tds", "<source>second@example.com</source>");
        }

        using var cancellation = new CancellationTokenSource();
        await using var reader = new TableauReader(path, new Runtime());
        await using var lines = reader.ReadLineAsync(cancellation.Token).GetAsyncEnumerator();
        Assert.IsTrue(await lines.MoveNextAsync().ConfigureAwait(false));
        await cancellation.CancelAsync().ConfigureAwait(false);
        await Assert.ThrowsExceptionAsync<OperationCanceledException>(async () =>
        {
            await lines.MoveNextAsync().ConfigureAwait(false);
        }).ConfigureAwait(false);
        using var exclusive = File.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
    }

    [TestMethod]
    public async Task ReadsAllHyperTablesAndExtractsAsync()
    {
        var python = TableauReader.FindPython();
        if (python is null)
        {
            Assert.Inconclusive("The Hyper integration test requires Python 3.11+ and tableauhyperapi.");
        }

        const string createDatabase = """"
            import sys
            try:
                from tableauhyperapi import Connection, CreateMode, HyperProcess, Telemetry
            except ImportError:
                sys.exit(77)
            with HyperProcess(Telemetry.DO_NOT_SEND_USAGE_DATA_TO_TABLEAU, parameters={"log_config": ""}) as h:
                with Connection(h.endpoint, sys.argv[1], CreateMode.CREATE) as db:
                    db.execute_command('CREATE SCHEMA "Extract"')
                    db.execute_command('CREATE TABLE "Extract"."Odd""Table" ("notes" TEXT, "a""b" VARCHAR(128), "id" INT)')
                    db.execute_command("""INSERT INTO "Extract"."Odd""Table" VALUES
                        ('Contact ALICE@example.com or renée@example.com', NULL, 1),
                        ('no match', 'alias+other@example.org', 2)""")
                    db.execute_command('CREATE TABLE "public"."Other" ("detail" JSON)')
                    db.execute_command("""INSERT INTO "public"."Other" VALUES ('{"to":"other@example.com"}')""")
            """";
        var database = Path.Combine(_directory.FullName, "test.hyper");
        using var process = Process.Start(new ProcessStartInfo(python)
        {
            UseShellExecute = false,
            RedirectStandardError = true,
            ArgumentList = { "-E", "-P", "-X", "utf8", "-c", createDatabase, database }
        })!;
        var errors = await process.StandardError.ReadToEndAsync().ConfigureAwait(false);
        await process.WaitForExitAsync().ConfigureAwait(false);
        if (process.ExitCode == 77)
        {
            Assert.Inconclusive("Install tableauhyperapi to run the Hyper integration test.");
        }
        Assert.AreEqual(0, process.ExitCode, errors);

        var path = Path.Combine(_directory.FullName, "multiple.tds");
        using (var archive = ZipFile.Open(path, ZipArchiveMode.Create))
        {
            archive.CreateEntryFromFile(database, "Data/Extracts/first.hyper");
            archive.CreateEntryFromFile(database, "../second.HYPER");
        }

        var expected = new[] { "alice@example.com", "renée@example.com", "alias+other@example.org", "other@example.com" };
        CollectionAssert.AreEquivalent(expected.Concat(expected).ToArray(), await ExtractAsync(path).ConfigureAwait(false));
    }

    private static async Task<string[]> ExtractAsync(string path)
    {
        await using var reader = new Runtime().GetExtensionFromPath(path).GetReader(path);
        Assert.IsInstanceOfType<TableauReader>(reader);
        return await AddressExtractor.ExtractFileAddressesAsync(reader).ToArrayAsync().ConfigureAwait(false);
    }

    private static void WriteEntry(ZipArchive archive, string name, string value)
    {
        using var writer = new StreamWriter(archive.CreateEntry(name).Open());
        writer.Write(value);
    }
}
