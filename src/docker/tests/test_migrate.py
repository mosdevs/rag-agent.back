"""Exercise the release entrypoint without connecting to operator infrastructure."""
import json
import os
from pathlib import Path
import subprocess
import sys
import tempfile
import unittest


class MigrationEntrypointTests(unittest.TestCase):
    def setUp(self):
        self.scratch = tempfile.TemporaryDirectory(prefix="cra-migrate-test-")
        self.addCleanup(self.scratch.cleanup)
        self.directory = Path(self.scratch.name)
        self.record = self.directory / "invocation.json"
        executable = self.directory / "psql"
        executable.write_text(
            f"#!{sys.executable}\n"
            "import json, os, sys\n"
            "from pathlib import Path\n"
            "Path(os.environ['RECORD']).write_text(json.dumps({\n"
            "  'args': sys.argv[1:], 'password': os.environ.get('PGPASSWORD'),\n"
            "  'sslmode': os.environ.get('PGSSLMODE')}))\n"
            "sys.exit(int(os.environ.get('PSQL_EXIT', '0')))\n",
            encoding="utf-8",
        )
        executable.chmod(0o700)
        self.environment = {key: value for key, value in os.environ.items()
                            if key not in ("PGPASSWORD", "PGPASSWORD_FILE")}
        self.environment.update(PATH=f"{self.directory}:{os.environ['PATH']}",
                                RECORD=str(self.record),
                                PGSSLMODE="verify-full",
                                PGPASSWORD_FILE=str(self.directory / "missing"))

    def run_entrypoint(self, **settings):
        return subprocess.run(
            ["sh", str(Path(__file__).resolve().parents[1] / "migrate.sh")],
            env=self.environment | settings, capture_output=True, text=True, check=False,
        )

    def test_environment_password_preserves_tls_and_serializes_one_session(self):
        result = self.run_entrypoint(PGPASSWORD="test-environment-password")
        self.assertEqual(0, result.returncode, result.stderr)
        invocation = json.loads(self.record.read_text())
        self.assertEqual("test-environment-password", invocation["password"])
        self.assertEqual("verify-full", invocation["sslmode"])
        self.assertEqual(["--no-psqlrc", "--no-password", "--set", "ON_ERROR_STOP=1",
                          "--command", "SET lock_timeout TO '60s'; SELECT pg_advisory_lock(1129464141);",
                          "--file", "/migrations/migration.sql",
                          "--command", "SELECT pg_advisory_unlock(1129464141);"], invocation["args"])
        self.assertNotIn("test-environment-password", result.stdout + result.stderr)

    def test_file_password_preserves_compose_support(self):
        password = self.directory / "password"
        password.write_text("test-file-password\n")
        result = self.run_entrypoint(PGPASSWORD_FILE=str(password))
        self.assertEqual(0, result.returncode, result.stderr)
        self.assertEqual("test-file-password", json.loads(self.record.read_text())["password"])
        self.assertNotIn("test-file-password", result.stdout + result.stderr)

    def test_missing_credential_fails_before_psql(self):
        result = self.run_entrypoint()
        self.assertNotEqual(0, result.returncode)
        self.assertIn("A required migration credential is missing.", result.stderr)
        self.assertFalse(self.record.exists())

    def test_psql_error_is_not_hidden(self):
        result = self.run_entrypoint(PGPASSWORD="test-password", PSQL_EXIT="3")
        self.assertEqual(3, result.returncode)


if __name__ == "__main__":
    unittest.main()
