#!/usr/bin/env bash
set -euo pipefail

cd "$(dirname "$0")/.."
# Enable maps only for this test build; regular package builds keep their existing output.
pnpm -r exec tsc --sourceMap
node packages/agent-tools/scripts/generate.mjs

report=.coverage/workspace/lcov.info
mkdir -p "$(dirname "$report")"
node --enable-source-maps --experimental-test-coverage \
  --test-coverage-include='packages/*/{dist,src}/**' \
  --test-coverage-include='tools/*/{dist,src}/**' \
  --test-reporter=spec --test-reporter-destination=stdout \
  --test-reporter=lcov --test-reporter-destination="$report" \
  --test packages/*/test/*.test.mjs tools/*/test/*.test.mjs

# A missing map or an unmeasured CLI subprocess must not silently produce a green upload.
grep -Fxq 'SF:tools/cli/src/index.ts' "$report"
if grep -Eq '^SF:.*/dist/' "$report"; then
  echo "Workspace coverage contains generated JavaScript instead of TypeScript sources." >&2
  exit 1
fi
