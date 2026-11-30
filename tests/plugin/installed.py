"""Check one clean app against an installed CLI, an isolated profile and a fresh form."""

import argparse
from contextlib import contextmanager
import json
import os
from pathlib import Path
import select
import subprocess
import sys
from tempfile import TemporaryDirectory
from urllib.parse import urlparse

from receivers import ASSETS, receiver


@contextmanager
def signing_key():
    path = Path(subprocess.check_output(["node", ASSETS / "create-key.mjs"], text=True).strip())
    try:
        yield path
    finally:
        path.unlink()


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
    with TemporaryDirectory() as folder, signing_key() as key_file:
        root = Path(folder)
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
    if sys.platform not in ("darwin", "linux"):
        parser.error("The installed-CLI verifier requires macOS or Linux for its stdout pipe wait.")
    api = urlparse(os.environ.get("ENDATIX_API_URL", ""))
    if api.scheme != "https" or api.hostname not in {"localhost", "127.0.0.1", "::1"}:
        parser.error("Set ENDATIX_API_URL to the disposable local HTTPS API.")
    if api.username is not None or api.password is not None or api.query or api.fragment:
        parser.error("The local API URL must not include credentials, a query or a fragment.")
    for name in ("ENDATIX_TOKEN", "ENDATIX_PROFILE", "ENDATIX_HUB_URL"):
        if name in os.environ:
            parser.error(f"Unset {name}; this check requires the disposable local login.")
    if not Path(os.environ.get("ENDATIX_CONFIG_DIR", "")).is_absolute():
        parser.error("Set ENDATIX_CONFIG_DIR to the absolute disposable profile directory.")
    if os.environ.get("ENDATIX_CREDENTIAL_STORE") != "file":
        parser.error("Set ENDATIX_CREDENTIAL_STORE=file before logging in to the disposable profile.")
    if not args.cli.is_absolute():
        parser.error("Pass the absolute installed CLI binary path.")
    verify(args)
