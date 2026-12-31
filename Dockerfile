# syntax=docker/dockerfile:1

FROM mcr.microsoft.com/dotnet/sdk:8.0.428-bookworm-slim AS dotnet8
FROM mcr.microsoft.com/dotnet/sdk:9.0.321-bookworm-slim AS dotnet9
FROM mcr.microsoft.com/dotnet/sdk:10.0.405-noble AS base

RUN apt-get update \
    && apt-get install -y --no-install-recommends brotli ca-certificates curl git jq python3 unzip \
    && rm -rf /var/lib/apt/lists/*

COPY src/SharpProof.Host/toolchain.json /tmp/toolchain.json
COPY eng/z3-package/fetch.sh eng/z3-package/package.json /tmp/z3/
COPY tests/Shared/container-contract.json /etc/sharpproof/container-contract.json

SHELL ["/bin/bash", "-euo", "pipefail", "-c"]

RUN pwsh_url="$(jq -r .powershell.archiveUrl /tmp/toolchain.json)" \
    && pwsh_sha="$(jq -r .powershell.archiveSha256 /tmp/toolchain.json)" \
    && curl -fsSL --retry 3 "$pwsh_url" -o /tmp/pwsh.tar.gz \
    && echo "${pwsh_sha}  /tmp/pwsh.tar.gz" | sha256sum -c - \
    && mkdir -p /opt/microsoft/powershell/7 \
    && tar -xzf /tmp/pwsh.tar.gz -C /opt/microsoft/powershell/7 \
    && chmod +x /opt/microsoft/powershell/7/pwsh \
    && ln -s /opt/microsoft/powershell/7/pwsh /usr/local/bin/pwsh \
    && bash /tmp/z3/fetch.sh /opt/sharpproof/native Microsoft.Z3.dll 'linux-x64/*' \
    && chmod 644 /etc/sharpproof/container-contract.json \
    && rm -rf /tmp/pwsh.tar.gz /tmp/z3 /tmp/toolchain.json \
    && useradd -m -u 1001 -s /bin/bash sharpproof \
    && mkdir -p /workspace /home/sharpproof/.nuget/packages \
    && chown -R sharpproof:sharpproof /workspace /home/sharpproof \
    && git config --system --add safe.directory '*'

# CI image: SDK 10 builds every target; the .NET 8/9 shared runtimes and
# reference packs are copied in because test hosts and tests reading
# installed packs require them, but the .NET 8/9 SDKs themselves are not
# needed (~35% smaller image to cache, restore, and load per lane). The
# .NET 9 Roslyn compiler directory is kept because the worker contract
# tests drive the minimum SDK's csc.dll (see toolchain.json
# dotnet.minimumSdkVersion, which this copy must track).
FROM base AS ci
COPY --from=dotnet8 /usr/share/dotnet/shared /usr/share/dotnet/shared
COPY --from=dotnet8 /usr/share/dotnet/packs /usr/share/dotnet/packs
COPY --from=dotnet9 /usr/share/dotnet/shared /usr/share/dotnet/shared
COPY --from=dotnet9 /usr/share/dotnet/packs /usr/share/dotnet/packs
COPY --from=dotnet9 /usr/share/dotnet/sdk/9.0.321/Roslyn/bincore /usr/share/dotnet/sdk/9.0.321/Roslyn/bincore

USER sharpproof

ENV HOME=/home/sharpproof \
    SHARPPROOF_CONTAINER=1 \
    SHARPPROOF_REPO_ROOT=/workspace \
    SHARPPROOF_NATIVE_ROOT=/opt/sharpproof/native \
    DOTNET_ROOT=/usr/share/dotnet \
    DOTNET_CLI_TELEMETRY_OPTOUT=1 \
    DOTNET_NOLOGO=1

WORKDIR /workspace

# Full image (default target): also used locally, where per-project
# global.json pins may resolve the .NET 8/9 SDKs through the muxer.
FROM base AS full
COPY --from=dotnet8 /usr/share/dotnet/sdk /usr/share/dotnet/sdk
COPY --from=dotnet8 /usr/share/dotnet/shared /usr/share/dotnet/shared
COPY --from=dotnet8 /usr/share/dotnet/packs /usr/share/dotnet/packs
COPY --from=dotnet8 /usr/share/dotnet/templates /usr/share/dotnet/templates

COPY --from=dotnet9 /usr/share/dotnet/sdk /usr/share/dotnet/sdk
COPY --from=dotnet9 /usr/share/dotnet/shared /usr/share/dotnet/shared
COPY --from=dotnet9 /usr/share/dotnet/packs /usr/share/dotnet/packs
COPY --from=dotnet9 /usr/share/dotnet/templates /usr/share/dotnet/templates

USER sharpproof

# Cap each .NET process heap at 1 GiB for memory-capped lane containers
# (1.5-3 GiB). Paired lane measurements: ~6% lower peak anon memory for
# test runs and no wall-time regression for builds, with shared
# compilation on or off. CI overrides this to 0 (= no hard limit, verified
# identical to unset) because its long-lived shared-compilation server
# exceeds 1 GiB live heap on solution builds and measured higher peak
# RSS with the cap.
ENV HOME=/home/sharpproof \
    SHARPPROOF_CONTAINER=1 \
    SHARPPROOF_REPO_ROOT=/workspace \
    SHARPPROOF_NATIVE_ROOT=/opt/sharpproof/native \
    DOTNET_ROOT=/usr/share/dotnet \
    DOTNET_GCHeapHardLimit=1073741824 \
    DOTNET_CLI_TELEMETRY_OPTOUT=1 \
    DOTNET_NOLOGO=1

WORKDIR /workspace
