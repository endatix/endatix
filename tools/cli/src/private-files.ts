import { constants } from "node:fs";
import { lstat, mkdir, open, rename, rm } from "node:fs/promises";
import { dirname, join } from "node:path";
import lockfile from "proper-lockfile";
import { windowsPrivate } from "./windows-private.js";
import { checkOwner } from "./owner-access.js";

export async function prepare(directory: string) {
  if (process.platform === "win32") return windowsPrivate(directory, "directory");
  await mkdir(directory, { mode: 0o700, recursive: true });
  const stat = await lstat(directory);
  if (!stat.isDirectory()) throw new Error("Expected a private profile directory.");
  await checkOwner(directory, stat);
}

export async function locked<T>(directory: string, operation: () => Promise<T>) {
  await prepare(directory);
  const release = await lockfile.lock(directory, {
    lockfilePath: join(directory, ".lock"),
    retries: { retries: 50, minTimeout: 100, maxTimeout: 250 },
  });
  try {
    return await operation();
  } finally {
    await release();
  }
}

export async function readPrivate(path: string): Promise<string> {
  const handle = await open(path, constants.O_RDONLY | (constants.O_NOFOLLOW ?? 0));
  try {
    const stat = await handle.stat();
    if (!stat.isFile()) throw new Error("Expected a regular profile file.");
    await checkOwner(path, stat);
    return await handle.readFile("utf8");
  } finally {
    await handle.close();
  }
}

async function fillTemporaryFile(handle: Awaited<ReturnType<typeof open>>, temp: string, value: unknown) {
  try {
    await checkOwner(temp, await handle.stat());
    await handle.writeFile(JSON.stringify(value));
    await handle.sync();
  } finally {
    await handle.close();
  }
}

export async function writePrivate(path: string, value: unknown) {
  // Writers hold the directory lock. A deterministic temporary name lets
  // cleanup remove a credential left here by an interrupted write.
  const temp = `${path}.tmp`;
  await rm(temp, { force: true });
  const handle = await open(temp, "wx", 0o600);
  try {
    await fillTemporaryFile(handle, temp, value);
    await rename(temp, path);
    if (process.platform !== "win32") await syncDirectory(dirname(path));
  } finally {
    await rm(temp, { force: true });
  }
}

async function syncDirectory(path: string) {
  const dir = await open(path, "r");
  try {
    await dir.sync();
  } finally {
    await dir.close();
  }
}
