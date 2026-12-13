"""Prepare per-developer configuration for the Windows Visual Studio walkthrough."""
import argparse
import base64
import getpass
import hashlib
import ipaddress
import json
import os
from pathlib import Path
import re
import secrets
import shutil
import subprocess
import sys
from urllib.parse import urlsplit
import xml.etree.ElementTree as ET

HERE = Path(__file__).resolve().parent
SRC = HERE.parent
ROOT = SRC.parent
STATE = SRC / '.docker' / 'windows-vs'
SECRET = STATE / 'secrets'
ORIGIN = 'http://localhost:3000'
PROJECTS = {'Gateway': SRC / 'CRA.ApiGateway' / 'CRA.ApiGateway.csproj'}
for name in ('Auth', 'Chat', 'File'):
    PROJECTS[name] = SRC / f'CRA.{name}Service' / 'Api' / f'CRA.{name}Service.Api.csproj'


def check(condition, message):
    if not condition:
        raise SystemExit(message)


def frontend_origin(value):
    message = ('Supply an http:// or https:// frontend origin, such as http://localhost:3000, '
               'without credentials, a path, query, fragment or trailing slash.')
    try:
        parts = urlsplit(value)
        host, port = parts.hostname, parts.port
        if not host:
            raise ValueError()
        try:
            address = ipaddress.ip_address(host)
        except ValueError:
            labels = host.rstrip('.').split('.')
            if re.fullmatch(r'[0-9.]+', host) or len(host) > 253 or not all(
                    re.fullmatch(r'[a-zA-Z0-9](?:[a-zA-Z0-9-]{0,61}[a-zA-Z0-9])?', label) for label in labels):
                raise ValueError()
            canonical_host = host.lower()
        else:
            canonical_host = address.compressed
        authority_pattern = r'\[[0-9a-fA-F:.]+\](?::[0-9]+)?' if ':' in host else r'[^:]+(?::[0-9]+)?'
        if (parts.scheme not in ('http', 'https') or parts.username is not None or parts.password is not None
                or value != parts.scheme + '://' + parts.netloc or chr(92) in value or '%' in parts.netloc
                or re.fullmatch(authority_pattern, parts.netloc) is None
                or any(character.isspace() or ord(character) < 32 or ord(character) == 127 for character in value)
                or port == 0 or parts.netloc.endswith(':')):
            raise ValueError()
    except ValueError:
        raise argparse.ArgumentTypeError(message) from None
    authority = '[' + canonical_host + ']' if ':' in host else canonical_host
    if port is not None and port != {'http': 80, 'https': 443}[parts.scheme]:
        authority += ':' + str(port)
    return parts.scheme + '://' + authority


def write(path, value):
    path.parent.mkdir(parents=True, exist_ok=True)
    with path.open('w', encoding='utf-8', newline='\n') as out:
        out.write(value)


def get(name):
    return (SECRET / name).read_text(encoding='utf-8').strip()


def openssl(*args):
    tool = shutil.which('openssl')
    if not tool:
        tool = Path(os.environ.get('ProgramFiles', 'C:/Program Files')) / 'Git/usr/bin/openssl.exe'
    check(Path(tool).is_file(), 'Install Git for Windows with OpenSSL or put openssl.exe on PATH.')
    subprocess.run([str(tool), *map(str, args)], check=True, cwd=STATE)


