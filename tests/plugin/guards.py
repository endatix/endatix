"""Offline acceptance for the local login preflight and the documented key generator."""

import base64
import os
from pathlib import Path
import stat
import subprocess
import sys
from tempfile import TemporaryDirectory
import unittest

from receivers import ASSETS


class LocalRecipeTests(unittest.TestCase):
    def test_key_generator_rejects_a_relative_profile_directory(self):
        with TemporaryDirectory() as folder:
            result = subprocess.run(["node", ASSETS / "create-key.mjs"], cwd=folder,
                                    env={**os.environ, "ENDATIX_CONFIG_DIR": "."},
                                    capture_output=True, text=True)
            self.assertNotEqual(result.returncode, 0)
            self.assertEqual(result.stdout, "")
            self.assertEqual(list(Path(folder).iterdir()), [])

    def test_auth_overrides_fail_before_any_cli_call(self):
        with TemporaryDirectory() as folder:
            root = Path(folder)
            # Even the first CLI invocation would fail differently (executable not found).
            command = [sys.executable, Path(__file__).with_name("installed.py"), "node",
                       "--form", "123", "--cli", root / "never-invoke"]
            env = dict(PATH=os.environ["PATH"], ENDATIX_API_URL="https://localhost:1/api/",
                       ENDATIX_CREDENTIAL_STORE="file", ENDATIX_CONFIG_DIR=folder)
            for name in ("ENDATIX_TOKEN", "ENDATIX_PROFILE", "ENDATIX_HUB_URL"):
                with self.subTest(name=name):
                    result = subprocess.run(command, env={**env, name: "synthetic-override"},
                                            capture_output=True, text=True, timeout=5)
                    self.assertEqual(result.returncode, 2)
                    self.assertIn("Unset " + name, result.stderr)
                    self.assertNotIn("synthetic-override", result.stderr)
                    self.assertEqual(result.stdout, "")
            self.assertEqual(list(root.iterdir()), [])

    def test_generator_reports_only_unique_private_file_paths(self):
        with TemporaryDirectory() as folder:
            generated = []
            for _ in range(2):
                result = subprocess.run(["node", ASSETS / "create-key.mjs"],
                                        env={**os.environ, "ENDATIX_CONFIG_DIR": folder},
                                        capture_output=True, text=True, check=True)
                key_file = Path(result.stdout.strip())
                self.assertEqual(key_file.parent, Path(folder))
                self.assertEqual(result.stderr, "")
                if os.name == "posix":
                    self.assertEqual(stat.S_IMODE(key_file.stat().st_mode), 0o600)
                key = base64.b64decode(key_file.read_bytes(), validate=True)
                self.assertTrue(len(key) == 32)
                generated.append((key_file, key))
            self.assertTrue(generated[0][0] != generated[1][0])
            self.assertTrue(generated[0][1] != generated[1][1])


if __name__ == "__main__":
    unittest.main()
