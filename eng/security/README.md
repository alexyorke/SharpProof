# Repository security controls

## GitHub settings

The settings below were checked in GitHub Settings on 2026-11-13. They are
repository administration state, not controls installed by cloning this source.

The public repository is `alexyorke/SharpProof`; its default branch is `master`.
Private vulnerability reporting, secret scanning, secret push protection and Dependabot
security updates are enabled. No code scanner runs on C# or Python: CodeQL was removed
from the workflows, and its default setup is disabled. The `repository` lane's zizmor
check still scans the workflow files.

The default-branch ruleset requires PRs, resolved review threads and up-to-date required
checks. It must not require code scanning results, which no workflow uploads. Force pushes
and branch deletion are blocked; there are no bypass actors.
The current solo-maintainer policy requires zero independent approvals because the
only collaborator and code owner is `alexyorke`. Add a second trusted maintainer
before requiring one approval, code-owner review, and approval of the last push.

All `v*` release tags and `evidence/v*` tags are immutable. A separate creation rule
allows only `alexyorke` to create release tags. The creation exception does not bypass
the separate no-update/no-deletion ruleset.
Release immutability also protects assets once a release is published. Upload
all assets to a draft before publishing it.

Actions default to read-only tokens, require full action commit SHAs, and permit
only the used checkout, cache/restore, cache/save, upload-artifact, download-artifact,
setup-dotnet, dependency-review-action and attest-build-provenance Actions (including
its exact SHA-pinned `actions/attest` dependency), plus
`NuGet/login`. Actions cannot create or approve PRs.
All external contributors require workflow approval. Keep checkout credentials
disabled in build/test jobs. Dependabot does not automatically dismiss development
dependency alerts. Copilot automated tasks are restricted to updating their triggering
resource where GitHub supports that restriction; workflow approvals remain required.

The `nuget.org` environment retains its explicit release-tag allowlist and requires
`alexyorke` to approve publication. Admin bypass is disabled. Self-approval remains
possible for solo-maintainer releases: this is a deliberate publication decision,
not an independent review. Do not enable prevent-self-review without adding a
second reviewer. Public releases use NuGet OIDC.

## Release

[release.yml](../../.github/workflows/release.yml) runs on `v*` tag pushes and manual
dry runs. Publication requires canonical `master` ancestry and successful latest
`push` run of `ci.yml` for the exact release SHA. The gate
checks workflow IDs, paths and repository identities, and runs again after approval.
The package job has only contents-read permission. It builds and tests packages,
stages an OCI image archive, and embeds that archive's manifest digest in templates.
It generates Syft/SPDX SBOMs and scans the exact image archive and package feed.
Both native smoke jobs must pass before the `nuget.org` approval gate releases
registry-write, attestation and NuGet OIDC permissions. Publication copies the
archive with `--preserve-digests`, attests the image, packages, symbols and SBOM
files, then publishes NuGet packages and an immutable GitHub release.
Manual dispatch, including dispatch against a tag, never publishes.

Tooling cache tags select candidates only. Before pulling/executing one, `ci.sh`
requires GitHub provenance from the canonical `ci.yml` workflow on `refs/heads/master`
and a hosted runner. It uses the verified OCI digest for the pull. GitHub CLI 2.102+
is required for correct identity matching; missing/old CLI, missing attestations,
or verification failures cause a source build. The master image job builds and
attests a fresh image in parallel with the tests. Lanes can reuse a previously
attested digest for the same inputs. Publication and attestation must both
succeed for the master run to pass.

## Toolchain servicing

Dependabot proposes weekly Docker image servicing updates alongside existing NuGet
and action updates. Keep SDK/runtime/PowerShell minor-version compatibility changes
intentional. An image digest change alone is insufficient: synchronize the matching
image reference/digest in `eng/container/toolchain.json`, SDK version in `global.json`,
and any concrete SDK/runtime/reference-pack COPY paths in the Dockerfile. Preserve
the minimum-host fixtures unless an intentional compatibility migration changes them.

For each refresh, build the canonical image and run its contract checks, release
security regressions, repository security profile, and ordinary PR/package consumer
gates. Inspect the image vulnerability artifact before merging. Never disable the
contract checks or vulnerability gate to accept a refresh.

The `repository` job in `ci.yml` scans the actual assembled Linux amd64 tooling image
root filesystem in place (`tooling scan-image`, running `syft` with the `image` cataloger
preset and `grype` as non-root `sharpproof` with zero Docker socket mount) on master pushes,
weekly schedules, manual dispatch, and pull requests that change `eng/container`, the lint
packages, the scan script, `.grype.yaml` or `scan-tools.json`. The scanners are not part of the
image: each scan downloads the releases pinned in [scan-tools.json](scan-tools.json) and checks
their SHA-256. They are the official binaries, which in 1.58.0 and 0.124.0 include
GO-2026-7051, a denial of service in hostname parsing in `golang.org/x/net`; move the pins
when upstream releases builds with 0.64.0 or later. Fixed high/critical findings fail the job;
the JSON report is retained for 14 days with the lane's evidence. Findings without a
published fix are retained in release scan reports for triage; the toolchain scan uses
Grype's `--only-fixed` filter. Release SBOM/scanner/OCI-copy tools are digest-pinned in
[release-tools.json](release-tools.json). Pin the OCI-copy image by the digest of an
`-immutable` tag (now `v1.25.1-immutable`): quay.io deletes the manifests its rolling
tags leave behind. Review those tool versions during image servicing; add reviewed,
expiring exceptions only with a documented rationale and remediation owner.

The serviced minimum-host fixture uses SDK 9.0.321 in the same 9.0.3xx/Roslyn 4.14 feature band; consumer version eligibility remains 9.0.300. .NET 8 fixtures use the final 8.0.34 servicing packs/runtime. The explicitly pinned PowerShell 7.5 archive is installed on the Ubuntu SDK base, and the unused SDK-bundled PowerShell tool store is removed. The only scanner exception is GO-2026-6604 for the exact Linux shfmt binary (the upstream advisory affects Windows junction handling only). Review it when servicing shfmt.

MCR's PowerShell 7.5 aliases were verified to contain 7.5.0 despite newer upstream releases. The PowerShell stage therefore replaces that directory with the official 7.5.12 archive, pinned by SHA-256 in both the Dockerfile and catalog. Build-time and runtime contract checks require the exact serviced version. Update the archive URL/hash/version together during servicing.
