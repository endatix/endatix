---
sidebar_position: 7
title: Data Protection Keys
description: Where the Endatix API keeps its ASP.NET Core Data Protection keys, and how to encrypt them with a certificate mounted from a secret.
sidebar_label: Data Protection Keys
---

# Data Protection Keys

The API protects short-lived secrets, such as the token in a password reset link, with ASP.NET Core Data Protection. Its keys are stored in the database, in `identity.DataProtectionKeys`, under the application name `endatix`. Every API instance on the same database uses the same keys, so a link one instance issues works on every other instance and after a restart or a deploy.

The table is created by the identity migrations. Nothing needs to be configured: without a certificate the keys are stored unencrypted, and the API logs a warning (`No XML encryptor configured`) when it creates one. Anyone who can read the table can then read what the keys protect, so restrict access to the database, or encrypt the keys with a certificate.

## Encrypt the keys with a certificate

```json
{
  "Endatix": {
    "DataProtection": {
      "CertificatePath": "/run/secrets/data-protection/certificate.pfx",
      "CertificatePassword": "<from your secret store>",
      "DecryptionCertificatePaths": []
    }
  }
}
```

| Setting | Description | Default |
| --- | --- | --- |
| `CertificatePath` | A PKCS#12 (`.pfx`) file with a certificate and its private key. Every new key is encrypted with it. | Not set: keys are stored unencrypted |
| `CertificatePassword` | The password of the files this section names. Leave it unset for files without a password. | Not set |
| `DecryptionCertificatePaths` | Retired certificates, as PKCS#12 files with their private keys and the same password, kept so the keys they encrypted can still be read. | `[]` |

When a file cannot be used, the API does not start. The error names the setting, for example `Endatix:DataProtection:CertificatePath points at '/run/secrets/data-protection/certificate.pfx', which does not exist.` The file must exist, open with the password and hold a private key.

Give every instance the same certificate. An instance that has neither the certificate a key was encrypted with nor that certificate in `DecryptionCertificatePaths` cannot read that key, so the links it protected fail there.

A certificate encrypts the keys created after it is set. Keys created before stay unencrypted until they expire, 90 days after they were created. To encrypt the whole ring at once, delete the rows of `identity.DataProtectionKeys` while every instance is stopped: links issued before then stop working.

Create a certificate, for example:

```bash
openssl req -x509 -newkey rsa:3072 -nodes -days 3650 -subj "/CN=endatix-data-protection" \
  -keyout data-protection.key -out data-protection.crt
openssl pkcs12 -export -inkey data-protection.key -in data-protection.crt -out certificate.pfx
```

Keep the `.pfx` file and its password in your secret store, never in git or in an image.

### Rotate the certificate

1. Set `CertificatePath` to the new file, and add the old file to `DecryptionCertificatePaths`.
2. Roll the change out to every instance.
3. Remove the old file from `DecryptionCertificatePaths` once the keys it encrypted have expired, 90 days after the rotation.

### Mount the certificate in Kubernetes (Helm)

Store the file and its password in a Kubernetes Secret, for example one your secret operator syncs from your secret store, then mount it with the chart's `extraVolumes` and `extraVolumeMounts`, and point the API at it with `extraEnv`:

```yaml
extraVolumes:
  - name: data-protection
    secret:
      secretName: endatix-data-protection
      items:
        - key: certificate.pfx
          path: certificate.pfx
extraVolumeMounts:
  - name: data-protection
    mountPath: /run/secrets/data-protection
    readOnly: true
extraEnv:
  - name: Endatix__DataProtection__CertificatePath
    value: /run/secrets/data-protection/certificate.pfx
  - name: Endatix__DataProtection__CertificatePassword
    valueFrom:
      secretKeyRef:
        name: endatix-data-protection
        key: password
```

A Secret holds binary data base64-encoded, so a store that keeps the `.pfx` as a base64 string can sync it into the Secret's `data` as it is.

### Mount the certificate in Docker Compose

```yaml
services:
  endatix-api:
    environment:
      Endatix__DataProtection__CertificatePath: /run/secrets/data-protection.pfx
      Endatix__DataProtection__CertificatePassword: ${DATA_PROTECTION_CERTIFICATE_PASSWORD}
    secrets:
      - data-protection.pfx

secrets:
  data-protection.pfx:
    file: ./secrets/data-protection.pfx
```

Compose mounts the file with its permissions on the host, so make it readable by the user the API container runs as. Set `DATA_PROTECTION_CERTIFICATE_PASSWORD` in the `.env` file next to the Compose file, and keep both the `.env` file and `./secrets` out of git.
