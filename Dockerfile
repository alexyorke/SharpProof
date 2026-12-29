# syntax=docker/dockerfile:1

FROM mcr.microsoft.com/dotnet/sdk:8.0.428-bookworm-slim AS dotnet8
FROM mcr.microsoft.com/dotnet/sdk:9.0.321-bookworm-slim AS dotnet9
FROM mcr.microsoft.com/dotnet/sdk:10.0.405-noble

RUN apt-get update \
    && apt-get install -y --no-install-recommends brotli ca-certificates curl git jq python3 unzip \
    && rm -rf /var/lib/apt/lists/*

COPY --from=dotnet8 /usr/share/dotnet/sdk /usr/share/dotnet/sdk
COPY --from=dotnet8 /usr/share/dotnet/shared /usr/share/dotnet/shared
COPY --from=dotnet8 /usr/share/dotnet/packs /usr/share/dotnet/packs
COPY --from=dotnet8 /usr/share/dotnet/templates /usr/share/dotnet/templates

COPY --from=dotnet9 /usr/share/dotnet/sdk /usr/share/dotnet/sdk
COPY --from=dotnet9 /usr/share/dotnet/shared /usr/share/dotnet/shared
COPY --from=dotnet9 /usr/share/dotnet/packs /usr/share/dotnet/packs
COPY --from=dotnet9 /usr/share/dotnet/templates /usr/share/dotnet/templates

COPY src/SharpProof.Host/toolchain.json /tmp/toolchain.json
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
    && z3_url="$(jq -r .z3.linuxX64Wheel.archiveUrl /tmp/toolchain.json)" \
    && z3_whl_sha="$(jq -r .z3.linuxX64Wheel.archiveSha256 /tmp/toolchain.json)" \
    && z3_lib_sha="$(jq -r .z3.librarySha256 /tmp/toolchain.json)" \
    && curl -fsSL --retry 3 "$z3_url" -o /tmp/z3.whl \
    && echo "${z3_whl_sha}  /tmp/z3.whl" | sha256sum -c - \
    && unzip -p /tmp/z3.whl z3/lib/libz3.so > /tmp/libz3.so \
    && echo "${z3_lib_sha}  /tmp/libz3.so" | sha256sum -c - \
    && install -Dm644 /tmp/libz3.so /opt/sharpproof/native/z3/4.12.2/linux-x64/libz3.so \
    && z3_zip_url="$(jq -r .z3.archiveUrl /tmp/toolchain.json)" \
    && z3_zip_sha="$(jq -r .z3.archiveSha256 /tmp/toolchain.json)" \
    && z3_managed_path="$(jq -r .z3.archiveManagedAssemblyPath /tmp/toolchain.json)" \
    && z3_managed_sha="$(jq -r .z3.managedAssemblySha256 /tmp/toolchain.json)" \
    && curl -fsSL --retry 3 "$z3_zip_url" -o /tmp/z3.zip \
    && echo "${z3_zip_sha}  /tmp/z3.zip" | sha256sum -c - \
    && unzip -p /tmp/z3.zip "$z3_managed_path" > /tmp/Microsoft.Z3.dll \
    && echo "${z3_managed_sha}  /tmp/Microsoft.Z3.dll" | sha256sum -c - \
    && install -Dm644 /tmp/Microsoft.Z3.dll /opt/sharpproof/native/z3/4.12.2/linux-x64/Microsoft.Z3.dll \
    && chmod 644 /etc/sharpproof/container-contract.json \
    && rm -f /tmp/pwsh.tar.gz /tmp/z3.whl /tmp/libz3.so /tmp/z3.zip /tmp/Microsoft.Z3.dll /tmp/toolchain.json \
    && useradd -m -u 1001 -s /bin/bash sharpproof \
    && mkdir -p /workspace /home/sharpproof/.nuget/packages \
    && chown -R sharpproof:sharpproof /workspace /home/sharpproof \
    && git config --system --add safe.directory '*'

USER sharpproof

ENV HOME=/home/sharpproof \
    SHARPPROOF_CONTAINER=1 \
    SHARPPROOF_REPO_ROOT=/workspace \
    SHARPPROOF_NATIVE_ROOT=/opt/sharpproof/native \
    DOTNET_ROOT=/usr/share/dotnet \
    DOTNET_CLI_TELEMETRY_OPTOUT=1 \
    DOTNET_NOLOGO=1

WORKDIR /workspace
