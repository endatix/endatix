"""Exercise the bundled receivers from clean sample apps, using only loopback."""

import base64
from contextlib import contextmanager
import hashlib
import hmac
from http.client import HTTPConnection
import os
from pathlib import Path
import re
import secrets
import sys
import shutil
import subprocess
from tempfile import TemporaryDirectory
import time

ASSETS = Path(__file__).resolve().parents[2] / "plugins/endatix/skills/integrate/assets"


@contextmanager
def receiver(language, directory, key_file):
    app = directory / language
    app.mkdir()
    env = dict(os.environ, WEBHOOK_KEY_FILE=str(key_file), PORT="0",
               DOTNET_CLI_TELEMETRY_OPTOUT="1", DOTNET_CLI_WORKLOAD_UPDATE_NOTIFY_DISABLE="1")
    if language == "node":
        copy = Path(shutil.copy(ASSETS / "receiver.mjs", app))
        command = ["node", "receiver.mjs"]
        if "NODE_V8_COVERAGE" in env:
            assert copy.read_bytes() == (ASSETS / copy.name).read_bytes()
            manifest = Path(env["NODE_V8_COVERAGE"]) / "receiver-url"
            manifest.parent.mkdir(parents=True, exist_ok=True)
            manifest.write_text(copy.resolve().as_uri())
            command[1:1] = ["--import", str(Path(__file__).with_name("flush-coverage.mjs").resolve())]
    else:
        subprocess.run(["dotnet", "new", "web", "-n", "Receiver", "-o", ".", "--framework",
                        "net10.0", "--no-restore"], cwd=app, env=env, check=True)
        shutil.copy(ASSETS / "Program.cs", app)
        subprocess.run(["dotnet", "build", "-p:RestoreSources=.", "-p:NuGetAudit=false"],
                       cwd=app, env=env, check=True)
        command = ["dotnet", "bin/Debug/net10.0/Receiver.dll"]
    log = app / "receiver.log"
    with log.open("w") as output, subprocess.Popen(command, cwd=app, env=env, stdout=output) as process:
        try:
            deadline = time.monotonic() + 20
            while time.monotonic() < deadline and process.poll() is None:
                address = re.search(r"http://127\.0\.0\.1:(\d+)", log.read_text())
                if address:
                    yield int(address[1]), log
                    return
                time.sleep(0.05)
            raise RuntimeError(f"{language} receiver did not start")
        finally:
            if process.poll() is None:
                process.terminate()
                process.wait(timeout=10)


def post(port, body, timestamp, signature):
    headers = {"X-Endatix-Timestamp": timestamp, "Content-Type": "application/json"}
    if signature:
        headers["X-Endatix-Signature"] = signature
    client = HTTPConnection("127.0.0.1", port, timeout=5)
    try:
        client.request("POST", "/hook", body, headers)
        return client.getresponse().status
    finally:
        client.close()


def check_cases(port, log, key):
    body = '{ "id": "731", "eventName": "submission_completed", "note": "café" }\n'.encode()
    now = int(time.time())

    def signature(timestamp, signing_key=key):
        return "v1=" + hmac.new(signing_key, f"{timestamp}.".encode() + body, hashlib.sha256).hexdigest()

    for stamp in (now - 310, now + 310):
        assert post(port, body, str(stamp), signature(stamp)) == 401
    assert post(port, body, str(now), None) == 401
    assert post(port, body, str(now), signature(now, secrets.token_bytes(32))) == 401
    assert post(port, body.rstrip(), str(now), signature(now)) == 401
    assert "verified " not in log.read_text()
    rotation = signature(now, secrets.token_bytes(32)) + ", " + signature(now)
    assert post(port, body, str(now), rotation) == 204
    assert post(port, body, str(now), signature(now)) == 204
    assert log.read_text().splitlines().count("verified 731") == 1


if __name__ == "__main__":
    if not __debug__:
        raise RuntimeError("Run without Python optimization so acceptance assertions are enabled.")
    rejection_only = sys.argv[1:] == ["--rejection-only"]
    for language in (("node",) if rejection_only else ("node", "aspnet")):
        with TemporaryDirectory() as folder:
            directory = Path(folder)
            key = secrets.token_bytes(32)
            key_file = directory / "key"
            key_file.touch(mode=0o600)
            key_file.write_bytes(base64.b64encode(key))
            with receiver(language, directory, key_file) as (port, log):
                if rejection_only:
                    assert post(port, b"{}", str(int(time.time())), None) == 401
                    assert "verified " not in log.read_text()
                else:
                    check_cases(port, log, key)
            print(f"{language}: {'rejection control' if rejection_only else 'signed receiver cases'} passed")
