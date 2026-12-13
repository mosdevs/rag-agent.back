"""Tests for configuration validation; no local credentials or providers are used."""
import argparse
from contextlib import ExitStack
import importlib.util
from pathlib import Path
import subprocess
import sys
import tempfile
import unittest
from unittest.mock import patch


SPEC = importlib.util.spec_from_file_location('windows_configure', Path(__file__).resolve().parents[1] / 'configure.py')
configure = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(configure)


class FrontendOriginTests(unittest.TestCase):
    def test_accepts_browser_origins_and_normalizes_authority(self):
        cases = {
            'http://localhost:3000': 'http://localhost:3000',
            'http://192.168.1.20:5173': 'http://192.168.1.20:5173',
            'https://chat.example.com': 'https://chat.example.com',
            'https://CHAT.example.com:443': 'https://chat.example.com',
            'http://localhost:80': 'http://localhost',
            'http://localhost:03000': 'http://localhost:3000',
            'https://[::1]:3000': 'https://[::1]:3000',
            'https://[0:0:0:0:0:0:0:1]:3000': 'https://[::1]:3000',
        }
        for value, expected in cases.items():
            with self.subTest(value=value):
                self.assertEqual(expected, configure.frontend_origin(value))

    def test_rejects_non_origin_or_malformed_values(self):
        values = (
            '', 'localhost:3000', '//localhost:3000', 'ftp://localhost:3000',
            'http://localhost:3000/', 'http://localhost:3000/app',
            'http://localhost:3000?view=chat', 'http://localhost:3000?',
            'http://localhost:3000#chat', 'http://localhost:3000#',
            'http://user:password@localhost:3000', 'http://@localhost:3000',
            ' http://localhost:3000', 'http://local host:3000',
            'http://localhost:3000\n', 'http://local\thost:3000',
            'http://localhost:3000' + chr(92) + 'app', 'http://%6cocalhost:3000',
            'http://localhost:0', 'http://localhost:65536', 'http://localhost:abc',
            'http://localhost:', 'http://:3000', 'http://[::1', 'http://[::1]junk',
            'http://127.0.0.999', 'http://01.02.03.04',
            'http://*.example.com', 'http://.example.com', 'http://chat..example.com',
        )
        for value in values:
            with self.subTest(value=value):
                with self.assertRaises(argparse.ArgumentTypeError):
                    configure.frontend_origin(value)


class ConfigurationContractTests(unittest.TestCase):
    def setUp(self):
        self.stack = ExitStack()
        self.addCleanup(self.stack.close)
        root = Path(self.stack.enter_context(tempfile.TemporaryDirectory()))
        self.projects = {}
        for name in ('Gateway', 'Auth', 'Chat', 'File'):
            project = root / name / (name + '.csproj')
            project.parent.mkdir()
            project.touch()
            self.projects[name] = project
        self.stack.enter_context(patch.object(configure, 'PROJECTS', self.projects))
        self.stack.enter_context(patch.object(configure, 'STATE', root / 'state'))
        self.stack.enter_context(patch.object(configure, 'SECRET', root / 'state' / 'secrets'))
        self.stack.enter_context(patch.object(configure.os, 'umask'))
        self.stack.enter_context(patch('builtins.print'))
        self.keys = self.stack.enter_context(patch.object(configure, 'configure_keys'))
        self.run = self.stack.enter_context(patch.object(configure.subprocess, 'run'))
        self.settings = self.stack.enter_context(patch.object(configure, 'user_settings'))
        self.stack.enter_context(patch.object(configure, 'write'))
        self.stack.enter_context(patch.object(configure, 'get', side_effect=lambda name: 'test-' + name))

    def invoke(self, *arguments):
        with patch.object(sys, 'argv', ['configure.py', '--ip', '192.168.1.20', *arguments]):
            configure.main()
        return {call.args[0]: call.args[1] for call in self.settings.call_args_list}

    def test_custom_frontend_origin_reaches_all_browser_services(self):
        configs = self.invoke('--frontend-origin', 'https://frontend.example.com:5173', '--rag', '/test/real-rag')
        for name in ('Gateway', 'Chat', 'File'):
            with self.subTest(service=name):
                self.assertEqual('https://frontend.example.com:5173', configs[name][name + ':AllowedOrigins:0'])
                self.assertEqual('test-auth_public_key', configs[name][name + ':Jwt:PublicKeyPem'])
                self.assertNotIn(name + ':Jwt:PrivateKeyPem', configs[name])
        self.assertEqual('test-auth_signing_key', configs['Auth']['Auth:Jwt:PrivateKeyPem'])
        for name, config in configs.items():
            self.assertEqual('cra-auth', config[name + ':Jwt:Issuer'])
            self.assertEqual('cra-services', config[name + ':Jwt:Audience'])
            self.assertEqual('auth-signing-key-1', config[name + ':Jwt:KeyId'])
        self.assertEqual(str(Path('/test/real-rag').resolve()), configs['Chat']['Chat:Rag:Python:RagRoot'])
        self.assertEqual(sys.executable, configs['Chat']['Chat:Rag:Python:PythonExecutable'])
        self.assertEqual('Python', configs['Chat']['Chat:Rag:Mode'])

    def test_default_keeps_existing_origin_and_disables_unconfigured_sms(self):
        configs = self.invoke()
        for name in ('Gateway', 'Chat', 'File'):
            self.assertEqual('http://localhost:3000', configs[name][name + ':AllowedOrigins:0'])
        self.assertEqual('https://sms.invalid', configs['Auth']['Auth:Sms:BaseUrl'])
        self.assertEqual(1, configs['Auth']['Auth:Sms:TemplateId'])

    def test_invalid_origin_fails_before_keys_or_configuration_are_changed(self):
        with patch.object(sys, 'stderr'):
            with self.assertRaises(SystemExit) as error:
                self.invoke('--frontend-origin', 'http://localhost:3000/app')
        self.assertEqual(2, error.exception.code)
        self.run.assert_not_called()
        self.keys.assert_not_called()
        self.settings.assert_not_called()

    def test_rag_prerequisite_failure_is_actionable_and_preserves_settings(self):
        for failure in (subprocess.CalledProcessError(1, ['python', 'rag_bridge.py']), OSError('unavailable')):
            with self.subTest(failure=type(failure).__name__):
                self.run.side_effect = failure
                with self.assertRaisesRegex(SystemExit, 'RAG prerequisite check failed.*requirements.lock'):
                    self.invoke('--rag', '/test/real-rag')
                self.keys.assert_not_called()
                self.settings.assert_not_called()


if __name__ == '__main__':
    unittest.main()
