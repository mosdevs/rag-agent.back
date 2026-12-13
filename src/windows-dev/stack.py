"""Start or stop just the local dependencies for the Visual Studio workflow."""
import argparse
import os
from pathlib import Path
import shutil
import subprocess

HERE = Path(__file__).resolve().parent
SRC = HERE.parent
ROOT = SRC.parent
STATE = SRC / '.docker' / 'windows-vs'
SECRET = STATE / 'secrets'
SERVICES = ['postgres', 'mongodb', 'rabbitmq', 'clamav']


def run(*command, env=None):
    subprocess.run(command, check=True, cwd=ROOT, env=env)


def compose(*args):
    env = dict(os.environ, CRA_SECRET_DIRECTORY=SECRET.as_posix())
    run('docker', 'compose', '-p', 'cra-windows-vs', '-f', 'src/docker/compose.yml',
        '-f', 'src/windows-dev/compose.vs.yml', *args, env=env)


def dotnet_environment():
    env = dict(os.environ, DOTNET_ROLL_FORWARD='Major')
    configured = env.get('DOTNET_COMMAND')
    local = ROOT / '.dotnet' / ('dotnet.exe' if os.name == 'nt' else 'dotnet')
    command = shutil.which(configured) if configured else str(local) if local.is_file() else shutil.which('dotnet')
    if not command:
        raise SystemExit('Install the SDK pinned in global.json, or set DOTNET_COMMAND to its dotnet executable.')
    executable = Path(command).resolve()
    env['DOTNET_ROOT'] = str(executable.parent)
    env['DOTNET_HOST_PATH'] = str(executable)
    env['PATH'] = str(executable.parent) + os.pathsep + env.get('PATH', '')
    return str(executable), env


def migrate():
    dotnet, env = dotnet_environment()
    tools = STATE / 'tools'
    ef = tools / ('dotnet-ef.exe' if os.name == 'nt' else 'dotnet-ef')
    if not ef.exists():
        run(dotnet, 'tool', 'install', 'dotnet-ef', '--version', '9.0.3', '--tool-path', str(tools), env=env)
    for name, db in (('Auth', 'auth'), ('Chat', 'chat'), ('File', 'files')):
        project = f'src/CRA.{name}Service/Infrastructure'
        password = (SECRET / (db + '_db_password')).read_text().strip()
        connection = f'Host=127.0.0.1;Port=55432;Database=cra_{db};Username=cra_{db};Password={password}'
        print('Applying local migrations for', name, flush=True)
        run(dotnet, 'build', project, '-m:1', env=env)
        run(str(ef), 'database', 'update', '--no-build', '--project', project, '--startup-project', project,
            env={**env, 'ConnectionStrings__' + name + 'Database': connection})


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('action', choices=('up', 'migrate', 'status', 'stop', 'logs'))
    action = parser.parse_args().action
    if action in ('up', 'migrate') and not (SECRET / 'auth_db_password').is_file():
        raise SystemExit('Run configure.py first. Preserve the original secrets for existing Docker volumes.')
    if action == 'up':
        # Windows checkouts can use CRLF. Leave the tracked files untouched.
        for relative in ('postgres/init.sh', 'mongodb/entrypoint.sh', 'mongodb/init-replica.js', 'clamav/clamd.conf'):
            source = SRC / 'docker' / relative
            dest = STATE / 'bootstrap' / source.name
            dest.parent.mkdir(parents=True, exist_ok=True)
            dest.write_bytes(source.read_bytes().replace(b'\r\n', b'\n'))
            if os.name == 'posix':
                dest.chmod(0o755 if dest.suffix == '.sh' else 0o644)
        compose('config', '--quiet')
        compose('up', '-d', *SERVICES, 'mongo-init')
        compose('wait', 'mongo-init')
        compose('up', '-d', '--wait', '--wait-timeout', '600', *SERVICES)
        compose('ps', '-a')
    elif action == 'migrate':
        migrate()
    elif action == 'status':
        compose('ps', '-a')
    elif action == 'logs':
        compose('logs', '--tail', '60', *SERVICES, 'mongo-init')
    else:
        compose('stop', *SERVICES, 'mongo-init')


if __name__ == '__main__':
    main()
