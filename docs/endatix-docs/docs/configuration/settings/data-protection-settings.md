---
sidebar_position: 7
title: Data Protection Keys
description: Where the Endatix API keeps its ASP.NET Core Data Protection keys, and how to encrypt them with a certificate mounted from a secret.
sidebar_label: Data Protection Keys
---

# Data Protection Keys

The API protects short-lived secrets, such as the token in a password reset link, with ASP.NET Core Data Protection. Its keys are stored in the database, in `identity.DataProtectionKeys`, under the application name `endatix`. Every API instance on the same database uses the same keys, so a link one instance issues works on every other instance and after a restart or a deploy.

With automatic migrations on (`Endatix:Data:EnableAutoMigrations`), the startup migrations create a key, one instance at a time, when Data Protection would find no current key at start (the table is empty, or its newest key is revoked, expired or cannot be decrypted with the configured certificates), so instances that start together share it. With them off, the first instance to use the table creates the key: start one instance and let it come up before the others, on a new installation and after emptying the table. Instances that start together then each create a key of their own, and until they reload the ring, which can take up to a day, a link one of them issues can fail on another.

The table is created by the identity migrations. The API needs nothing configured, but the [Helm chart requires a certificate](#mount-the-certificate-in-kubernetes-helm). Without a certificate the keys are stored unencrypted, and the API logs a warning (`No XML encryptor configured`) when it creates one. Anyone who can read the table can then forge what the keys protect, so restrict access to the database, or encrypt the keys with a certificate. The keys also reach the logs when the `Microsoft.AspNetCore.DataProtection.EntityFrameworkCore` category logs at `Debug` (it writes every key it reads) or when EF sensitive data logging is on (it writes every key it saves): keep both off in production.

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
| `CertificatePath` | A PKCS#12 (`.pfx`) file with an RSA certificate and its private key. Every new key is encrypted with it. | Not set: keys are stored unencrypted |
| `CertificatePassword` | The password of every file this section names. Leave it unset for files without a password. Set without `CertificatePath`, it stops startup. | Not set |
| `DecryptionCertificatePaths` | Retired certificates, as PKCS#12 files with their RSA private keys and the same password, kept so the keys they encrypted can still be read. Blank entries are skipped. | `[]` |

`DecryptionCertificatePaths` or `CertificatePassword` set without `CertificatePath` stops startup, naming the setting: a host that read retired certificates but had no current one would store every new key unencrypted.

When a file cannot be used, the API does not start. The error names the setting, for example `Endatix:DataProtection:CertificatePath points at '/run/secrets/data-protection/certificate.pfx', which does not exist.` The file must exist, be readable by the API, open with the password and hold an RSA private key.

Give every instance the same certificate. An instance that has neither the certificate a key was encrypted with nor that certificate in `DecryptionCertificatePaths` cannot read that key, so the links it protected fail there.

A certificate encrypts the keys created after it is set. Keys created before stay in the table unencrypted: a key expires 90 days after it was created and is no longer used for new links, but it is never deleted and can still read and forge links. To end that exposure, delete the rows of `identity.DataProtectionKeys` while every instance is stopped, then start them (one first, when automatic migrations are off): links issued before then stop working.

Create a certificate, for example:

```bash
openssl req -x509 -newkey rsa:3072 -nodes -days 3650 -subj "/CN=endatix-data-protection" \
  -keyout data-protection.key -out data-protection.crt
openssl pkcs12 -export -inkey data-protection.key -in data-protection.crt -out certificate.pfx
```

Keep the `.pfx` file and its password in your secret store, never in git or in an image.

### Rotate the certificate

1. Set `CertificatePath` to the new file, and add the old file to `DecryptionCertificatePaths`. Every file shares `CertificatePassword`: when the new file has a new password, export the old file again with it (`openssl pkcs12 -in old.pfx -out old.pem -nodes`, then `openssl pkcs12 -export -in old.pem -out old.pfx`, and delete `old.pem`, which holds the private key unencrypted).
2. Roll the change out to every instance.
3. Once every key the old file encrypted has been expired for a day, about 3 months after the rotation, delete those rows and remove the old file from `DecryptionCertificatePaths`. Go by each row's `expirationDate` in its `Xml` column.

### Mount the certificate in Kubernetes (Helm)

The chart requires a certificate: rendering fails with `dataProtection.secretName is required` until you name a Secret. Create the certificate as above, put the file and its password in a Secret, and set the value before you install or upgrade:

```bash
kubectl create secret generic endatix-data-protection \
  --from-file=certificate.pfx \
  --from-literal=certificate-password='<the password>'
```

```yaml
dataProtection:
  secretName: endatix-data-protection
  certificateKey: certificate.pfx            # default
  passwordKey: certificate-password          # default; empty for a file without a password
  retiredCertificateKeys: []                 # e.g. [certificate-2026.pfx] while you rotate
  mountPath: /run/secrets/data-protection    # default
```

The chart never creates the Secret. It mounts only the certificate files from it, read-only, at `mountPath/<key>`, and sets:

- `Endatix__DataProtection__CertificatePath` to the file of `certificateKey`;
- `Endatix__DataProtection__CertificatePassword` from `passwordKey` in the Secret;
- `Endatix__DataProtection__DecryptionCertificatePaths__0`, `__1`, … to the files of `retiredCertificateKeys`, in order.

To rotate, add the new file to the Secret under a new key, set `certificateKey` to it, and move the old key to `retiredCertificateKeys`. Every file in the Secret shares `passwordKey`.

In a Secret your operator syncs from a secret store, the mounted file must hold the `.pfx` bytes. A secret store keeps them as a base64 string, and most operators write that string into the Secret as text, so turn on the operator's base64 decoding for that key (for example `decodingStrategy: Base64` in External Secrets). A file that still holds base64 text stops startup with `... which is not a PKCS#12 file this password opens`.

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
