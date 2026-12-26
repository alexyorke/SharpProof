FROM node:26-bookworm-slim@sha256:5df79989ed685e09f0a98019db4cebfb22fb9df1a53c0161664a011f7ff6b0f1 AS node
FROM rhysd/actionlint:1.7.12@sha256:b1934ee5f1c509618f2508e6eb47ee0d3520686341fec936f3b79331f9315667 AS actionlint
FROM ghcr.io/zizmorcore/zizmor:1.33.1@sha256:ecd3ffe6158de1322e05a044ed43749bee12b1dccb7e1a7859bc6ac4b2a1c516 AS zizmor
FROM lycheeverse/lychee:0.24.2@sha256:e2d19e57cf6ab037026f20b8e449a1f30d9d7f81eef4194763aab2eab20bd28d AS lychee
FROM canonical_tooling AS lint-tools
USER root
COPY --from=node /usr/local/bin/node /payload/usr/local/bin/node
COPY --from=node /usr/local/lib/node_modules/npm /payload/usr/local/lib/node_modules/npm
COPY --from=actionlint /usr/local/bin/actionlint /payload/usr/local/bin/actionlint
COPY --from=zizmor /usr/bin/zizmor /payload/usr/local/bin/zizmor
COPY --from=lychee /usr/local/bin/lychee /payload/usr/local/bin/lychee
COPY eng/lint/package*.json /payload/opt/sharpproof/lint/
# Every download is pinned: npm by its lockfile, ApiCompat by this checksum.
ADD --checksum=sha256:f14e10285c48c1b3a84eb5d5ecac18cad02b9d7ad1b0a8ebd575821af96df757 https://api.nuget.org/v3-flatcontainer/microsoft.dotnet.apicompat.tool/10.0.405/microsoft.dotnet.apicompat.tool.10.0.405.nupkg /tmp/lint-tools/
RUN export HOME=/tmp/lint-home DOTNET_CLI_HOME=/tmp/lint-dotnet NUGET_PACKAGES=/tmp/lint-nuget \
    && /payload/usr/local/bin/node /payload/usr/local/lib/node_modules/npm/bin/npm-cli.js ci --prefix /payload/opt/sharpproof/lint --ignore-scripts --no-audit --no-fund \
    && printf '<configuration><packageSources><clear /><add key="pinned" value="/tmp/lint-tools" /></packageSources></configuration>' > /tmp/lint-tools/nuget.config \
    && dotnet tool install Microsoft.DotNet.ApiCompat.Tool --version 10.0.405 --tool-path /payload/opt/sharpproof/tools --configfile /tmp/lint-tools/nuget.config \
    && tar -C /payload -cf /lint-payload.tar . \
    && rm -rf /payload /tmp/lint-tools /tmp/lint-home /tmp/lint-dotnet /tmp/lint-nuget

FROM scratch AS lint-payload
COPY --from=lint-tools /lint-payload.tar /payload/lint-payload.tar

FROM canonical_tooling AS lint
USER root
RUN --mount=type=bind,from=lint-payload,source=/payload,target=/mnt/lint-payload \
    tar -C / -xf /mnt/lint-payload/lint-payload.tar
ENV PATH="/opt/sharpproof/lint/node_modules/.bin:/opt/sharpproof/tools:${PATH}"
USER sharpproof
