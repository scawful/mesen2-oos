#!/usr/bin/env bash
# Compile the Android sources that have no android.* / org.json dependency and run every
# Android/tests/*Test.java main() on the host JVM. Usage: Android/tests/run_host_tests.sh [TestName...]
set -euo pipefail
repo=$(cd "$(dirname "$0")/../.." && pwd)
src="$repo/Android/app/src/main/java/ca/mesen/oos"
out=$(mktemp -d)
trap 'rm -rf "$out"' EXIT

host_sources=()
for f in "$src"/*.java; do
  if ! grep -qE '^import (android|androidx|org\.json|org\.libsdl)' "$f"; then
    host_sources+=("$f")
  fi
done

if [ "$#" -gt 0 ]; then
  tests=("$@")
else
  tests=()
  for t in "$repo"/Android/tests/*Test.java; do tests+=("$(basename "$t" .java)"); done
fi

test_files=()
for t in "${tests[@]}"; do test_files+=("$repo/Android/tests/$t.java"); done
javac -nowarn -d "$out" "${host_sources[@]}" "${test_files[@]}"

failed=0
for t in "${tests[@]}"; do
  if (cd "$repo" && java -cp "$out" "ca.mesen.oos.$t" >"$out/$t.log" 2>&1); then
    echo "PASS $t: $(tail -1 "$out/$t.log")"
  else
    echo "FAIL $t"; sed 's/^/    /' "$out/$t.log" | tail -20
    failed=1
  fi
done
exit $failed