def configure_keys(ip, renew):
    if not SECRET.exists():
        SECRET.mkdir(parents=True)
        for name in ('postgres_admin_password', 'auth_db_password', 'chat_db_password',
                     'files_db_password', 'mongo_admin_password', 'chat_mongo_password',
                     'file_mongo_password', 'rabbitmq_password', 'redis_password', 'gateway_tls_password'):
            write(SECRET / name, secrets.token_hex(32) + '\n')
        for name in ('mongo_replica_key', 'phone_hash_key', 'otp_hash_key'):
            write(SECRET / name, base64.b64encode(secrets.token_bytes(48)).decode() + '\n')
        write(SECRET / 'sms_api_key', 'local-unconfigured')
    for name in ('postgres_admin_password', 'auth_db_password', 'chat_db_password', 'files_db_password',
                 'mongo_admin_password', 'chat_mongo_password', 'file_mongo_password', 'rabbitmq_password',
                 'redis_password', 'gateway_tls_password', 'phone_hash_key', 'otp_hash_key', 'mongo_replica_key'):
        check((SECRET / name).is_file() and get(name), f'Missing {name}. Restore your existing secret directory.')
    if os.name == 'posix':
        # Non-root container users need read access to individual bind mounts.
        SECRET.chmod(0o700)
        for item in SECRET.iterdir():
            if item.name.endswith('_password') or item.name == 'mongo_replica_key':
                item.chmod(0o444)
    signing = SECRET / 'auth_signing_key'
    if not signing.exists():
        check(not (SECRET / 'auth_public_key').exists(), 'Restore the original signing key.')
        openssl('genrsa', '-out', signing, '3072')
    openssl('pkey', '-in', signing, '-pubout', '-out', SECRET / 'auth_public_key')
    public = STATE / 'gateway.cer'
    marker = STATE / 'address.txt'
    pfx = SECRET / 'gateway_tls.pfx'
    if renew or not public.exists() or not pfx.exists() or not marker.exists() or marker.read_text().strip() != ip:
        key, cert = SECRET / 'gateway.key', STATE / 'gateway.pem'
        openssl('genrsa', '-out', key, '3072')
        openssl('req', '-new', '-x509', '-sha256', '-days', '30', '-key', key, '-out', cert,
                '-subj', '/CN=CRA local test gateway', '-addext', 'basicConstraints=critical,CA:FALSE',
                '-addext', 'extendedKeyUsage=serverAuth', '-addext', 'keyUsage=critical,digitalSignature,keyEncipherment',
                '-addext', 'subjectAltName=DNS:localhost,IP:127.0.0.1,IP:' + ip)
        openssl('pkcs12', '-export', '-inkey', key, '-in', cert, '-out', pfx,
                '-passout', 'file:' + str(SECRET / 'gateway_tls_password'))
        openssl('x509', '-in', cert, '-outform', 'DER', '-out', public)
        write(marker, ip)
    openssl('x509', '-inform', 'DER', '-in', public, '-checkend', '0', '-noout')
    print('Share only', public, '\nSHA256', hashlib.sha256(public.read_bytes()).hexdigest().upper())


def user_settings(name, config):
    project = PROJECTS[name]
    local = Path(str(project) + '.user')
    identifier = 'cra-wifi-' + hashlib.sha256(str(ROOT).encode()).hexdigest()[:12] + '-' + name
    if local.exists():
        doc = ET.parse(local)
        root = doc.getroot()
        check(root.tag == 'Project', f'Unexpected project format in {local}')
        existing = root.find('.//UserSecretsId')
        check(existing is None or existing.text == identifier, f'Existing user secrets ID in {local}. Use a clean checkout.')
    else:
        root = ET.Element('Project')
    if root.find('.//UserSecretsId') is None:
        if local.exists():
            backup = STATE / (local.name + '.original')
            if not backup.exists():
                shutil.copyfile(local, backup)
        ET.SubElement(ET.SubElement(root, 'PropertyGroup'), 'UserSecretsId').text = identifier
        write(local, ET.tostring(root, encoding='unicode'))
    base = Path(os.environ['APPDATA']) / 'Microsoft' / 'UserSecrets' if os.name == 'nt' else Path.home() / '.microsoft' / 'usersecrets'
    path = base / identifier / 'secrets.json'
    settings = json.loads(path.read_text(encoding='utf-8-sig')) if path.exists() else {}
    settings.update(config)
    write(path, json.dumps(settings, indent=2))
    print(name, 'local configuration:', path)


