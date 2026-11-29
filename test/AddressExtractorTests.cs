using HaveIBeenPwned.AddressExtractor.Objects;

using Microsoft.Data.Sqlite;
using Microsoft.VisualStudio.TestTools.UnitTesting;

using Parquet.Serialization;

namespace HaveIBeenPwned.AddressExtractor.Tests;

[TestClass]
public class AddressExtractorTests
{
    [TestMethod]
    public void NullTextProducesNoAddresses()
    {
        Assert.AreEqual(0, AddressExtractor.ExtractAddresses(null).Count);
    }

    [TestMethod]
    public async Task ExpectedAddressesAreExtractedFromFileAsync()
    {
        var expected = new List<string> {
              "test1@example.com",
              "test3@example.com",
              "test4@example.com",
              "test-5@example.com",
              "test+6@example.com",
              "test_8@example.com",
              "test.9@example.com",
              "12@example.com",
              "13@exmple.com",
              "test14@example.com",
              "15@example.com" };

        var result = await ExtractAddressesFromFileAsync(@"../../../../TestData/SingleFile/SingleSmallFile.txt").ConfigureAwait(false);

        // Assert
        CollectionAssert.AreEquivalent(expected, result.ToArray());
    }

    [TestMethod]
    public async Task EmailAddressIsExtractedFromPdfFileAsync()
    {
        var result = await ExtractAddressesFromFileAsync(@"../../../../TestData/SingleFile/PdfFile.pdf").ConfigureAwait(false);

        // Assert
        Assert.AreEqual(1, result.Count, "One email address should be extracted from the PDF");
        Assert.AreEqual("emailemail@email.com", result.First(), "The extracted email should match the PDF contents");
    }

    [TestMethod]
    public async Task AddressAfterBlankLineIsFoundAsync()
    {
        var result = await ExtractAddressesFromFileAsync(@"../../../../TestData/SingleFile/FileWithBlankLine.txt").ConfigureAwait(false);

        // Assert
        Assert.AreEqual(1, result.Count, "One address should be extracted");
    }

    [TestMethod]
    public async Task EmailAddressIsExtractedFromYamlFileAsync()
    {
        var tempFile = Path.Combine(Path.GetTempPath(), $"EmailAddressExtractorTests-{Guid.NewGuid():N}.yaml");

        try
        {
            await File.WriteAllTextAsync(tempFile, "email: yamltest@example.com").ConfigureAwait(false);

            var result = await ExtractAddressesFromFileAsync(tempFile).ConfigureAwait(false);

            Assert.AreEqual(1, result.Count, "One email address should be extracted from the YAML file");
            Assert.AreEqual("yamltest@example.com", result.First(), "The extracted email should match the YAML contents");
        }
        finally
        {
            if (File.Exists(tempFile))
            {
                File.Delete(tempFile);
            }
        }
    }

