# Cross-platform developer shortcuts for SharpProof.
# All .NET, PowerShell, packaging, and acceptance commands run inside the canonical Linux amd64 container.

TOOLING := docker compose run --rm tooling
CONFIG  ?= Debug
TARGET  ?= SharpProof.Tool.Tests
FILTER  ?=

.PHONY: help doctor build test test-changed quick coverage coverage-changed \
        format format-check lint scan-image docs layout pack pack-tool samples pr ci

help: ## Show available targets
	@echo "SharpProof developer Makefile (runs in canonical Linux amd64 container)"
	@echo "  make help              Show this help"
	@echo "  make doctor            Verify container SDK and toolchain"
	@echo "  make build             Build SharpProof.slnx (CONFIG=Debug|Release)"
	@echo "  make test              Run targeted tests (TARGET=SharpProof.Tool.Tests FILTER=...)"
	@echo "  make test-changed      Run tests impacted by current Git changes"
	@echo "  make quick             Fast Debug changed-test feedback"
	@echo "  make coverage-changed  Check 100% line coverage on changed src/ lines"
	@echo "  make coverage          Run full Release coverage report"
	@echo "  make format            Apply C# and script formatting"
	@echo "  make format-check      Verify C# and script formatting"
	@echo "  make lint              Run all repository lint, spelling, and link checks"
	@echo "  make scan-image        Scan the canonical tooling image with Grype"
	@echo "  make docs              Check local Markdown links and anchors"
	@echo "  make layout            Validate repository layout"
	@echo "  make pack              Pack product NuGet packages (Release, clean commit)"
	@echo "  make pack-tool         Pack developer tool/codefix/template packages (Release)"
	@echo "  make samples           Validate package-backed consumer samples (Release)"
	@echo "  make pr                Run Release PR qualification gates"
	@echo "  make ci                Run all 12 CI lanes in parallel and merge coverage"

doctor:
	$(TOOLING) doctor

build:
	$(TOOLING) build -Configuration $(CONFIG)

test:
	$(TOOLING) test -Configuration $(CONFIG) -Target $(TARGET) $(if $(FILTER),-TestFilter $(FILTER),)

test-changed:
	$(TOOLING) test-changed -Configuration $(CONFIG) -Fast

quick:
	$(TOOLING) quick

coverage-changed:
	$(TOOLING) coverage-changed

coverage:
	$(TOOLING) coverage -Configuration Release

format:
	$(TOOLING) dev -lc 'pwsh -NoLogo -NoProfile -File eng/scripts/Format-CSharp.ps1 && pwsh -NoLogo -NoProfile -File eng/scripts/Format-Scripts.ps1'

format-check:
	$(TOOLING) format-check

lint:
	$(TOOLING) lint

scan-image:
	$(TOOLING) scan-image

ci:
	./ci.sh ci

docs:
	$(TOOLING) docs

layout:
	$(TOOLING) layout

pack:
	$(TOOLING) pack -Configuration Release

pack-tool:
	$(TOOLING) pack-tool -Configuration Release

samples:
	$(TOOLING) samples -Configuration Release

pr:
	$(TOOLING) pr
