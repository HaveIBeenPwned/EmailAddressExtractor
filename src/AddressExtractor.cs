using System.Buffers;
using System.Collections.Frozen;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.RegularExpressions;

using HaveIBeenPwned.AddressExtractor.Objects.Readers;

namespace HaveIBeenPwned.AddressExtractor;

public partial class AddressExtractor
{
    private const string DomainAlphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789.-";
    private static readonly SearchValues<char> DomainChars = SearchValues.Create(DomainAlphabet);
    private static readonly SearchValues<char> AliasChars = SearchValues.Create(DomainAlphabet + "+_");

    /// <summary>
    /// Email Regex pattern with simple checks and no backtrack
    /// </summary>
    [GeneratedRegex(
        """(\\[trn])?(?:[\p{L}\p{M}\p{N}.\-+_]|[\uD800-\uDBFF][\uDC00-\uDFFF])+@[a-z0-9\-\.]{3,}""",
        RegexOptions.ExplicitCapture // Require naming captures; implies '(?:)' on groups. We don't make use of the groups
        | RegexOptions.IgnoreCase // Match upper and lower casing
        | RegexOptions.Compiled // Compile the nodes
        | RegexOptions.Singleline // Singleline mode
        | RegexOptions.NonBacktracking //  guarantees linear-time processing in the length of the input.
        | RegexOptions.CultureInvariant // Allow culture invariant character matching
    )]
    public static partial Regex LooseMatch();

    #region File Extraction
    public static async IAsyncEnumerable<string> ExtractFileAddressesAsync(ILineReader reader, [EnumeratorCancellation] CancellationToken cancellation = default)
    {
        await foreach (var line in reader.ReadLineAsync(cancellation).ConfigureAwait(false))
        {
            cancellation.ThrowIfCancellationRequested();
            foreach (var address in ExtractAddresses(line))
            {
                yield return address;
            }
        }
    }

    #endregion
    #region String Extraction
    /// <summary>
    /// Builds a matcher equivalent to <see cref="LooseMatch"/> for a single caller to own.
    /// <see cref="Regex"/> keeps one runner cached internally, so a shared instance under
    /// heavy concurrency misses that cache on nearly every call and allocates a fresh
    /// runner, and a <see cref="Match"/> along with it.
    /// </summary>
    internal static Regex CreateMatcher()
    {
        var prototype = LooseMatch();
        return new Regex(prototype.ToString(), prototype.Options);
    }

    public static HashSet<string> ExtractAddresses(ReadOnlySpan<char> content)
        => ExtractAddresses(LooseMatch(), content);

    internal static HashSet<string> ExtractAddresses(Regex? matcher, ReadOnlySpan<char> content, FrozenSet<string>? tlds = null)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        ReadOnlyMemory<char> lastDomain = default;
        ExtractInto(ref matcher, content, set, ref lastDomain, tlds);
        return set;
    }

    // Both caches belong to a caller using the same immutable TLD policy.
    // A worker can keep the set across lines and publish just the new addresses.
    internal static void ExtractInto(ref Regex? matcher, ReadOnlySpan<char> content, HashSet<string> set,
        ref ReadOnlyMemory<char> lastDomain, FrozenSet<string>? tlds = null, List<string>? additions = null)
    {
        var at = content.IndexOf('@');
        if (at < 0)
        {
            return;
        }

        if (Ascii.IsValid(content))
        {
            do
            {
                var start = content[..at].LastIndexOfAnyExcept(AliasChars) + 1;
                var rest = content[(at + 1)..];
                if (start != at)
                {
                    var length = rest.IndexOfAnyExcept(DomainChars);
                    if (length < 0)
                    {
                        length = rest.Length;
                    }
                    if (length >= 3)
                    {
                        // The optional escape consumes its letter only if a nonempty alias remains.
                        if (start > 0 && content[start - 1] == '\\' && at - start > 1
                            && content[start] is 't' or 'T' or 'r' or 'R' or 'n' or 'N')
                        {
                            start++;
                        }
                        AddCandidate(content[start..(at + 1 + length)], at - start, set, ref lastDomain, tlds, additions);
                        // Even a rejected candidate consumes its entire greedy domain.
                        rest = rest[length..];
                    }
                }
                content = rest;
                at = content.IndexOf('@');
            } while (at >= 0);
            return;
        }

        matcher ??= CreateMatcher();
        // Regex categories operate on UTF-16 code units. Split at supplementary
        // delimiters so the pair alternative in LooseMatch only sees writing characters.
        var index = 0;
        while (index < content.Length)
        {
            var offset = content[index..].IndexOfAnyInRange('\uD800', '\uDBFF');
            if (offset < 0)
            {
                break;
            }
            index += offset;
            if (Rune.DecodeFromUtf16(content[index..], out var rune, out var length) == OperationStatus.Done
                && !EmailValidation.IsAliasWritingCharacter(rune, allowMark: true))
            {
                ExtractUnicodeSegment(matcher, content[..index], set, ref lastDomain, tlds, additions);
                content = content[(index + length)..];
                index = 0;
            }
            else
            {
                index += length;
            }
        }
        ExtractUnicodeSegment(matcher, content, set, ref lastDomain, tlds, additions);
    }

    private static void ExtractUnicodeSegment(Regex matcher, ReadOnlySpan<char> content, HashSet<string> set,
        ref ReadOnlyMemory<char> lastDomain, FrozenSet<string>? tlds, List<string>? additions)
    {
        var enumerator = matcher.EnumerateMatches(content);
        while (enumerator.MoveNext())
        {
            var candidate = content.Slice(enumerator.Current.Index, enumerator.Current.Length);
            if (candidate[0] == '\\')
            {
                candidate = candidate[2..];
            }
            AddCandidate(candidate, candidate.IndexOf('@'), set, ref lastDomain, tlds, additions);
        }
    }

    private static void AddCandidate(ReadOnlySpan<char> match, int at, HashSet<string> set, ref ReadOnlyMemory<char> lastDomain, FrozenSet<string>? tlds, List<string>? additions)
    {
        if (match.Length > 255 || at > 64)
        {
            return;
        }

        Span<char> lower = stackalloc char[match.Length];
        match.ToLowerInvariant(lower);
        if (set.Count != 0 && set.GetAlternateLookup<ReadOnlySpan<char>>().Contains(lower))
        {
            return;
        }
        var domain = lower[(at + 1)..];
        if (EmailValidation.IsAliasValid(lower[..at]) && (domain.SequenceEqual(lastDomain.Span) || EmailValidation.IsDomainValid(domain, tlds)))
        {
            var address = new string(lower);
            set.Add(address);
            additions?.Add(address);
            lastDomain = address.AsMemory(at + 1);
        }
    }

    #endregion
}
