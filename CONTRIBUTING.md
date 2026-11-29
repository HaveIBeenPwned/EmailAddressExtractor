# Contributing

## Changing email address rules

Start with the [portable rules package](spec/README.md).
Update the Markdown rule and its JSON cases alongside the implementation.
For whole-address policy, test `EmailValidation`; for scanning text, assert the exact outputs of `AddressExtractor`.
The conformance tests run the same code as production with a fixed test-only TLD set.

```powershell
dotnet test test\AddressExtractorTest.csproj --filter "FullyQualifiedName~ConformanceTests"
dotnet test test\AddressExtractorTest.csproj
```

For performance changes, compare representative input with `--debug`.
Check that the extracted addresses and per-file counts remain unchanged.

## Adding a file reader

Add the reader to `src\Objects\Readers` and declare its extensions with `[ExtensionTypes(".extension")]`.
Readers implement `ILineReader` and are discovered by reflection.
Use constructor parameters of type `string` (file path), `Runtime`, or `Config`, following the existing readers.
Each file gets its own reader instance.

Implement `ReadLineAsync(CancellationToken)` to yield decoded text segments for the shared extractor.
Stream large inputs, forward cancellation, and implement `DisposeAsync()` to release streams and other resources.
Add a format-specific test under `test` that checks the exact extracted addresses.
