#!/usr/bin/env bash
set -euo pipefail

cd "$(dirname "$0")/.."
# Enable maps only for this test build; regular package builds keep their existing output.
pnpm -r exec tsc --sourceMap --inlineSources
node packages/agent-tools/scripts/generate.mjs

raw=$(mktemp -d)
trap 'rm -rf -- "$raw"' EXIT

# Keep the control separate: only the full suite's counters go to Sonar.
NODE_V8_COVERAGE="$raw/control" node --test --test-name-pattern='^forms list preserves' tools/cli/test/resources.test.mjs
node scripts/workspace-lcov.mjs "$raw/control" "$raw/check"

NODE_V8_COVERAGE="$raw/full" node --test packages/*/test/*.test.mjs tools/*/test/*.test.mjs
node scripts/workspace-lcov.mjs "$raw/full" .coverage/workspace
node scripts/check-workspace-lcov.mjs "$raw/check/lcov.info" .coverage/workspace/lcov.info
