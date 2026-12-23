#!/usr/bin/env bash
# Runs the tests that also run on a pull request, all at the same time. No printer or network needed.
#   tests/run.sh          everything
#   tests/run.sh dotnet   one part: dotnet, python or web
set -uo pipefail
cd "$(dirname "$0")/.."

dotnet_tests() { dotnet test tests/Kobracharmer.Tests -warnaserror --blame-hang-timeout 5m; }
python_tests() { python3 -m unittest discover -s tests/python; }
web_tests() { node --test tests/web/*.test.mjs; }

parts=("$@"); [ $# -gt 0 ] || parts=(dotnet python web)
declare -A tool=([dotnet]="the .NET 10 SDK:dotnet" [python]="Python 3:python3" [web]="Node 22 or newer:node")
out=$(mktemp -d); trap 'rm -rf "$out"' EXIT
declare -A job; failed=0
for part in "${parts[@]}"; do
  [ -n "${tool[$part]:-}" ] || { echo "Unknown part: $part (dotnet, python or web)" >&2; exit 2; }
  command -v "${tool[$part]##*:}" >/dev/null || { echo "MISSING $part: install ${tool[$part]%%:*}"; failed=1; continue; }
  "${part}_tests" >"$out/$part" 2>&1 & job[$part]=$!
done
for part in "${!job[@]}"; do
  if wait "${job[$part]}"; then echo "ok      $part"; else echo "FAILED  $part"; cat "$out/$part"; failed=1; fi
done
exit $failed
