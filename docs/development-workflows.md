# Build and test SharpProof

Open [SharpProof.slnx](../SharpProof.slnx) in Visual Studio with .NET 10 support. Choose **Build > Build Solution** (Ctrl+Shift+B). The default Debug configuration works without any setup scripts. The first build needs access to NuGet.org to restore missing packages.

For a command-line build, use the .NET 10 SDK from the repository root.

```sh
dotnet build SharpProof.slnx
dotnet test src/SharpProof.Attributes.Tests
```

To run one fixture, use the standard test filter.

```sh
dotnet test src/SharpProof.Frontend.Tests --filter FullyQualifiedName~ContractApiPolicyBoundaryTests
```

For the whole solution, use `dotnet test SharpProof.slnx`. NUnit runs tests sequentially within each project. To run one project at a time as well, use `dotnet test SharpProof.slnx -m:1`.

Some suites need additional inputs.

- Install the .NET 8 runtime for test projects targeting `net8.0`.
- The solver and worker suites require a compatible native Z3 library and host configuration. The API inventory tests use the .NET 9.0.18 reference pack.
- Package consumer tests need a matching set of SharpProof packages and symbols. Set `SHARPPROOF_PACKAGE_SOURCE` to their directory. The source build does not produce a release feed.

This branch has no automated CI or release jobs.
