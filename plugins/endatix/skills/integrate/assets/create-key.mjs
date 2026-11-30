import { randomBytes, randomUUID } from "node:crypto";
import { closeSync, openSync, writeFileSync } from "node:fs";
import { isAbsolute, join } from "node:path";

// Use the fresh profile directory that the signed-in CLI created. Its
// owner-only inheritable ACL protects new files on Windows, where chmod does not.
const directory = process.env.ENDATIX_CONFIG_DIR;
if (!directory || !isAbsolute(directory)) throw Error("Set ENDATIX_CONFIG_DIR to the private CLI profile directory");
const path = join(directory, `receiver-${randomUUID()}.key`);
const file = openSync(path, "wx", 0o600);
try {
  writeFileSync(file, randomBytes(32).toString("base64"));
} finally {
  closeSync(file);
}
console.log(path);
