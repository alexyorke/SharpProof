# Package-backed samples

These eight projects consume packed NuGet artifacts rather than repository project references. For explanations and a progressive learning path with captured output, start with the [tutorials](../../docs/tutorials/README.md).

| Project | Demonstrates | Expected result |
| --- | --- | --- |
| `Effects` | Purity, allocation, exception, capability contracts | Build succeeds |
| `Preconditions` | Method/constructor preconditions and closed attributes | Build succeeds |
| `ContractFor` | Symbol-bound companion and consumer call | Build succeeds |
| `TrustedBoundary` | Reviewed complete external effect declaration | Build succeeds |
| `Library` | Branches, locals, multiple returns, entry values | Strict verification proves every selected claim |
| `Outcomes` | Proven, Refuted, Unknown | Result records contain each expected outcome |
| `Diagnostics` | SP0027, SP0045, SP0047 | Expected diagnostics appear without failing the build |
| `MalformedContract` | Late contract clause | Build fails with SP0024 |

Configure a NuGet feed containing the preview packages. Build an individual example from the repository root with `dotnet build src/samples/Effects`. See [getting started](../../docs/getting-started.md) for the consumer setup.
