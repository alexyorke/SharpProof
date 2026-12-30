#!/usr/bin/env bash
# Proves one contract and refutes its broken twin with the packed packages on
# this machine's own SDK, so each platform loads its own native Z3 library.
# Usage: smoke.sh <package folder>
set -euo pipefail

python="$(command -v python3 || command -v python)"
packages=("$1"/SharpProof.Verifier.*.nupkg)
[[ ${#packages[@]} -eq 1 && -f "${packages[0]}" ]] || { echo "Expected one SharpProof.Verifier package in $1."; exit 1; }
version="$(basename "${packages[0]}" .nupkg)"
version="${version#SharpProof.Verifier.}"
feed="$(cd "$1" && pwd)"

# Outside the checkout, so its global.json does not select the SDK.
consumer="$(mktemp -d)"
trap 'rm -rf "$consumer"' EXIT
if command -v cygpath > /dev/null; then feed="$(cygpath -m "$feed")"; fi
cd "$consumer"
cat > NuGet.config << CONFIG
<configuration>
  <packageSources>
    <clear />
    <add key="packed" value="$feed" />
    <add key="nuget.org" value="https://api.nuget.org/v3/index.json" />
  </packageSources>
  <packageSourceMapping>
    <packageSource key="packed"><package pattern="SharpProof*" /></packageSource>
    <packageSource key="nuget.org"><package pattern="*" /></packageSource>
  </packageSourceMapping>
</configuration>
CONFIG
cat > Smoke.csproj << PROJECT
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>
  <ItemGroup><PackageReference Include="SharpProof" Version="$version" /></ItemGroup>
</Project>
PROJECT

# check <amount the contract promises> <expected outcome> <whether the build must pass>
check() {
  local built=true
  rm -f obj/Release/net10.0/SharpProof/result.json
  cat > Counter.cs << SOURCE
using SharpProof.Attributes;

public static class Counter
{
    public static int Next(int value)
    {
        Contract.Requires(value >= 0 && value < int.MaxValue);
        Contract.Ensures(Contract.Result<int>() == Contract.Old(value) + $1);
        return checked(value + 1);
    }
}
SOURCE
  dotnet build -c Release -nologo || built=false
  "$python" - "$2" << 'CHECK'
import json
import sys

result = json.load(open("obj/Release/net10.0/SharpProof/result.json", encoding="utf-8-sig"))
outcomes = [claim["outcome"] for claim in result["claimResults"]]
if result["runStatus"] != "Complete" or outcomes != [sys.argv[1]]:
    sys.exit(f"Expected one {sys.argv[1]} claim from a Complete run; got {outcomes} from {result['runStatus']}.")
CHECK
  [[ "$built" = "$3" ]] || { echo "Build passed: $built; expected $3 for a $2 contract."; exit 1; }
}

check 1 Proven true
check 2 Refuted false
echo "SharpProof $version proved one contract and refuted its broken twin."
