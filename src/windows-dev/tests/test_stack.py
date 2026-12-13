"""Regression checks for the Windows dependency and migration launcher."""
import importlib.util
import os
from pathlib import Path
import tempfile
import unittest
from unittest.mock import patch


SPEC = importlib.util.spec_from_file_location('windows_stack', Path(__file__).resolve().parents[1] / 'stack.py')
stack = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(stack)


class StackTests(unittest.TestCase):
    def test_local_sdk_works_when_dotnet_is_not_on_path(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            executable = root / '.dotnet' / ('dotnet.exe' if os.name == 'nt' else 'dotnet')
            executable.parent.mkdir()
            executable.touch()
            with patch.object(stack, 'ROOT', root), patch.dict(os.environ, {}, clear=True):
                command, env = stack.dotnet_environment()
            self.assertEqual(command, str(executable.resolve()))
            self.assertEqual(env['DOTNET_ROOT'], str(executable.parent.resolve()))
            self.assertEqual(env['DOTNET_HOST_PATH'], command)
            self.assertEqual(env['PATH'].split(os.pathsep)[0], env['DOTNET_ROOT'])

    def test_invalid_explicit_sdk_is_reported_without_using_another_installation(self):
        with patch.dict(os.environ, {'DOTNET_COMMAND': 'missing-custom-sdk'}, clear=True), \
                patch.object(stack.shutil, 'which', return_value=None):
            with self.assertRaisesRegex(SystemExit, 'SDK pinned in global.json'):
                stack.dotnet_environment()

    def test_migrations_use_selected_sdk_and_ef_runtime(self):
        with tempfile.TemporaryDirectory() as directory:
            state = Path(directory)
            secrets = state / 'secrets'
            secrets.mkdir()
            for database in ('auth', 'chat', 'files'):
                (secrets / (database + '_db_password')).write_text('test-only')
            environment = {'DOTNET_ROOT': str(state / 'sdk')}
            with patch.object(stack, 'STATE', state), patch.object(stack, 'SECRET', secrets), \
                    patch.object(stack, 'dotnet_environment', return_value=('selected-dotnet', environment)), \
                    patch.object(stack, 'run') as run:
                stack.migrate()
            commands = run.call_args_list
            self.assertEqual(len(commands), 7)
            self.assertEqual(commands[0].args[:4], ('selected-dotnet', 'tool', 'install', 'dotnet-ef'))
            for index, name in enumerate(('Auth', 'Chat', 'File')):
                build, migration = commands[1 + index * 2:3 + index * 2]
                self.assertEqual(build.args[:3], ('selected-dotnet', 'build', f'src/CRA.{name}Service/Infrastructure'))
                self.assertEqual(migration.kwargs['env']['DOTNET_ROOT'], environment['DOTNET_ROOT'])
                self.assertIn('Port=55432;', migration.kwargs['env']['ConnectionStrings__' + name + 'Database'])

    def test_status_stop_and_logs_remain_available_without_secrets(self):
        with tempfile.TemporaryDirectory() as directory:
            with patch.object(stack, 'SECRET', Path(directory) / 'missing'), patch.object(stack, 'compose') as compose:
                for action in ('status', 'stop', 'logs'):
                    with self.subTest(action=action), patch('sys.argv', ['stack.py', action]):
                        stack.main()
                self.assertEqual(compose.call_args_list[0].args, ('ps', '-a'))
                self.assertEqual(compose.call_args_list[1].args[0], 'stop')
                self.assertEqual(compose.call_args_list[2].args[0], 'logs')

    def test_up_requires_configuration_before_docker_runs(self):
        with tempfile.TemporaryDirectory() as directory, patch.object(stack, 'SECRET', Path(directory) / 'missing'), \
                patch.object(stack, 'compose') as compose, patch('sys.argv', ['stack.py', 'up']):
            with self.assertRaisesRegex(SystemExit, 'Run configure.py first'):
                stack.main()
            compose.assert_not_called()


if __name__ == '__main__':
    unittest.main()