    [TestMethod]
    public async Task EmailAddressesAreExtractedFromParquetFileAsync()
    {
        var tempFile = Path.Combine(Path.GetTempPath(), $"EmailAddressExtractorTests-{Guid.NewGuid():N}.parquet");
        var textFile = $"{tempFile}.txt";

        try
        {
            await using (var stream = new FileStream(tempFile, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                await ParquetSerializer.SerializeAsync(
                    [
                        new ParquetEmailRow
                        {
                            Email = "parquet@example.com",
                            Notes = "backup: parquet-alt@example.com",
                            Aliases = ["parquet-list@example.com"]
                        },
                        new ParquetEmailRow
                        {
                            Email = "",
                            Notes = "seen by parquet-audit@example.com",
                            Aliases = []
                        }
                    ],
                    stream).ConfigureAwait(false);
            }

            var result = await ExtractAddressesFromFileAsync(tempFile).ConfigureAwait(false);

            CollectionAssert.AreEquivalent(
                new[]
                {
                    "parquet@example.com",
                    "parquet-alt@example.com",
                    "parquet-list@example.com",
                    "parquet-audit@example.com"
                },
                result.ToArray(),
                "The extractor should parse email addresses from Parquet row data");

            var extractedText = await File.ReadAllTextAsync(textFile).ConfigureAwait(false);
            StringAssert.Contains(extractedText, "parquet@example.com");
            StringAssert.Contains(extractedText, "parquet-alt@example.com");
            StringAssert.Contains(extractedText, "parquet-list@example.com");
            StringAssert.Contains(extractedText, "parquet-audit@example.com");
        }
        finally
        {
            if (File.Exists(tempFile))
            {
                File.Delete(tempFile);
            }

            if (File.Exists(textFile))
            {
                File.Delete(textFile);
            }
        }
    }

    [TestMethod]
    public async Task EmailAddressIsExtractedFromSqliteFileAsync()
    {
        var tempFile = Path.Combine(Path.GetTempPath(), $"EmailAddressExtractorTests-{Guid.NewGuid():N}.sqlite");

        try
        {
            var connectionString = new SqliteConnectionStringBuilder
            {
                DataSource = tempFile,
                Pooling = false
            }.ToString();

            await using (var connection = new SqliteConnection(connectionString))
            {
                await connection.OpenAsync().ConfigureAwait(false);

                await using var command = connection.CreateCommand();
                command.CommandText = """
                    CREATE TABLE users (email TEXT, notes TEXT);
                    INSERT INTO users (email, notes)
                    VALUES ('sqlite@example.com', 'backup: sqlite-alt@example.com');

                    CREATE TABLE audit (details TEXT);
                    INSERT INTO audit (details)
                    VALUES ('seen by sqlite-audit@example.com');
                    """;

                await command.ExecuteNonQueryAsync().ConfigureAwait(false);
            }

            var result = await ExtractAddressesFromFileAsync(tempFile).ConfigureAwait(false);

            CollectionAssert.AreEquivalent(
                new[]
                {
                    "sqlite@example.com",
                    "sqlite-alt@example.com",
                    "sqlite-audit@example.com"
                },
                result.ToArray(),
                "The extractor should parse email addresses from SQLite table data");
        }
        finally
        {
            if (File.Exists(tempFile))
            {
                File.Delete(tempFile);
            }
        }
    }

    [TestMethod]
    public async Task ReportCountsUniqueAddressesWithinEachFileAsync()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"EmailAddressExtractorTests-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);

        try
        {
            var inputDirectory = Path.Combine(tempRoot, "input");
            Directory.CreateDirectory(inputDirectory);

            var file1 = Path.Combine(inputDirectory, "File1.txt");
            var file2 = Path.Combine(inputDirectory, "File2.txt");

            await File.WriteAllLinesAsync(file1,
            [
                "shared@example.com",
                "shared@example.com",
                "first@example.com"
            ]).ConfigureAwait(false);

            await File.WriteAllLinesAsync(file2,
            [
                "shared@example.com",
                "second@example.com",
                "second@example.com"
            ]).ConfigureAwait(false);

            var outputPath = Path.Combine(tempRoot, "addresses.txt");
            var exitCode = await Program.Main([inputDirectory, "-y", "-o", outputPath]).ConfigureAwait(false);

            Assert.AreEqual(0, exitCode, "Extraction should succeed");

            var reportPath = $"{outputPath}{Config.Defaults.REPORT_FILE_SUFFIX}";
            var report = await File.ReadAllTextAsync(reportPath).ConfigureAwait(false);

            StringAssert.Contains(report, $"{file1}: 2", "The first file should count its own unique addresses, including addresses seen in other files");
            StringAssert.Contains(report, $"{file2}: 2", "The second file should count its own unique addresses, including addresses seen in other files");
        }
        finally
        {
            if (Directory.Exists(tempRoot))
            {
                Directory.Delete(tempRoot, recursive: true);
            }
        }
    }

    [TestMethod]
    public async Task MissingInputFileIsSkippedAndExtractionContinuesAsync()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"EmailAddressExtractorTests-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);

