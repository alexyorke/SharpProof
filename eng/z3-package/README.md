# Z3 for SharpProof

Z3 comes in two files, both built from the versions and checksums in `package.json`:

- `feed/SharpProof.Z3.<version>.nupkg` holds only the managed assembly. It is committed, so restoring needs no
  extra step. It is not published to nuget.org.
- `z3-libraries-<version>.zip` holds the native libraries for all 11 platforms. It is on this repository's
  `z3-libraries-<version>` GitHub release. `fetch.sh` downloads it for the CI image and the release packages.

## Upgrading Z3

1. Change the version, addresses and checksums under `sources` in `package.json`, and the `libraries` address.
2. Run the "Z3 package" workflow on that branch. It builds, packs and tries both files.
3. Put `z3-libraries-<version>.zip` from the run on a new `z3-libraries-<version>` pre-release, and its
   checksum in `package.json`.
4. Replace the package in `feed/` with the one from the run.
5. Update the version in `Directory.Packages.props`, `ci.yml` and `SharpProof.Verifier.nuspec`, and the sizes and
   checksums in `toolchain.json` and `tests/Shared/container-contract.json`. The archive's README lists them.
6. Run `dotnet restore SharpProof.slnx --force-evaluate` to update the lock files, then run the tests.
