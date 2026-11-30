"""Check one clean app against an installed CLI, an isolated profile and a fresh form."""

import argparse
import base64
import json
import os
from pathlib import Path
import select
import secrets
import subprocess
from tempfile import TemporaryDirectory
from urllib.parse import urlparse

from receivers import receiver


def verify(args):
    def cli(*words):
        result = subprocess.run([args.cli, *words, "--json"], capture_output=True, timeout=25, check=True)
        return json.loads(result.stdout)

    def webhook(action, *words):
        return cli("webhooks", action, "--form-id", args.form, *words)

    def require_empty():
        subscriptions = webhook("list")["result"]
        assert subscriptions["scope"] == "form" and subscriptions["items"] == []

    event = ["--event-name", "submission_completed"]
    require_empty()
    for action in ("list", "schema", "sample"):
        cli("events", action, *([] if action == "list" else event))
    with TemporaryDirectory() as folder:
        root = Path(folder)
        key_file = root / "key"
        key_file.touch(mode=0o600)
        key_file.write_bytes(base64.b64encode(secrets.token_bytes(32)))
        with receiver(args.language, root, key_file) as (port, log):
            command = [args.cli, "events", "listen", "--listen-on", "http://127.0.0.1:0/endatix",
                       "--forward-to", f"http://127.0.0.1:{port}/hook", "--signing-key-file", key_file]
            with subprocess.Popen(command, stdout=subprocess.PIPE, text=True) as listener:
                try:
                    if not select.select([listener.stdout], [], [], 15)[0]:
                        raise TimeoutError("Local CLI listener did not start")
                    ingress = json.loads(listener.stdout.readline())["listening"]
                    assert urlparse(ingress).hostname == "127.0.0.1"
                    added = webhook("add", *event, "--url", ingress)
                    assert added["changed"] is True and added["scope"] == "form"
                    destination = ["--destination-key", added["destinationKey"]]
                    try:
                        webhook("enroll", *destination, "--signing-key-file", key_file)
                        sent = webhook("test", *destination, *event)
                        assert sent["result"]["outcome"] == "delivered"
                        ids = [line[9:] for line in log.read_text().splitlines() if line.startswith("verified ")]
                        rows = webhook("deliveries", *destination)["result"]["items"]
                        assert len(ids) == len(rows) == 1
                        row = rows[0]
                        assert row["hookId"] == ids[0] and row["signingState"] == "signed"
                        assert row["outcome"] == "delivered" and 200 <= row["statusCode"] < 300
                        assert row["eventName"] == event[1]
                    finally:
                        removed = webhook("remove", *event, *destination)
                        assert removed["changed"] is True
                        require_empty()
                finally:
                    listener.terminate()
                    listener.wait(timeout=10)
    print(json.dumps({"language": args.language, "form": args.form, "verifiedId": ids[0],
                      "destinationKey": destination[1], "history": row, "membershipRemoved": True}))


if __name__ == "__main__":
    if not __debug__:
        raise RuntimeError("Run without Python optimization so acceptance assertions are enabled.")
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("language", choices=["node", "aspnet"])
    parser.add_argument("--form", required=True)
    parser.add_argument("--cli", type=Path, required=True)
    args = parser.parse_args()
    api = urlparse(os.environ.get("ENDATIX_API_URL", ""))
    if api.scheme != "https" or api.hostname not in {"localhost", "127.0.0.1", "::1"}:
        parser.error("Set ENDATIX_API_URL to the disposable local HTTPS API.")
    if os.environ.get("ENDATIX_PROFILE") or not os.environ.get("ENDATIX_CONFIG_DIR"):
        parser.error("Use a dedicated ENDATIX_CONFIG_DIR with no profile override.")
    if not args.cli.is_absolute():
        parser.error("Pass the absolute installed CLI binary path.")
    verify(args)
