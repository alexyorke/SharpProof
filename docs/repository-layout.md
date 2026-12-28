# Repository layout

[SharpProof.slnx](../SharpProof.slnx) groups the SDK projects by source directory.

- `src/` contains the product, its NUnit tests, consumer MSBuild files and templates. The examples under `src/samples/` consume packages separately.
- `tests/` contains the corpus, fuzzers, smoke projects and test assets.
- `eng/testing/` contains shared test sources linked by individual projects. The signing key and host manifest support product identity checks.
- `Directory.Packages.props` lists NuGet versions. Each project declares its own references.
- The SDK writes build outputs to each project's `bin/` and intermediates to `obj/`.

See [build and test instructions](development-workflows.md).
