{{/*
The Data Protection certificate: the API encrypts the keys it stores in the
database with it. The chart requires one, so a cluster never stores the keys
that sign password reset links unencrypted. Every file comes from one existing
Secret the chart never creates, mounted read-only.
*/}}

{{/*
The certificate keys of the Secret, current first. Fails the render when no
Secret is set, a key repeats, or a key name is not a string: YAML reads an
unquoted 2025.10 or 0755 as a number, which cannot be turned back into the key.
*/}}
{{- define "endatix-api.dataProtection.keys" -}}
{{- $dp := .Values.dataProtection -}}
{{- if not $dp.secretName -}}
{{- fail "dataProtection.secretName is required: name an existing Secret holding the Data Protection certificate (.pfx) and its password. See https://docs.endatix.com/docs/configuration/settings/data-protection-settings" -}}
{{- end -}}
{{- $current := required "dataProtection.certificateKey is required" $dp.certificateKey -}}
{{- include "endatix-api.dataProtection.keyName" (list "dataProtection.certificateKey" $current) -}}
{{- if not (kindIs "invalid" $dp.passwordKey) -}}
{{- include "endatix-api.dataProtection.keyName" (list "dataProtection.passwordKey" $dp.passwordKey) -}}
{{- end -}}
{{- $keys := list $current -}}
{{- if not (or (kindIs "invalid" $dp.retiredCertificateKeys) (kindIs "slice" $dp.retiredCertificateKeys)) -}}
{{- fail (printf "dataProtection.retiredCertificateKeys must be a list, e.g. {%v}, got %v" $dp.retiredCertificateKeys $dp.retiredCertificateKeys) -}}
{{- end -}}
{{- range $dp.retiredCertificateKeys -}}
{{- include "endatix-api.dataProtection.keyName" (list "dataProtection.retiredCertificateKeys" .) -}}
{{- if not . -}}
{{- fail "dataProtection.retiredCertificateKeys: an entry is empty; name a key of the Secret" -}}
{{- end -}}
{{- if has . $keys -}}
{{- fail (printf "dataProtection.retiredCertificateKeys: %q is listed twice or is the current certificateKey" .) -}}
{{- end -}}
{{- $keys = append $keys . -}}
{{- end -}}
{{- if and $dp.passwordKey (has $dp.passwordKey $keys) -}}
{{- fail (printf "dataProtection.passwordKey: %q is also a certificate key; the password needs a key of its own" $dp.passwordKey) -}}
{{- end -}}
{{- toJson $keys -}}
{{- end -}}

{{/* Fails unless the second item, a Secret key name, is a string. */}}
{{- define "endatix-api.dataProtection.keyName" -}}
{{- if not (kindIs "string" (index . 1)) -}}
{{- fail (printf "%s: the Secret key %v must be a string: quote it in the values file, or use --set-string" (index . 0) (index . 1)) -}}
{{- end -}}
{{- end -}}

{{/* mountPath without a trailing slash, so the file paths get no double slash. */}}
{{- define "endatix-api.dataProtection.mountPath" -}}
{{- $path := trimSuffix "/" (toString (.Values.dataProtection.mountPath | default "")) -}}
{{- if not $path -}}
{{- fail "dataProtection.mountPath is required: a folder for the certificate files, such as /run/secrets/data-protection" -}}
{{- end -}}
{{- $path -}}
{{- end -}}

{{- define "endatix-api.dataProtection.env" -}}
{{- $dp := .Values.dataProtection -}}
{{- $keys := include "endatix-api.dataProtection.keys" . | fromJsonArray -}}
{{- $mountPath := include "endatix-api.dataProtection.mountPath" . -}}
- name: Endatix__DataProtection__CertificatePath
  value: {{ printf "%s/%s" $mountPath (first $keys) | quote }}
{{- if $dp.passwordKey }}
- name: Endatix__DataProtection__CertificatePassword
  valueFrom:
    secretKeyRef:
      name: {{ $dp.secretName | quote }}
      key: {{ $dp.passwordKey | quote }}
{{- end }}
{{- range $i, $key := rest $keys }}
- name: Endatix__DataProtection__DecryptionCertificatePaths__{{ $i }}
  value: {{ printf "%s/%s" $mountPath $key | quote }}
{{- end }}
{{- end -}}

{{- define "endatix-api.dataProtection.volumeMount" -}}
- name: data-protection
  mountPath: {{ include "endatix-api.dataProtection.mountPath" . | quote }}
  readOnly: true
{{- end -}}

{{/* Only the certificate files are projected; the password reaches the API as an env var, never as a file. */}}
{{- define "endatix-api.dataProtection.volume" -}}
{{- $keys := include "endatix-api.dataProtection.keys" . | fromJsonArray -}}
- name: data-protection
  secret:
    secretName: {{ .Values.dataProtection.secretName | quote }}
    defaultMode: 0440
    items:
    {{- range $keys }}
    - key: {{ . | quote }}
      path: {{ . | quote }}
    {{- end }}
{{- end -}}
