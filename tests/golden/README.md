# Golden tests

Each fixture pairs a C# input with a stable `.expected` output in `lowering`, `worker`, `vc`, `analyzer`, or `build-task`. Discovery rejects orphan expectations; normal runs reject missing expectations. Files use UTF-8 without BOM and LF. [GoldenTest.cs](../../eng/testing/GoldenTest.cs) owns discovery, comparison, and guarded updates.

## Run a stage

From the repository root:

```text
dotnet test src/SharpProof.Frontend.Tests/SharpProof.Frontend.Tests.csproj --filter FullyQualifiedName~GoldenLoweringTests
dotnet test src/SharpProof.Worker.Tests/SharpProof.Worker.Tests.csproj --filter FullyQualifiedName~GoldenWorkerTests

dotnet test src/SharpProof.Worker.Tests/SharpProof.Worker.Tests.csproj --filter FullyQualifiedName~GoldenVcRegressionTests
dotnet test src/SharpProof.Analyzer.Tests/SharpProof.Analyzer.Tests.csproj --filter FullyQualifiedName~GoldenAnalyzerTests
dotnet test src/SharpProof.Package.IntegrationTests/SharpProof.Package.IntegrationTests.csproj --filter FullyQualifiedName~BuildTaskTests
```

## Stage outputs

Lowering fixtures record typed program structure, mode, types, variables, blocks, instructions, terminators, source evidence, and abstentions. The current worker uses Total IR; fixtures can deliberately exercise narrower or unsupported lowering cases.

Lowering source locations use token anchors, for example `source=example.cs:tokens["x","+","1"]#2`: the second occurrence of that exact token sequence in the fixture. Anchors follow the code when whitespace, comments, or unrelated declarations move it. Token spelling, document identity, and exact token boundaries remain checked; identical expressions at different locations have distinct occurrence numbers. Inserting another identical sequence before an anchor deliberately changes its occurrence number and requires reviewing the mapping. Whitespace inside a literal remains significant. This uses Roslyn's [separation of syntax tokens and trivia](https://learn.microsoft.com/en-us/dotnet/csharp/roslyn-sdk/get-started/syntax-analysis), without storing absolute character offsets in snapshots.

Every lowering case also runs after adding a heading and normalizing its indentation and line breaks. It must match the same expectation with updates disabled during normal verification. Focused anchor tests cover repeated expressions, incorrect or widened mappings, literal content, and invalid boundaries/documents.

Operation descriptions such as `SimpleAssignment@96` encode a starting offset too. Their snapshots keep the operation kind and anchor its starting token instead; descriptions without a source offset remain literal.

Worker fixtures record request binding, run/claim outcomes, reasons, cache behavior, and launcher boundaries. A `golden-scenario` directive selects a test driver where needed. Replay fixtures can construct explicit IR to exercise a boundary independently of source lowering.

Build-task fixtures (`build-task`) record the MSBuild verifier task's observable protocol for a scripted scenario, such as cancellation readiness; [BuildTaskTests.cs](../../src/SharpProof.Package.IntegrationTests/BuildTaskTests.cs) loads them by name.

Analyzer fixtures record code, effective severity, mapped location, and message. Formatters omit timings, absolute temporary paths, and arbitrary solver model choices. Assertions should preserve meaningful evidence rather than incidental output.

The `vc` fixtures preserve historical verification regressions through the current compiler artifact and worker pipeline. They record outcome, reason, vacuity, proof core, and assumptions. A leading `// vc-depth-limit: 1` or `// vc-depth-limit: 3` selects the corresponding expression-depth boundary; the test checks the required Unknown reason as well as the snapshot. See [GoldenVcRegressionTests.cs](../../src/SharpProof.Worker.Tests/GoldenVcRegressionTests.cs).

## Updating expectations

Only an intentional reviewed behavior change justifies a refresh. Do not change a frozen expectation merely because a new implementation fails it.

Set `SHARPPROOF_UPDATE_GOLDEN=1` and `SHARPPROOF_GOLDEN_SOURCE_ROOT` to the absolute path of your checkout in the test environment. Run only the fixture you want to update. For example, in a POSIX shell from the repository root, run

```sh
SHARPPROOF_UPDATE_GOLDEN=1 SHARPPROOF_GOLDEN_SOURCE_ROOT="$PWD" dotnet test src/SharpProof.Frontend.Tests --filter FullyQualifiedName~GoldenLoweringTests
```

Review the expectation diff and rerun the test without these variables.
