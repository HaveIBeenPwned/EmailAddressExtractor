# HIBP email address rules

**Scope:** This is the canonical HIBP contract for extracting email addresses from breach data and other unstructured text.
To decide whether a complete candidate meets the extractor's acceptance rules, **validate the whole candidate**.
To find addresses in a bulk file or paste, **extract addresses from text**.
Here, “valid” means **accepted by the extractor**. It does not establish that a mailbox exists or define all valid email syntax.

The fixtures are authoritative for extraction, not for customer search or signup forms.
Do not use the candidate validator as the sole gate for customer-entered addresses, and never scan an address field to recover a different value.
For example, `Mary&Jane@example.org` and `o'connor@example.org` are syntactically valid unquoted addresses:
[RFC 5322 §3.2.3](https://www.rfc-editor.org/rfc/rfc5322#section-3.2.3) permits both `&` and `'` in the local part.
The extractor rejects both whole candidates, but a customer search should look up the supplied address, not a suffix.

**Cross-project compatibility:** Every address emitted by the extractor should be searchable in HIBP.
The converse is not required: a customer may search for an address the extractor would not discover in free text.

The extractor neither looks up MX records nor applies provider-specific rewrites such as removing dots or stripping `+tags`.
File decoding, report counts, and sorting output files are outside this contract.
Copy this entire directory, including `LICENSE`, when sharing the extraction contract.

## Validate one complete extraction candidate

| Rule | Requirement |
|---|---|
| `address` | Use the entire input as given. Do not trim whitespace, strip quotes, or parse a display name. Require exactly one `@` and 3 to 255 UTF-16 code units inclusive, counting the `@`. Apply invariant lowercase before checking either side. |
| `alias` | Before the `@`, require 1 to 64 UTF-16 code units. After lowercasing, allow Unicode letters, marks and numbers (categories L, M and N), plus ASCII `.`, `_`, `-`, `+`. Start with a letter or number. End with a letter, mark, number, `_`, or `-`. Reject `..`. There is no other adjacency rule: `a--b`, `example._`, and `ab-.-` are valid. |
| `domain` | After the `@`, require at least three characters and at least one dot. Require a DNS hostname, not an IP address or bracketed literal. Each dot-separated label contains 1 to 63 ASCII letters, digits, or hyphens, and starts and ends with a letter or digit. **Also reject consecutive hyphens**, even inside a label. Thus `xn--` labels are not accepted. Do not convert an internationalized domain to ASCII first. |
| `tld` | Look up the **entire final label** in the configured TLD set, case-insensitively. A matching prefix, plausible spelling, or minimum suffix length is not enough. |

The character restrictions describe the result of invariant lowercasing; they are not a pre-check rejecting every non-ASCII input.
For example, the Kelvin sign (`U+212A`) lowercases to ASCII `k`.
Do not use locale-specific casing, Unicode normalization, or transliteration: a decomposed accent stays decomposed.
The reference DNS and IP checks are .NET's `Uri.CheckHostName(...) == Dns` and rejection by `IPAddress.TryParse`.

Production uses the [IANA root-zone TLD list](https://data.iana.org/TLD/tlds-alpha-by-domain.txt).
Conformance uses **only** `tlds.json`, a fixed, deliberately incomplete list; it is not a production allowlist.
For example, `.au` is delegated but deliberately absent from the fixture.
Do not fetch anything or merge in a system suffix list when running the cases.

## Extract addresses from text

1. Scan left to right for greedy, **non-overlapping** candidate matches.
   The following is plain regex notation (not a JSON string); interpret categories by Unicode scalar value, and use invariant case-insensitive matching, with no word-boundary assertions:

   ```regex
   (\\[trn])?[\p{L}\p{M}\p{N}.\-+_]+@[a-z0-9.\-]{3,}
   ```

2. The optional prefix is a literal backslash followed by `t`, `r`, or `n` (either case).
   If matched, discard those two characters before validation. Do not unescape the rest of the text.
3. Validate the **entire remaining match** as above. If invalid, discard it and resume after the match.
   Do not trim punctuation or retry progressively shorter substrings.
   A comma after an address is a delimiter; a period is part of the match and can invalidate it.
   Conversely, a character outside the candidate alphabet can delimit a suffix that the extractor accepts on its own.
4. Return the invariant-lowercase form of each valid address once per input string.
   Output order is not significant. No results means an empty collection, not an error.

**Current scanner behavior:**

| Input text | Whole candidate | Scanner output |
|---|---|---|
| `Mary&Jane@example.org` | Reject | `jane@example.org` (required by `scan.ampersand-suffix`) |
| `o'connor@example.org` | Reject | `connor@example.org` (same matching rule) |
| `'a@example.org'` | Reject with quotes included | `a@example.org` (the quotes delimit prose) |

Returning no match for the first two examples while preserving the quoted prose match is a proposal, not the current contract.
Before changing the matcher, assess false positives and lost matches on representative noisy input:
missing an address is different from attributing a breach to a different mailbox.

## Run the contract in any language

Use the three UTF-8 JSON files without editing them. Parse JSON escapes **once**:
for instance `\\n` in JSON denotes backslash + `n`, while `\n` denotes a newline.
`validation.json` and `extraction.json` are arrays of objects with the same three fields:

| Field | Meaning |
|---|---|
| `id` | Stable, unique case name within its file. The prefix identifies the rule (`address`, `alias`, `domain`, `tld`, or `scan`). Report this on failure. |
| `input` | The literal input string after JSON decoding. Do not split it or pre-normalize it. |
| `expected` | Boolean for whole-candidate validation; array of exact lowercase strings for extraction. |

```text
tlds = load("tlds.json")                         # case-insensitive membership
for case in load("validation.json"):
    assert validate(case.input, tlds) == case.expected, case.id
for case in load("extraction.json"):
    assert sorted(extract(case.input, tlds)) == sorted(case.expected), case.id
```

Compare extraction outputs case-sensitively and without discarding duplicates in the comparison.
Checking only the count or testing whether any match exists will miss truncated, extra, or incorrectly normalized addresses.
The .NET reference project runs these same vectors offline with:

```powershell
dotnet test test\AddressExtractorTest.csproj --filter "FullyQualifiedName~ConformanceTests"
```

For a handoff, record the source Git commit alongside your copy.
When changing policy, update the rule and both affected case sets together.
Include a positive example and a nearby negative counterexample; use synthetic addresses only.
Keep the fixed list independent of live IANA changes so a passing case means the same thing on every run.
