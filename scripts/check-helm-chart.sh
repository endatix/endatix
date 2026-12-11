#!/usr/bin/env bash
# Renders the API chart with the Snowflake worker id settings and checks the result.
# Run: ./scripts/check-helm-chart.sh (needs helm)
set -uo pipefail
chart="$(dirname "$0")/../helm"
fail=0

render() { helm template r "$chart" "$@" 2>&1; }
pass() { echo "ok   $1"; }
flunk() { echo "FAIL $1"; fail=1; }

expect_render() { # name pattern args...
    local name="$1" pattern="$2" out; shift 2
    if out=$(render "$@") && grep -qE "$pattern" <<<"$out"; then pass "$name"; else flunk "$name"; echo "$out" | tail -3; fi
}
expect_no_match() { # name pattern args...
    local name="$1" pattern="$2" out; shift 2
    if out=$(render "$@") && ! grep -qE "$pattern" <<<"$out"; then pass "$name"; else flunk "$name"; echo "$out" | tail -3; fi
}
expect_fail() { # name message args...
    local name="$1" message="$2" out; shift 2
    if out=$(render "$@"); then flunk "$name (rendered)"; elif grep -qF "$message" <<<"$out"; then pass "$name"; else flunk "$name"; echo "$out" | tail -3; fi
}

expect_render   "defaults render a Deployment"           '^kind: Deployment$'
expect_no_match "defaults set no worker id"              'SnowflakeWorkerId'
expect_render   "a fixed worker id is set, 0 included"   'value: "0"' --set snowflake.workerId=0
expect_render   "per-pod ids render a StatefulSet"       '^kind: StatefulSet$' --set snowflake.perPodWorkerIds=true --set snowflake.workerId=1 --set replicaCount=3
expect_render   "per-pod ids start at workerId"          'start: 5$' --set snowflake.perPodWorkerIds=true --set snowflake.workerId=5
expect_render   "per-pod ids come from the pod index"    "pod-index'\]$" --set snowflake.perPodWorkerIds=true --set snowflake.workerId=1
expect_render   "the last id may be 1023"                '^kind: StatefulSet$' --set snowflake.perPodWorkerIds=true --set snowflake.workerId=1022 --set replicaCount=2
expect_fail     "several replicas need per-pod ids"      'replicaCount above 1 needs' --set replicaCount=2
expect_fail     "the last id may not pass 1023"          'would reach 1024' --set snowflake.perPodWorkerIds=true --set snowflake.workerId=1022 --set replicaCount=3
expect_fail     "workerId above 1023"                    'got 1024' --set snowflake.workerId=1024
expect_fail     "workerId too long for int"              'got 99999999999999999999' --set-string snowflake.workerId=99999999999999999999
expect_fail     "workerId with a leading zero"           'got 08' --set-string snowflake.workerId=08
expect_fail     "workerId read as octal"                 'got 010' --set-string snowflake.workerId=010
expect_fail     "workerId negative"                      'got -1' --set snowflake.workerId=-1
expect_fail     "workerId not a number"                  'got abc' --set snowflake.workerId=abc
expect_fail     "perPodWorkerIds as a string"            'must be true or false' --set-string snowflake.perPodWorkerIds=false
expect_fail     "per-pod ids need a first worker id"     'needs snowflake.workerId' --set snowflake.perPodWorkerIds=true
expect_fail     "per-pod ids before Kubernetes 1.28"     'needs Kubernetes 1.28' --set snowflake.perPodWorkerIds=true --set snowflake.workerId=1 --kube-version 1.27.0
exit $fail
