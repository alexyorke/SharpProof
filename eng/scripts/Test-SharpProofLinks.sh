#!/bin/sh
set -eu

report_path="${1:-/reports/report.md}"
repository_root=$(pwd)
# lychee 0.24.2 does not retry HTTP 503 responses via max_retries.
# Retry the full audit only when every reported error is transient HTTP.
# Require matching summary/detail counts so unrecognized failures fail closed.
attempt=1
while :; do
  rm -f "$report_path"
  if lychee --config lychee.toml --root-dir "$repository_root" --no-progress \
    --format markdown --output "$report_path" .; then
    break
  else
    audit_exit=$?
  fi
  if [ "$audit_exit" -ne 2 ] || [ ! -s "$report_path" ] || [ "$attempt" -ge 3 ]; then
    exit "$audit_exit"
  fi
  if ! awk '
    /Errors[[:space:]]*\|/ { split($0, fields, "|"); errors = fields[3] + 0 }
    /\* \[/ { details++ }
    /^\* \[(408|429|5[0-9][0-9])\] / { transient++ }
    /(Timeouts|Unknown|Unsupported)[[:space:]]*\|/ {
      split($0, fields, "|"); other += fields[3] + 0
    }
    END { exit !(errors > 0 && errors == details && errors == transient && other == 0) }
  ' "$report_path"; then
    exit "$audit_exit"
  fi
  cp "$report_path" "$report_path.attempt-$attempt.md"
  delay=$((attempt * 5))
  echo "Transient HTTP link failures; retrying the audit in $delay seconds (attempt $((attempt + 1))/3)." >&2
  sleep "$delay"
  attempt=$((attempt + 1))
done
test -s "$report_path"
if grep -Eq 'Total[[:space:]]*\|[[:space:]]*0[[:space:]]*\|' "$report_path"; then
  echo 'No links were checked; refusing an empty successful audit.' >&2
  exit 1
fi

# A successful audit must also prove missing files and fragments are rejected.
fixture_root=$(mktemp -d)
printf '# Target\n' > "$fixture_root/target.md"
printf '<h1 id="target">Target</h1>\n' > "$fixture_root/target.html"
printf '[valid](target.md#target)\n' > "$fixture_root/valid.md"
lychee --config lychee.toml --offline --root-dir "$fixture_root" "$fixture_root/valid.md"
for target in absent.md target.md#absent target.html#absent; do
  printf '[broken](%s)\n' "$target" > "$fixture_root/broken.md"
  if lychee --config lychee.toml --offline --root-dir "$fixture_root" "$fixture_root/broken.md"; then
    echo "Broken link unexpectedly passed: $target" >&2
    exit 1
  fi
done

# The broad GitHub exclusion previously hid external file and directory links.
# Verify the remaps and the same-repository exception without a network request.
cat > "$fixture_root/github.md" << 'EOF'
[file](https://github.com/example/project/blob/0123456789012345678901234567890123456789/missing.cs#L1)
[directory](https://github.com/example/project/tree/0123456789012345678901234567890123456789/missing)
[local](https://github.com/alexyorke/SharpProof/blob/master/README.md)
EOF
mapped=$(lychee --config lychee.toml --dump "$fixture_root/github.md")
printf '%s\n' "$mapped" | grep -Fxq 'https://raw.githubusercontent.com/example/project/0123456789012345678901234567890123456789/missing.cs'
printf '%s\n' "$mapped" | grep -Fxq 'https://api.github.com/repos/example/project/contents/missing?ref=0123456789012345678901234567890123456789'
if printf '%s\n' "$mapped" | grep -q 'sharpproof-local\.invalid'; then
  echo 'Same-repository links must be checked locally, not fetched by lychee.' >&2
  exit 1
fi
