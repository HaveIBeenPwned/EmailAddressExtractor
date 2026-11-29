using System.Collections.Frozen;
using System.Text.Json;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace HaveIBeenPwned.AddressExtractor.Tests;

[TestClass]
public class ConformanceTests
{
    private static readonly FrozenSet<string> Tlds = ReadJson("tlds.json")
        .Deserialize<string[]>()!.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    public static IEnumerable<object[]> ValidationCases() => Cases("validation.json");
    public static IEnumerable<object[]> ExtractionCases() => Cases("extraction.json");

    [TestMethod]
    [DynamicData(nameof(ValidationCases))]
    public void ValidateWholeAddress(string id, string input, string expected)
    {
        Assert.AreEqual(bool.Parse(expected), EmailValidation.IsValidEmail(input, Tlds), id);
    }

    [TestMethod]
    [DynamicData(nameof(ExtractionCases))]
    public void ExtractExactAddresses(string id, string input, string expected)
    {
        var actual = AddressExtractor.ExtractAddresses(AddressExtractor.LooseMatch(), input, Tlds);
        CollectionAssert.AreEquivalent(JsonSerializer.Deserialize<string[]>(expected)!, actual.ToArray(), id);
    }

    [TestMethod]
    public void ScannerAgreesWithGreedyRegexAndWholeAddressValidator()
    {
        string[] pieces = [@"\N", @"\t", @"\R", "x", "@", "@ab", "@abc", "@a.org", ";", ".", "+", "_",
            "ok@example.com", "OK@EXAMPLE.COM", "K", "記", new string('a', 64), new string('x', 65)];
        var random = new Random(20261130);
        var matcher = AddressExtractor.CreateMatcher();
        for (var i = 0; i < 4096; i++)
        {
            var input = string.Concat(Enumerable.Range(0, random.Next(2, 24)).Select(_ => pieces[random.Next(pieces.Length)]));
            var expected = new HashSet<string>(StringComparer.Ordinal);
            foreach (var match in matcher.EnumerateMatches(input))
            {
                var candidate = input.AsSpan(match.Index, match.Length);
                if (candidate[0] == '\\')
                {
                    candidate = candidate[2..];
                }
                if (EmailValidation.IsValidEmail(candidate, Tlds))
                {
                    expected.Add(candidate.ToString().ToLowerInvariant());
                }
            }
            CollectionAssert.AreEquivalent(expected.ToArray(), AddressExtractor.ExtractAddresses(matcher, input, Tlds).ToArray(), input);
        }
    }

    private static JsonElement ReadJson(string name) =>
        JsonSerializer.Deserialize<JsonElement>(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "spec", name)));

    private static IEnumerable<object[]> Cases(string name)
    {
        var rows = ReadJson(name);
        Assert.IsTrue(rows.GetArrayLength() > 0, name);
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var row in rows.EnumerateArray())
        {
            var id = row.GetProperty("id").GetString()!;
            Assert.IsTrue(ids.Add(id), $"Duplicate case ID: {id}");
            yield return [id, row.GetProperty("input").GetString()!, row.GetProperty("expected").GetRawText()];
        }
    }
}