        try
        {
            var validFile = Path.Combine(tempRoot, "ValidInput.txt");
            var missingFile = Path.Combine(tempRoot, "MissingInput.txt");
            var outputPath = Path.Combine(tempRoot, "addresses.txt");

            await File.WriteAllLinesAsync(validFile,
            [
                "valid@example.com",
                "other@example.com"
            ]).ConfigureAwait(false);

            var exitCode = await Program.Main([validFile, missingFile, "-y", "-o", outputPath]).ConfigureAwait(false);

            Assert.AreEqual(0, exitCode, "Extraction should succeed even if one input file cannot be read");

            var extracted = await File.ReadAllLinesAsync(outputPath).ConfigureAwait(false);

            CollectionAssert.AreEquivalent(
                new[]
                {
                    "other@example.com",
                    "valid@example.com"
                },
                extracted,
                "Valid files should still be processed when an invalid input path is skipped");
        }
        finally
        {
            if (Directory.Exists(tempRoot))
            {
                Directory.Delete(tempRoot, recursive: true);
            }
        }
    }

    [TestMethod]
    public void EmailAddressesAreNotCaseSensitive()
    {
        const string ADDRESSES = "test@example.com TEST@EXAMPLE.COM";

        // Act
        var result = AddressExtractor.ExtractAddresses(ADDRESSES);

        // Assert
        Assert.AreEqual(1, result.Count, "Same addresses of different case should be merged");
    }

    [TestMethod]
    public void EmailAddressesAreConvertedToLowercase()
    {
        // Arrange
        const string INPUT = "TEST@EXAMPLE.COM";
        const string EXPECTED = "test@example.com";

        // Act
        var result = AddressExtractor.ExtractAddresses(INPUT);

        // Assert
        Assert.AreEqual(1, result.Count, "One address should be extracted");
        Assert.AreEqual(EXPECTED, result.First(), "Address should always be converted to lowercase");
    }

    [TestMethod]
    public void EmailAddressesInSingleQuotesIsExtracted()
    {
        // Arrange
        const string INPUT = "'test@example.com'";
        const string EXPECTED = "test@example.com";

        // Act
        var result = AddressExtractor.ExtractAddresses(INPUT);

        // Assert
        Assert.AreEqual(1, result.Count, "One address should be extracted");
        Assert.AreEqual(EXPECTED, result.First(), "Address should be extracted from single quotes");
    }

    [TestMethod]
    public void EmailAddressesInSingleQuotesWithTrailingSpaceIsExtracted()
    {
        // Arrange
        const string INPUT = "'test@example.com '";
        const string EXPECTED = "test@example.com";

        // Act
        var result = AddressExtractor.ExtractAddresses(INPUT);

        // Assert
        Assert.AreEqual(1, result.Count, "One address should be extracted");
        Assert.AreEqual(EXPECTED, result.First(), "Address should be extracted from single quotes with trailing space");
    }

    [TestMethod]
    public void EmailAddressesInUrlIsExtracted()
    {
        // Arrange
        const string INPUT = "https://example.com/path/test@example.com";
        const string EXPECTED = "test@example.com";

        // Act
        var result = AddressExtractor.ExtractAddresses(INPUT);

        // Assert
        Assert.AreEqual(1, result.Count, "One address should be extracted");
        Assert.AreEqual(EXPECTED, result.First(), "Address should be extracted from a URL");
    }

    [TestMethod]
    public void EmailAddressesStartingWithBacktickIsExtracted()
    {
        // Arrange
        const string INPUT = @"`test@example.com'";
        const string EXPECTED = "test@example.com";

        // Act
        var result = AddressExtractor.ExtractAddresses(INPUT);

        // Assert
        Assert.AreEqual(1, result.Count, "One address should be extracted");
        Assert.AreEqual(EXPECTED, result.First(), "Address should be extracted when beginning with backslash");
    }

    [TestMethod]
    public void EmailAddressesInDoubleQuotesIsExtracted()
    {
        // Arrange
        const string INPUT = "\"test@example.com\"";
        const string EXPECTED = "test@example.com";

        // Act
        var result = AddressExtractor.ExtractAddresses(INPUT);

        // Assert
        Assert.AreEqual(1, result.Count, "One address should be extracted");
        Assert.AreEqual(EXPECTED, result.First(), "Address should be extracted from double quotes");
    }

    [TestMethod]
    public void EmailAddressesWithOnlyOpeningDoubleQuoteIsExtracted()
    {
        // Arrange
        const string INPUT = "\"test@example.com";
        const string EXPECTED = "test@example.com";

        // Act
        var result = AddressExtractor.ExtractAddresses(INPUT);

        // Assert
        Assert.AreEqual(1, result.Count, "One address should be extracted");
        Assert.AreEqual(EXPECTED, result.First(), "Address should be extracted from opening double quote");
    }

    [TestMethod]
    public void EmailAddressesWithInDoubleQuotesWithTrailingSpacesIsExtracted()
    {
        // Arrange
        const string INPUT = "\"test@example.com      \"";
        const string EXPECTED = "test@example.com";

        // Act
        var result = AddressExtractor.ExtractAddresses(INPUT);

        // Assert
        Assert.AreEqual(1, result.Count, "One address should be extracted");
        Assert.AreEqual(EXPECTED, result.First(), "Address should be extracted from opening double quote");
    }

    [TestMethod]
    public void EmailAddressesInEscapedDoubleQuotesIsExtracted()
    {
        // Arrange
        const string INPUT = "\\\"test@example.com\\\"";
        const string EXPECTED = "test@example.com";

        // Act
        var result = AddressExtractor.ExtractAddresses(INPUT);

        // Assert
        Assert.AreEqual(1, result.Count, "One address should be extracted");
        Assert.AreEqual(EXPECTED, result.First(), "Address should be extracted from escaped double quotes");
    }

    [TestMethod]
    public void EmailAddressesInQuotesWithLeadingExclamationMarkIsInvalid()
    {
        // Arrange
        const string INPUT = "'!test@example.com'";
        const string EXPECTED = "test@example.com";

        // Act
        var result = AddressExtractor.ExtractAddresses(INPUT);

        // Assert
        Assert.AreEqual(1, result.Count, "One address should be extracted");
        Assert.AreEqual(EXPECTED, result.First(), "Address should be extracted from quotes with trailing space");
    }

    [TestMethod]
    public void EmailAddressesInPipesIsExtracted()
    {
        // Arrange
        const string INPUT = "foo|test@example.com|bar";
        const string EXPECTED = "test@example.com";

        // Act
        var result = AddressExtractor.ExtractAddresses(INPUT);

        // Assert
        Assert.AreEqual(1, result.Count, "One address should be extracted");
        Assert.AreEqual(EXPECTED, result.First(), "Address should be extracted from pipes");
    }

    [TestMethod]
    public void EmailAddressesAfterEqualsSignIsExtracted()
    {
        // Arrange
        const string INPUT = "username=test@example.com";
        const string EXPECTED = "test@example.com";

        // Act
        var result = AddressExtractor.ExtractAddresses(INPUT);

        // Assert
        Assert.AreEqual(1, result.Count, "One address should be extracted");
        Assert.AreEqual(EXPECTED, result.First(), "Address should be extracted after equals sign");
    }

    [TestMethod]
    public void EmailAddressesStartingWithEscapedCarriageReturnlsSignIsExtracted()
    {
        // Arrange
        const string INPUT = "\\rtest@example.com";
        const string EXPECTED = "test@example.com";

        // Act
        var result = AddressExtractor.ExtractAddresses(INPUT);

        // Assert
        Assert.AreEqual(1, result.Count, "One address should be extracted");
        Assert.AreEqual(EXPECTED, result.First(), "Address should be extracted after escaped carriage return");
    }

    [TestMethod]
    public void EmailAddressesStartingWithEscapedNewlinelsSignIsExtracted()
    {
        // Arrange
        const string INPUT = "\\ntest@example.com";
        const string EXPECTED = "test@example.com";

        // Act
        var result = AddressExtractor.ExtractAddresses(INPUT);

        // Assert
        Assert.AreEqual(1, result.Count, "One address should be extracted");
        Assert.AreEqual(EXPECTED, result.First(), "Address should be extracted after escaped newline");
    }

    [TestMethod]
    public void EmailAddressesStartingWithEscapedTablsSignIsExtracted()
    {
        // Arrange
        const string INPUT = "\\ttest@example.com";
        const string EXPECTED = "test@example.com";

        // Act
        var result = AddressExtractor.ExtractAddresses(INPUT);

        // Assert
        Assert.AreEqual(1, result.Count, "One address should be extracted");
        Assert.AreEqual(EXPECTED, result.First(), "Address should be extracted after escaped tab");
    }

    [TestMethod]
    public void EmailAddressesSurroundedWithTildasIsExtracted()
    {
        // Arrange
        const string INPUT = "~test@example.com~";
        const string EXPECTED = "test@example.com";

        // Act
        var result = AddressExtractor.ExtractAddresses(INPUT);

        // Assert
        Assert.AreEqual(1, result.Count, "One address should be extracted");
        Assert.AreEqual(EXPECTED, result.First(), "Address should be extracted from tildas");
    }

    [TestMethod]
    public void AliasWithDashIsValid()
    {
        // Arrange
        const string INPUT = "foo-bar@example.com";

        // Act
        var result = AddressExtractor.ExtractAddresses(INPUT);

        // Assert
        Assert.AreEqual(1, result.Count, "One address should be extracted");
        Assert.AreEqual(INPUT, result.First(), "Address with dash in alias should be extracted");
    }

    [TestMethod]
    public void AliasWithDoubleDashIsValid()
    {
        // Arrange
        const string INPUT = "foo--bar@example.com";

        // Act
        var result = AddressExtractor.ExtractAddresses(INPUT);

        // Assert
        Assert.AreEqual(1, result.Count, "One address should be extracted");
        Assert.AreEqual(INPUT, result.First(), "Address with double dash in alias should be extracted");
    }

    [TestMethod]
    public void EmailAddressInQuotesAreExtracted()
    {
        const string INPUT = """
              "test1@example.com"
              ""test2@example.com""
              'test3@example.com'
              \"test4@example.com\"
              "test5"@example.com
              test6"@example.com
          """;

        var result = AddressExtractor.ExtractAddresses(INPUT);
        Assert.AreEqual(4, result.Count);
    }

    [TestMethod]
    public void LineBreakShouldNotHaltProcessing()
    {
        // Arrange
        const string INPUT = """
              some text
              
              test@example.com
          """;
        const string EXPECTED = "test@example.com";

        // Act
        var result = AddressExtractor.ExtractAddresses(INPUT);

        // Assert
        Assert.AreEqual(EXPECTED, result.First(), "Email should be found");
    }

    [TestMethod]
    public void EmailAddressesCannotHaveDomainStartingWithHyphen()
    {
        // Arrange
        const string INPUT = "test@-example.com";

        // Act
        var result = AddressExtractor.ExtractAddresses(INPUT);

        // Assert
        Assert.AreEqual(0, result.Count, "No results should be returned");
    }

    [TestMethod]
    public void EmailAddressesCannotHaveDomainEndingWithHyphen()
    {
        // Arrange
        const string INPUT = "test@example-.com";

        // Act
        var result = AddressExtractor.ExtractAddresses(INPUT);

        // Assert
        Assert.AreEqual(0, result.Count, "No results should be returned");
    }

    [TestMethod]
    public void EmailAddressesWithKnownFileExtensionsThatAreNotTldsAreIgnored()
    {
        // Arrange
        const string INPUT = "test@example.jpg";

        // Act
        var result = AddressExtractor.ExtractAddresses(INPUT);

        // Assert
        Assert.AreEqual(0, result.Count, "No results should be returned");
    }

    [TestMethod]
    public void CommaShouldTerminateAddress()
    {
        // Arrange
        const string INPUT = "email1@example.com,email2@example.com";
        const string EXPECTED_FIRST = "email1@example.com";
        const string EXPECTED_LAST = "email2@example.com";

        // Act
        var result = AddressExtractor.ExtractAddresses(INPUT);

        // Assert
        Assert.AreEqual(2, result.Count, "Two results should be returned");
        Assert.AreEqual(EXPECTED_FIRST, result.First(), $"First email address must be {EXPECTED_FIRST}");
        Assert.AreEqual(EXPECTED_LAST, result.Last(), $"Last email address must be {EXPECTED_LAST}");
    }

    [TestMethod]
    public void AliasOf64CharsIsValid()
    {
        // Arrange
        var ALIAS = new string('a', 64);
        var INPUT = $"{ALIAS}@example.com";

        // Act
        var result = AddressExtractor.ExtractAddresses(INPUT);

        // Assert
        Assert.AreEqual(1, result.Count, "One result should be returned");
    }

    [TestMethod]
    public void AliasLongerThan64CharsIsInvalid()
    {
        // Arrange
        var ALIAS = new string('a', 65);
        var INPUT = $"{ALIAS}@example.com";

        // Act
        var result = AddressExtractor.ExtractAddresses(INPUT);

        // Assert
        Assert.AreEqual(0, result.Count, "No results should be returned");
    }

    [TestMethod]
    public void WeirdAddressTesting()
    {
        const string INPUT = "'@nicedomain.com";

        // OK if this doesn't throw any exceptions!
        var result = AddressExtractor.ExtractAddresses(INPUT);
        Assert.AreEqual(0, result.Count, "No results should be returned");
    }

    [TestMethod]
    [Ignore("This is a low priority feature so the test is ignored for the moment in the interests of having all green all the way for tests that *should* be working now")]
    public void AliasOnEmojiDomainIsFound()
    {
        // Arrange
        const string INPUT = "example@i❤️.ws is";

        // Act
        var result = AddressExtractor.ExtractAddresses(INPUT);

        // Assert
        Assert.AreNotEqual(0, result.Count, "A result should be returned");
    }

    #region Wrappers

    private readonly Runtime _runtime;

    public AddressExtractorTests()
    {
        _runtime = new Runtime();
    }

    private sealed class ParquetEmailRow
    {
        public string? Email { get; init; }
        public string? Notes { get; init; }
        public string[] Aliases { get; init; } = [];
    }

    private async ValueTask<HashSet<string>> ExtractAddressesFromFileAsync(string path, CancellationToken cancellation = default)
    {
        // Arrange
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var parser = _runtime.GetExtensionFromPath(path);

        await using (var reader = parser.GetReader(path))
        {
            await foreach (var address in AddressExtractor.ExtractFileAddressesAsync(reader, cancellation).ConfigureAwait(false))
            {
                set.Add(address);
            }
        }

        return set;
    }

    #endregion
}
