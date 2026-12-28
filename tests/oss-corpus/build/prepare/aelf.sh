# shellcheck shell=bash
# Sourced by build-project.sh in the build copy (/work/src), before restore and build, when the
# repository's sources.json entry sets prepare to "aelf". It is sourced so that the PATH change applies
# to the commands that follow.
#
# aelf's contract projects generate code with protoc and with contract_csharp_plugin, which the
# repository's own scripts download from GitHub without a checksum. This script fetches the same
# releases those scripts name, verifies each archive against a pinned SHA-256 before it unpacks
# anything, and puts them where the scripts expect them. The downloads run inside the container.

aelf_protobuf_version=3.19.4
aelf_protobuf_sha256=058d29255a08f8661c8096c92961f3676218704cbd516d3916ec468e139cbd87
aelf_plugin_version=v1.0.3
aelf_plugin_sha256=99dafbd01a9ed3ff9fb24f05a829ed322834b48b1b35354ab21ad2978ca1ff13
aelf_tools=/opt/oss-corpus/aelf

# The generator scripts download and unpack with curl and unzip, so both are needed here.
if ! command -v unzip > /dev/null 2>&1; then
  apt-get update -qq > /dev/null
  apt-get install -y -qq unzip > /dev/null
fi

aelf_fetch() {
  local url=$1 destination=$2 sha256=$3
  curl -fsSL -o "${destination}" "${url}"
  echo "${sha256}  ${destination}" | sha256sum -c --quiet
}

mkdir -p "${aelf_tools}"
aelf_fetch "https://github.com/google/protobuf/releases/download/v${aelf_protobuf_version}/protoc-${aelf_protobuf_version}-linux-x86_64.zip" \
  "${aelf_tools}/protoc.zip" "${aelf_protobuf_sha256}"
rm -rf "${aelf_tools}/protoc"
unzip -q "${aelf_tools}/protoc.zip" -d "${aelf_tools}/protoc"
chmod +x "${aelf_tools}/protoc/bin/protoc"
# protoc finds its well-known types in ../include relative to its own binary, so keep the archive layout.
export PATH="${aelf_tools}/protoc/bin:${PATH}"

# download_binary.sh skips its download when the plugin is already in place, so the plugin is pinned here.
aelf_fetch "https://github.com/AElfProject/contract-plugin/releases/download/${aelf_plugin_version}/contract_csharp_plugin-${aelf_plugin_version}-linux.zip" \
  "${aelf_tools}/plugin.zip" "${aelf_plugin_sha256}"
unzip -o -q "${aelf_tools}/plugin.zip" -d scripts
chmod +x scripts/contract_csharp_plugin

unset aelf_protobuf_version aelf_protobuf_sha256 aelf_plugin_version aelf_plugin_sha256
unset -f aelf_fetch