def main():
    os.umask(0o077)
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--ip', required=True, type=ipaddress.IPv4Address)
    parser.add_argument('--frontend-origin', type=frontend_origin, default=ORIGIN,
                        help='Exact browser origin allowed by Gateway, Chat and File (default: %(default)s)')
    parser.add_argument('--rag', type=Path, help='Real RAG checkout. Omit for controlled test mode.')
    parser.add_argument('--sms-template', type=int, help='Prompt privately for the matching SMS.ir key')
    parser.add_argument('--renew', action='store_true', help='Replace only the local gateway certificate')
    args = parser.parse_args()
    ip = str(args.ip)
    check(any(args.ip in ipaddress.ip_network(n) for n in ('10.0.0.0/8', '172.16.0.0/12', '192.168.0.0/16')),
          'Supply your private Wi-Fi IPv4 address.')
    check(all(p.exists() for p in PROJECTS.values()), 'Place windows-dev in the backend src directory.')
    bridge = SRC / 'CRA.RagService' / 'Bridge'
    rag = args.rag.resolve() if args.rag else bridge / 'tests' / 'fixtures' / 'rag'
    print('Checking', 'REAL RAG' if args.rag else 'CONTROLLED FIXTURE', rag, flush=True)
    try:
        subprocess.run([sys.executable, '-B', '-u', str(bridge / 'rag_bridge.py'), '--rag-root', str(rag), '--check'], check=True)
    except (OSError, subprocess.CalledProcessError):
        raise SystemExit('RAG prerequisite check failed. Run configure.py with the Python interpreter containing '
                         'the bridge requirements.lock dependencies. For --rag, configure the model environment '
                         "and build the separate RAG checkout's indexes first. See CRA.RagService/Bridge/README.md. "
                         'No local keys or service settings were changed.') from None
    configure_keys(ip, args.renew)
    template = STATE / 'template.txt'
    if args.sms_template is not None:
        check(args.sms_template > 0, 'Supply a positive SMS template ID.')
        key = getpass.getpass('SMS.ir development API key (input hidden): ').strip()
        check(key, 'An SMS key is required with --sms-template.')
        write(SECRET / 'sms_api_key', key)
        write(template, str(args.sms_template))
    jwt = {'Issuer': 'cra-auth', 'Audience': 'cra-services', 'KeyId': 'auth-signing-key-1'}
    for name in PROJECTS:
        cfg = {f'{name}:Jwt:{k}': v for k, v in jwt.items()}
        if name != 'Auth':
            cfg[name + ':Jwt:PublicKeyPem'] = get('auth_public_key')
            cfg[name + ':AllowedOrigins:0'] = args.frontend_origin
        if name != 'Gateway':
            db = {'Chat': 'chat', 'Auth': 'auth', 'File': 'files'}[name]
            cfg['ConnectionStrings:' + name + 'Database'] = (
                f'Host=127.0.0.1;Port=55432;Database=cra_{db};Username=cra_{db};Password=' + get(db + '_db_password'))
            cfg.update({'RabbitMq:Host': '127.0.0.1', 'RabbitMq:Username': 'cra', 'RabbitMq:Password': get('rabbitmq_password')})
            if name in ('Chat', 'File'):
                section = 'ChatMongo' if name == 'Chat' else 'FileStorage'
                pwd = get(name.lower() + '_mongo_password')
                cfg[section + ':ConnectionString'] = (f'mongodb://cra_{db}:{pwd}@127.0.0.1:27018/cra_{db}'
                    f'?authSource=cra_{db}&replicaSet=rs0&directConnection=true')
        if name == 'Auth':
            cfg.update({'Auth:Jwt:PrivateKeyPem': get('auth_signing_key'), 'Auth:Secrets:PhoneHashKey': get('phone_hash_key'),
                        'Auth:Secrets:OtpHashKey': get('otp_hash_key'), 'Auth:Sms:ApiKey': get('sms_api_key'),
                        'Auth:Sms:TemplateId': int(template.read_text()) if template.exists() else 1,
                        'Auth:Sms:BaseUrl': 'https://api.sms.ir' if template.exists() else 'https://sms.invalid'})
        elif name == 'Chat':
            cfg.update({'Chat:Rag:Mode': 'Python', 'Chat:Rag:Python:RagRoot': str(rag),
                        'Chat:Rag:Python:PythonExecutable': sys.executable})
        elif name == 'File':
            cfg['ClamAv:Endpoint'] = 'tcp://127.0.0.1:13310'
        elif name == 'Gateway':
            cfg.update({'AllowedHosts': 'localhost;127.0.0.1;' + ip,
                        'Kestrel:Endpoints:Wifi:Url': 'https://' + ip + ':8443',
                        'Kestrel:Endpoints:Loopback:Url': 'https://localhost:8443',
                        'Kestrel:Certificates:Default:Path': str(SECRET / 'gateway_tls.pfx'),
                        'Kestrel:Certificates:Default:Password': get('gateway_tls_password')})
            for service, port in [('auth', 7001), ('chat', 7202), ('files', 7203)]:
                cfg[f'ReverseProxy:Clusters:{service}:Destinations:d1:Address'] = f'https://localhost:{port}/'
            profile = PROJECTS[name].parent / 'Properties' / 'launchSettings.json'
            if not profile.exists():
                write(profile, json.dumps({'profiles': {'https': {'commandName': 'Project', 'launchBrowser': False,
                    'applicationUrl': 'https://localhost:8443', 'environmentVariables': {'ASPNETCORE_ENVIRONMENT': 'Development'}}}}, indent=2))
        user_settings(name, cfg)
    print('SMS:', 'configured' if template.exists() else 'disabled. Use --sms-template with your authorized template for login.')
    print('Frontend origin', args.frontend_origin, '  Gateway', 'https://' + ip + ':8443')


if __name__ == '__main__':
    main()
