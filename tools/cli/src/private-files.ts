import { constants } from "node:fs";
import { lstat, mkdir, open, rename, rm } from "node:fs/promises";
import { randomUUID } from "node:crypto";
import { join } from "node:path";
import lockfile from "proper-lockfile";
import { windowsPrivate } from "./windows-private.js";

function checkOwner(stat: Awaited<ReturnType<typeof lstat>>) {
  if (process.getuid && (stat.uid !== process.getuid() || (Number(stat.mode) & 0o077))) {
    throw new Error("The profile directory and files must be accessible only to their owner.");
  }
}

export async function prepare(directory: string) {
  if (process.platform === "win32") return windowsPrivate(directory, "directory");
  await mkdir(directory, { mode: 0o700, recursive: true });
  const stat = await lstat(directory);
  if (!stat.isDirectory()) throw new Error("Expected a private profile directory.");
  checkOwner(stat);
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
    if (process.platform === "win32") await windowsPrivate(path, "file");
    const stat = await handle.stat();
    if (!stat.isFile()) throw new Error("Expected a regular profile file.");
    checkOwner(stat);
    return await handle.readFile("utf8");
  } finally {
    await handle.close();
  }
}

async function fillTemporaryFile(handle: Awaited<ReturnType<typeof open>>, temp: string, value: unknown) {
  try {
    if (process.platform === "win32") await windowsPrivate(temp, "file");
    await handle.writeFile(JSON.stringify(value));
    await handle.sync();
  } finally {
    await handle.close();
  }
}

export async function writePrivate(path: string, value: unknown) {
  const temp = `${path}.${randomUUID()}.tmp`;
  const handle = await open(temp, "wx", 0o600);
  try {
    await fillTemporaryFile(handle, temp, value);
    await rename(temp, path);
  } finally {
    await rm(temp, { force: true });
  }
}
