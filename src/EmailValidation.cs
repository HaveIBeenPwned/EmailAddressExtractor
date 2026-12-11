using System.Buffers;
using System.Collections.Frozen;
using System.Globalization;
using System.Net;
using System.Text;

namespace HaveIBeenPwned.AddressExtractor;

public static class EmailValidation
{
    private static readonly Lazy<FrozenSet<string>> _validTlds = new(FetchTlds, true);
    private static readonly char[] _separators = ['\r', '\n'];

    private static FrozenSet<string> FetchTlds()
    {
        var content = new HttpClient().GetStringAsync("http://data.iana.org/TLD/tlds-alpha-by-domain.txt").GetAwaiter().GetResult();
        return content.Split(_separators, StringSplitOptions.RemoveEmptyEntries)
            .ToFrozenSet(StringComparer.OrdinalIgnoreCase);
    }

    public static bool IsValidEmail(string email) => IsValidEmail(email.AsSpan());

    public static bool IsValidEmail(ReadOnlySpan<char> email)
        => IsValidEmail(email, null);

    internal static bool IsValidEmail(ReadOnlySpan<char> email, FrozenSet<string>? tlds)
    {
        if (email.Count('@') != 1 || email.Length < 3 || email.Length > 255)
        {
            return false;
        }

        Span<char> lowerEmail = stackalloc char[email.Length];
        email.ToLowerInvariant(lowerEmail);
        ReadOnlySpan<char> readOnlyLower = lowerEmail;
        Span<Range> ranges = stackalloc Range[2];
        readOnlyLower.Split(ranges, '@');

        if (!IsAliasValid(readOnlyLower[ranges[0]]) || !IsDomainValid(readOnlyLower[ranges[1]], tlds))
        {
            return false;
        }

        return true;
    }

    public static bool IsDomainValid(ReadOnlySpan<char> domain)
        => IsDomainValid(domain, null);

    internal static bool IsDomainValid(ReadOnlySpan<char> domain, FrozenSet<string>? tlds)
    {
        // Domain must have at least three characters
        if (domain.Length < 3)
        {
            return false;
        }

        // First and last characters must be alphanumeric
        if (!IsCharAlphanumeric(domain[0]) || !IsCharAlphanumeric(domain[^1]))
        {
            return false;
        }

        // Domain must contain at least one dot
        if (domain.IndexOf('.') == -1)
        {
            return false;
        }

        // We've already checked the first and last characters
        for (var i = 1; i < domain.Length - 1; i++)
        {
            // Must be alphanumeric or a valid non-alphanumeric character
            if (!IsCharValidInDomain(domain[i]))
            {
                return false;
            }

            // Can't have two non-alphanumeric characters in a row
            if (IsNonAlphaCharValidInDomain(domain[i]) && IsNonAlphaCharValidInDomain(domain[i + 1]))
            {
                return false;
            }
        }

        // A dotted ASCII LDH name of at most 64 chars cannot have a label longer
        // than 63. A leading letter excludes IPv4 (and the alphabet excludes IPv6).
        // Keep the framework checks for numeric forms and longer label boundaries.
        if ((domain.Length > 64 || !char.IsAsciiLetter(domain[0]))
            && (IPAddress.TryParse(domain, out _) || Uri.CheckHostName(domain.ToString()) != UriHostNameType.Dns))
        {
            return false;
        }

        // Let's make sure the TLD is valid
        var tld = domain[(domain.LastIndexOf('.') + 1)..];
        if (!(tlds ?? _validTlds.Value).GetAlternateLookup<ReadOnlySpan<char>>().Contains(tld))
        {
            return false;
        }

        return true;
    }

    public static bool IsAliasValid(ReadOnlySpan<char> alias)
    {
        // Alias must be between 1 and 64 characters
        if (alias.Length > 64 || alias.Length < 1)
        {
            return false;
        }

        for (var i = 0; i < alias.Length; i++)
        {
            var ch = alias[i];
            if (char.IsAsciiLetterOrDigit(ch))
            {
                continue;
            }
            if (!char.IsAscii(ch))
            {
                if (Rune.DecodeFromUtf16(alias[i..], out var rune, out var length) != OperationStatus.Done
                    || !IsAliasWritingCharacter(rune, allowMark: i != 0))
                {
                    return false;
                }
                i += length - 1;
                continue;
            }
            if (i == 0 || ch is not ('.' or '-' or '_' or '+')
                || (i == alias.Length - 1 && ch is '.' or '+')
                || (ch == '.' && alias[i - 1] == '.'))
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsCharAlphanumeric(char input)
    {
        return (input >= 'a' && input <= 'z') || (input >= 'A' && input <= 'Z') || (input >= '0' && input <= '9');
    }

    private static bool IsCharValidInDomain(char input)
    {
        return IsCharAlphanumeric(input) || IsNonAlphaCharValidInDomain(input);
    }

    internal static bool IsAliasWritingCharacter(Rune rune, bool allowMark)
        => Rune.IsLetter(rune) || Rune.IsNumber(rune) || (allowMark && Rune.GetUnicodeCategory(rune)
            is UnicodeCategory.NonSpacingMark or UnicodeCategory.SpacingCombiningMark or UnicodeCategory.EnclosingMark);

    // List of valid non-alphanumeric characters in a domain
    private static bool IsNonAlphaCharValidInDomain(char input)
    {
        return input == '.' || input == '-';
    }

}
