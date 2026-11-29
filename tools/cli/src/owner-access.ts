import { execFile } from "node:child_process";
import { statfs, type FileHandle } from "node:fs/promises";
import { resolve } from "node:path";
import { promisify } from "node:util";
import { CommandError } from "./command-error.js";
import { windowsPrivate } from "./windows-private.js";

const execute = promisify(execFile);
const unsafe = "The profile directory and files must be accessible only to their owner on a supported local filesystem.";
// On these Linux filesystems the POSIX ACL mask (group mode bits) bounds
// every named user/group grant. Do not assume that for NFS, SMB or FUSE.
const linuxFilesystems = new Set([0xef53, 0x58465342, 0x9123683e, 0x01021994]);

async function macOwnerOnly(path: string) {
  const env = { LC_ALL: "C" };
  const target = resolve(path);
  const mount = await execute("/bin/df", ["-Pl", "-t", "apfs,hfs", target], { env });
  if (!mount.stdout.startsWith("Filesystem") || mount.stdout.trimEnd().split("\n").length !== 2) return false;
  const device = mount.stdout.split("\n")[1].split(/\s+/)[0];
  if (!/^\/dev\/disk[\ds]+$/.test(device)) return false;
  const info = await execute("/usr/sbin/diskutil", ["info", "-plist", device], { env });
  if (!/<key>GlobalPermissionsEnabled<\/key>\s*<true\/>/.test(info.stdout)) return false;
  const acl = await execute("/bin/ls", ["-ldebn", target], { env });
  if (acl.stderr || mount.stderr) return false;
  const lines = acl.stdout.trimEnd().split("\n");
  // -e lists every extended ACE below the entry, including inheritable ACEs.
  return lines.length === 1 && /^[d-][rwxStTs-]{9}@?\s/.test(lines[0]);
}

async function ownerOnlyFilesystem(path: string) {
  if (process.platform === "darwin") return macOwnerOnly(path);
  if (process.platform !== "linux") return false;
  return linuxFilesystems.has((await statfs(path)).type >>> 0);
}

type FileStat = Awaited<ReturnType<FileHandle["stat"]>>;

export async function checkOwner(path: string, stat: FileStat) {
  if (process.platform === "win32") return windowsPrivate(path, stat.isDirectory() ? "directory" : "file");
  if (!process.getuid || stat.uid !== process.getuid() || (Number(stat.mode) & 0o077)) throw new CommandError(unsafe);
  if (!await ownerOnlyFilesystem(path).catch(() => false)) throw new CommandError(unsafe);
}
