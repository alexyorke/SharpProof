#!/usr/bin/env bash
set -euo pipefail
output=$(realpath "$1")
evidence=/workspace/SharpProof/artifacts/hm-inference
fixture=$(mktemp -d /tmp/hm-storage-flow.XXXXXX)
cp global.json "$fixture/global.json"
package_reference=""
if [ "$#" -eq 3 ]; then
  package_reference="<ItemGroup><PackageReference Include=\"SharpProof.HmInference\" Version=\"$3\" PrivateAssets=\"all\" /></ItemGroup>"
fi
cat > "$fixture/Flow.cs" << 'EOF'
using System.Diagnostics.CodeAnalysis;
public sealed class FlowCell<T> { public T Value; public FlowCell(T value) { Value=value; } }
public static partial class Flow {
    [return:MaybeNull] public static T Maybe<T>(T value)=>default;
    public static T Pass<T>(T value)=>value;
    public static int Wrapped(FlowCell<int> cell,int fill) { ref var alias=ref cell.Value; alias=Pass(Maybe(fill)); return cell.Value; }
    public static int Overwritten(FlowCell<int> cell,int fill) { var copy=Maybe(fill); copy=fill; ref var alias=ref cell.Value; alias=Pass(copy); return cell.Value; }
}
EOF
cat > "$fixture/.editorconfig" << 'EOF'
root=true
[*.cs]
dotnet_diagnostic.HM0001.severity=warning
EOF
for language in 8 9 12 13; do
  if [ "$language" -ge 12 ]; then
    cat > "$fixture/Captures.cs" << 'EOF'
using System.Diagnostics.CodeAnalysis;
public static partial class Flow {
    public static int CapturedBare(FlowCell<int> cell,int fill) { var copy=Maybe(fill); var callback=()=>copy; copy=fill; ref var alias=ref cell.Value; alias=Pass(callback()); return cell.Value; }
    public static string CapturedAllowNull(FlowCell<string> cell,[AllowNull]string fill) { var copy=Maybe(fill); var callback=()=>copy; copy=fill; ref var alias=ref cell.Value; alias=Pass(callback()); return cell.Value; }
}
EOF
  fi
  cat > "$fixture/Flow.csproj" << EOF
<Project Sdk="Microsoft.NET.Sdk">
<PropertyGroup><TargetFramework>net8.0</TargetFramework><LangVersion>$language</LangVersion><Nullable>enable</Nullable><NuGetAudit>false</NuGetAudit><EnableNETAnalyzers>false</EnableNETAnalyzers></PropertyGroup>
$package_reference
</Project>
EOF
  if [ "$#" -eq 3 ]; then
    NUGET_PACKAGES="$fixture/packages-$language" dotnet restore "$fixture/Flow.csproj" --source "$2" > "$fixture/restore.log" 2>&1 || {
      tail -35 "$fixture/restore.log"
      exit 1
    }
    NUGET_PACKAGES="$fixture/packages-$language" dotnet build "$fixture/Flow.csproj" --no-restore --no-incremental > "$fixture/build.log" 2>&1 || {
      tail -35 "$fixture/build.log"
      exit 1
    }
    log="$fixture/build.log"
    destination="$evidence/package-storage-flow-$language.txt"
  else
    dotnet build "$fixture/Flow.csproj" --no-incremental > "$fixture/build.log" 2>&1 || {
      tail -35 "$fixture/build.log"
      exit 1
    }
    dotnet "$output" --project "$fixture/Flow.csproj" --no-restore > "$fixture/cli.log" 2>&1 || {
      tail -35 "$fixture/cli.log"
      exit 1
    }
    log="$fixture/cli.log"
    destination="$evidence/cli-storage-flow-$language.txt"
  fi
  cp "$log" "$destination"
  if grep -Fq 'AD0001' "$log"; then
    tail -35 "$log"
    exit 1
  fi
  expected='T1? Wrapped<T1>(global::FlowCell<T1?> cell, T1 fill)'
  if [ "$language" -eq 8 ]; then expected='T1 Wrapped<T1>(global::FlowCell<T1> cell, T1 fill) where T1 : struct'; fi
  if ! grep -Fq "$expected" "$log"; then
    printf 'Missing storage signature: %s\n' "$expected"
    tail -35 "$log"
    exit 1
  fi
  expected='T1 Overwritten<T1>(global::FlowCell<T1> cell, T1 fill)'
  if ! grep -Fq "$expected" "$log"; then
    printf 'Missing storage signature: %s\n' "$expected"
    tail -35 "$log"
    exit 1
  fi
  if [ "$language" -ge 12 ]; then
    for expected in \
      'T1 CapturedBare<T1>(global::FlowCell<T1> cell, T1 fill)' \
      'T1? CapturedAllowNull<T1>(global::FlowCell<T1?> cell, [AllowNull] T1 fill)'; do
      if ! grep -Fq "$expected" "$log"; then
        printf 'Missing capture signature: %s\n' "$expected"
        tail -35 "$log"
        exit 1
      fi
    done
  fi
done
if [ "$#" -eq 1 ]; then printf '%s\n' 'PASS CliIndirectStorageFlowCSharp8And9And12And13'; fi
