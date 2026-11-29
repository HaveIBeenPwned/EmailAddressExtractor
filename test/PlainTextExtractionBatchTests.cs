using System.Text;

using HaveIBeenPwned.AddressExtractor.Objects.Readers;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace HaveIBeenPwned.AddressExtractor.Tests;

[TestClass]
public class PlainTextExtractionBatchTests
{
    [TestMethod]
    public async Task BatchesAgreeWithStreamReaderAtByteBoundariesAsync()
    {
        const int block = 512 * 1024;
        var utf8 = Encoding.UTF8;
        // Split CR/LF, then a multibyte character in an address-bearing line;
        // later force long-line fallback starting with bytes resembling a UTF-16 BOM.
        byte[] content = [
            .. utf8.GetPreamble(), .. utf8.GetBytes(new string('x', block - 4)), 13, 10,
            .. utf8.GetBytes(new string('x', 31)), 10,
            .. utf8.GetBytes(new string(' ', block - 34)), .. "Kate@example.com"u8, 10,
            0xff, 0xfe, .. utf8.GetBytes(new string(' ', block)), .. "tail@example.net"u8, 13,
            .. "final@example.org"u8, 0xe2
        ];
        await AssertMatchesAsync(content).ConfigureAwait(false);
    }

    [TestMethod]
    public async Task BatchesRespectAllStreamReaderPreamblesAsync()
    {
        const string payload = "\r\nKate@example.net\rtext\na@host.org\0b@host.com";
        Encoding[] encodings = [Encoding.UTF8, Encoding.Unicode, Encoding.BigEndianUnicode,
            Encoding.UTF32, new UTF32Encoding(bigEndian: true, byteOrderMark: true)];
        foreach (var encoding in encodings)
        {
            await AssertMatchesAsync([.. encoding.GetPreamble(), .. encoding.GetBytes(payload)]).ConfigureAwait(false);
        }
    }

    [TestMethod]
    public async Task CancellationStopsBufferedBatchDeliveryAsync()
    {
        var path = Path.GetTempFileName();
        try
        {
            await File.WriteAllTextAsync(path, "a@b.org\nb@c.net\nc@d.org").ConfigureAwait(false);
            using var cancel = new CancellationTokenSource();
            await using var reader = new PlainTextReader(path);
            await using var batches = reader.ReadExtractionBatchesAsync(1, cancel.Token).GetAsyncEnumerator();
            Assert.IsTrue(await batches.MoveNextAsync().ConfigureAwait(false));
            await cancel.CancelAsync().ConfigureAwait(false);
            await Assert.ThrowsExactlyAsync<OperationCanceledException>(async () =>
            {
                await batches.MoveNextAsync().ConfigureAwait(false);
            }).ConfigureAwait(false);
        }
        finally
        {
            File.Delete(path);
        }
    }

    private static async Task AssertMatchesAsync(byte[] content)
    {
        var path = Path.GetTempFileName();
        try
        {
            await File.WriteAllBytesAsync(path, content).ConfigureAwait(false);
            var expected = await File.ReadAllLinesAsync(path).ConfigureAwait(false);
            var index = 0;
            await using var reader = new PlainTextReader(path);
            await foreach (var (lines, count) in reader.ReadExtractionBatchesAsync(2).ConfigureAwait(false))
            {
                for (var i = 0; i < count; i++, index++)
                {
                    if (expected[index].Contains('@'))
                    {
                        Assert.AreEqual(expected[index], lines[i], $"Line {index}");
                    }
                    else
                    {
                        Assert.IsFalse(lines[i].Contains('@'), $"Line {index}");
                    }
                }
            }
            Assert.AreEqual(expected.Length, index);
        }
        finally
        {
            File.Delete(path);
        }
    }
}
