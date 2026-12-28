#!/bin/sh
set -eu

report_path="${1:-/reports/report.md}"
repository_root=$(pwd)
# lychee 0.24.2 does not retry HTTP 503 responses via max_retries.
# Retry only transient HTTP responses (408/429/5xx) or connection failures,
# re-checking only the failed URLs with exponential backoff instead of
# re-fetching the entire repository's links and re-triggering CDN 503s.
# Require matching summary/detail counts so unrecognized failures fail closed.
extract_transient_urls() {
  awk '
    /Errors[[:space:]]*\|/ { split($0, fields, "|"); errors = fields[3] + 0 }
    /(Timeouts|Unknown)[[:space:]]*\|/ {
      split($0, fields, "|"); other += fields[3] + 0
    }
    /\* \[/ { details++ }
    /^\* \[(408|429|5[0-9][0-9])\] <[^>]+>/ ||
    /^\* \[ERROR\] <https?:\/\/[^>]+> (\(at [0-9]+:[0-9]+\) )?\| Connection failed\. Check network connectivity and firewall settings$/ {
      transient++
      url = $0
      sub(/^[^<]*</, "", url)
      sub(/>.*$/, "", url)
      urls[url] = 1
    }
    END {
      if (!(errors > 0 && errors == details && errors == transient && other == 0)) {
        exit 1
      }
      for (u in urls) {
        print u
      }
    }
  ' "$1"
}

rm -f "$report_path"
if lychee --config lychee.toml --root-dir "$repository_root" --no-progress \
  --format markdown --output "$report_path" .; then
  audit_exit=0
else
  audit_exit=$?
fi

if [ "$audit_exit" -ne 0 ]; then
  if [ "$audit_exit" -ne 2 ] || [ ! -s "$report_path" ]; then
    exit "$audit_exit"
  fi
  retry_root=$(mktemp -d)
  trap 'rm -rf "$retry_root"' EXIT
  retry_input="$retry_root/retry-urls.txt"
  retry_report="$retry_root/retry-report.md"
  if ! extract_transient_urls "$report_path" > "$retry_input" || [ ! -s "$retry_input" ]; then
    exit "$audit_exit"
  fi
  cp "$report_path" "$report_path.attempt-1.md"
  attempt=2
  delay=5
  while [ "$attempt" -le 4 ]; do
    echo "Transient HTTP link failures; retrying $(wc -l < "$retry_input") URL(s) in $delay seconds (attempt $attempt/4)." >&2
    sleep "$delay"
    rm -f "$retry_report"
    if lychee --config lychee.toml --no-progress \
      --format markdown --output "$retry_report" "$retry_input"; then
      audit_exit=0
      cp "$retry_report" "$report_path.attempt-$attempt.md"
      break
    else
      audit_exit=$?
    fi
    if [ "$audit_exit" -ne 2 ] || [ ! -s "$retry_report" ]; then
      exit "$audit_exit"
    fi
    cp "$retry_report" "$report_path.attempt-$attempt.md"
    next_input="$retry_root/retry-urls-$attempt.txt"
    if ! extract_transient_urls "$retry_report" > "$next_input" || [ ! -s "$next_input" ]; then
      exit "$audit_exit"
    fi
    # After a second transient failure, verify pinned files through the
    # contents API before spending the remaining retries on the same CDN.
    if [ "$attempt" -eq 2 ] && grep -q '^https://raw.githubusercontent.com/' "$next_input"; then
      if node eng/lint/check-pinned-links.mjs "$next_input" > "$retry_root/unchecked.txt"; then
        if [ ! -s "$retry_root/unchecked.txt" ]; then
          audit_exit=0
          break
        fi
        mv "$retry_root/unchecked.txt" "$next_input"
      fi
    fi
    mv "$next_input" "$retry_input"
    delay=$((delay * 2))
    attempt=$((attempt + 1))
  done
  if [ "$audit_exit" -ne 0 ]; then
    exit "$audit_exit"
  fi
fi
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
