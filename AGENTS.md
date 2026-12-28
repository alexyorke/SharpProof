# SharpProof

- Build the solution with the .NET 10 SDK using `dotnet build SharpProof.slnx`.
- Run the relevant NUnit project with `dotnet test src/SharpProof.Attributes.Tests` or the corresponding project path.
- Keep shipping code and its tests in `src/`. The corpus, fuzz tools and test assets live under `tests/`. Shared test sources live in `tests/Shared/`.
- Declare dependencies in the projects that use them. Keep NuGet versions in `Directory.Packages.props`.
- Preserve unrelated changes and avoid simultaneous builds in the same checkout.
