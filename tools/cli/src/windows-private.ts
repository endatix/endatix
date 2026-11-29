import { execFile } from "node:child_process";
import { join } from "node:path";
import { promisify } from "node:util";
import { CommandError } from "./command-error.js";

// On Windows, chmod(0600) does not restrict read access. Create a protected
// inheritable DACL with the directory, and refuse existing paths with broader ACLs.
const ensurePrivate = `
$ErrorActionPreference = 'Stop'
$path = $env:ENDATIX_PRIVATE_PATH
$drive = [IO.DriveInfo]::new([IO.Path]::GetPathRoot([IO.Path]::GetFullPath($path)))
if ($drive.DriveType -ne 'Fixed' -or $drive.DriveFormat -notin @('NTFS', 'ReFS')) { exit 1 }
$sid = [Security.Principal.WindowsIdentity]::GetCurrent().User
if ($env:ENDATIX_PRIVATE_KIND -eq 'directory' -and ![IO.Directory]::Exists($path)) {
  $acl = New-Object Security.AccessControl.DirectorySecurity
  $acl.SetOwner($sid)
  $acl.SetAccessRuleProtection($true, $false)
  $rule = [Security.AccessControl.FileSystemAccessRule]::new(
    $sid, 'FullControl', 'ContainerInherit,ObjectInherit', 'None', 'Allow')
  $acl.AddAccessRule($rule)
  [void][IO.Directory]::CreateDirectory($path, $acl)
}
$item = Get-Item -Force -LiteralPath $path
if ($item.PSIsContainer -ne ($env:ENDATIX_PRIVATE_KIND -eq 'directory')) { exit 1 }
if ($item.Attributes -band [IO.FileAttributes]::ReparsePoint) { exit 1 }
$acl = Get-Acl -LiteralPath $path
if ($acl.GetOwner([Security.Principal.SecurityIdentifier]) -ne $sid) { exit 1 }
$raw = [Security.AccessControl.RawSecurityDescriptor]::new($acl.GetSecurityDescriptorBinaryForm(), 0)
$rules = $raw.DiscretionaryAcl
if (!$rules.Count) { exit 1 }
foreach ($rule in $rules) {
  if ($rule.AceType -eq 'AccessDenied') { continue }
  if ($rule.AceType -ne 'AccessAllowed' -or $rule.SecurityIdentifier -ne $sid) { exit 1 }
}`;

export async function windowsPrivate(path: string, kind: "directory" | "file") {
  const exe = join(process.env.SystemRoot!, "System32/WindowsPowerShell/v1.0/powershell.exe");
  try {
    await promisify(execFile)(exe, ["-NoProfile", "-NonInteractive", "-Command", ensurePrivate], {
      env: { SystemRoot: process.env.SystemRoot, ENDATIX_PRIVATE_PATH: path, ENDATIX_PRIVATE_KIND: kind },
      windowsHide: true,
    });
  } catch {
    throw new CommandError("Expected a profile directory and files accessible only to their owner.");
  }
}
