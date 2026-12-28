# SharpProof

- Build the solution with the .NET 10 SDK using `dotnet build SharpProof.slnx`.
- Run the relevant NUnit project with `dotnet test src/SharpProof.Attributes.Tests` or the corresponding project path. See [development workflows](docs/development-workflows.md) for prerequisites.
- Keep shipping code and its tests in `src/`. The corpus, fuzz tools and test assets live under `tests/`. Shared test sources live in `eng/testing/`.
- Declare dependencies in the projects that use them. Keep NuGet versions in `Directory.Packages.props`.
- Preserve unrelated changes and avoid simultaneous builds in the same checkout.
