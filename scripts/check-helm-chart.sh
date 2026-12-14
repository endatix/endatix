#!/usr/bin/env bash
# Renders the API chart and checks the result.
# Run: ./scripts/check-helm-chart.sh (needs helm)
set -uo pipefail
chart="$(dirname "$0")/../helm"
fail=0

# The chart requires a Data Protection certificate Secret, so every render names one.
render() { helm template r "$chart" --set dataProtection.secretName=endatix-data-protection "$@" 2>&1; }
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
expect_lines() { # name line next-lines-pattern args... : a line, and a pattern within the few lines after it
    local name="$1" line="$2" next="$3" out; shift 3
    if out=$(render "$@") && grep -A4 -xF -- "$line" <<<"$out" | tail -n +2 | grep -qE "$next"; then pass "$name"; else flunk "$name"; echo "$out" | tail -3; fi
}

custom=(--set dataProtection.secretName=dp-other --set dataProtection.mountPath=/certs --set dataProtection.certificateKey=current.pfx --set dataProtection.passwordKey=pw)
retired=(--set 'dataProtection.retiredCertificateKeys={old.pfx,older.pfx}')

expect_fail     "the certificate Secret is required"       'dataProtection.secretName is required' --set dataProtection.secretName=
expect_render   "with the Secret, a Deployment renders"    '^kind: Deployment$'
expect_lines    "the certificate path is the mounted file" '        - name: Endatix__DataProtection__CertificatePath' '^          value: "/run/secrets/data-protection/certificate.pfx"$'
expect_lines    "the password comes from the Secret"       '        - name: Endatix__DataProtection__CertificatePassword' '^              name: "endatix-data-protection"$'
expect_lines    "the password is the passwordKey"          '              name: "endatix-data-protection"' '^              key: "certificate-password"$'
expect_lines    "the Secret is mounted read-only"          '        - name: data-protection' '^          readOnly: true$'
expect_lines    "the volume is the named Secret"           '      - name: data-protection' '^          secretName: "endatix-data-protection"$'
expect_render   "the files are readable by the app group"  '^          defaultMode: 0440$'
expect_lines    "only the certificate files are projected" '          - key: "certificate.pfx"' '^            path: "certificate.pfx"$'
expect_no_match "the password is not projected as a file"  '^ +- key: "?certificate-password"?$'
expect_no_match "an empty passwordKey sets no password"    'CertificatePassword' --set dataProtection.passwordKey=
expect_no_match "a null passwordKey sets no password"     'CertificatePassword' --set dataProtection.passwordKey=null
expect_no_match "no retired certificates by default"       'DecryptionCertificatePaths'
expect_lines    "the first retired certificate is 0"       '        - name: Endatix__DataProtection__DecryptionCertificatePaths__0' '^          value: "/run/secrets/data-protection/old.pfx"$' "${retired[@]}"
expect_lines    "the next retired certificate is 1"        '        - name: Endatix__DataProtection__DecryptionCertificatePaths__1' '^          value: "/run/secrets/data-protection/older.pfx"$' "${retired[@]}"
expect_no_match "two retired certificates stop at 1"       'DecryptionCertificatePaths__2' "${retired[@]}"
expect_lines    "retired certificates are projected"       '          - key: "older.pfx"' '^            path: "older.pfx"$' "${retired[@]}"
expect_lines    "a digits-only key stays as written"       '          - key: "2025"' '^            path: "2025"$' --set-string 'dataProtection.retiredCertificateKeys={2025}'
expect_render   "a digits-only key makes a path"           'value: "/run/secrets/data-protection/2025"$' --set-string dataProtection.certificateKey=2025
expect_fail     "a number as a retired key is refused"     'dataProtection.retiredCertificateKeys: the Secret key 2025 must be a string' --set 'dataProtection.retiredCertificateKeys={2025}'
expect_fail     "a number as the current key is refused"   'dataProtection.certificateKey: the Secret key' -f <(printf 'dataProtection:\n  certificateKey: 2025.10\n')
expect_fail     "a number as the password key is refused"  'dataProtection.passwordKey: the Secret key 7 must be a string' --set dataProtection.passwordKey=7
expect_fail     "a zero password key is refused"           'dataProtection.passwordKey: the Secret key 0 must be a string' --set dataProtection.passwordKey=0
expect_fail     "the password key may not be the current"  'dataProtection.passwordKey: "certificate.pfx" is also a certificate key' --set dataProtection.passwordKey=certificate.pfx
expect_fail     "the password key may not be a retired one" 'dataProtection.passwordKey: "certificate-password" is also a certificate key' --set 'dataProtection.retiredCertificateKeys={certificate-password}'
expect_fail     "retired keys must be a list"              'dataProtection.retiredCertificateKeys must be a list' --set dataProtection.retiredCertificateKeys=old.pfx
expect_fail     "an empty retired key is refused"          'dataProtection.retiredCertificateKeys: an entry is empty' --set-string 'dataProtection.retiredCertificateKeys[0]='
expect_fail     "an empty mountPath is refused"            'dataProtection.mountPath is required' --set dataProtection.mountPath=
expect_lines    "a trailing slash is trimmed"              '        - name: Endatix__DataProtection__CertificatePath' '^          value: "/certs/certificate.pfx"$' --set dataProtection.mountPath=/certs/
expect_render   "the trimmed folder is mounted"            'mountPath: "/certs"$' --set dataProtection.mountPath=/certs/
expect_fail     "a retired key may not repeat"             '"old.pfx" is listed twice' --set 'dataProtection.retiredCertificateKeys={old.pfx,old.pfx}'
expect_lines    "custom: the mount follows mountPath"      '        - name: data-protection' '^          mountPath: "/certs"$' "${custom[@]}"
expect_lines    "custom: the path follows mountPath+key"   '        - name: Endatix__DataProtection__CertificatePath' '^          value: "/certs/current.pfx"$' "${custom[@]}"
expect_lines    "custom: the password Secret is named"     '        - name: Endatix__DataProtection__CertificatePassword' '^              name: "dp-other"$' "${custom[@]}"
expect_lines    "custom: the password key is named"        '              name: "dp-other"' '^              key: "pw"$' "${custom[@]}"
expect_lines    "custom: the volume Secret is named"       '      - name: data-protection' '^          secretName: "dp-other"$' "${custom[@]}"
expect_lines    "custom: the current key is projected"     '          - key: "current.pfx"' '^            path: "current.pfx"$' "${custom[@]}"
expect_fail     "a retired key may not repeat the current" 'is listed twice or is the current certificateKey' --set 'dataProtection.retiredCertificateKeys={certificate.pfx}'
expect_fail     "the certificate key is required"          'dataProtection.certificateKey is required' --set dataProtection.certificateKey=

perpod=(--set snowflake.perPodWorkerIds=true --set snowflake.workerId=1 --set replicaCount=2)
expect_lines    "per-pod: the certificate path is set"     '        - name: Endatix__DataProtection__CertificatePath' '^          value: "/run/secrets/data-protection/certificate.pfx"$' "${perpod[@]}"
expect_lines    "per-pod: the Secret is mounted read-only" '        - name: data-protection' '^          readOnly: true$' "${perpod[@]}"
expect_lines    "per-pod: the volume is the named Secret"  '      - name: data-protection' '^          secretName: "endatix-data-protection"$' "${perpod[@]}"
exit $fail
