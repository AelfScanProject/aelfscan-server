#!/usr/bin/env python3
"""Run ES acceptance on an internal Docker network with random disposable credentials."""
import argparse
import base64
from datetime import datetime, timezone
import hashlib
import json
from pathlib import Path
import secrets
import shutil
import signal
import subprocess
import tempfile

HERE = Path(__file__).resolve().parent
REPO = HERE.parents[1]
parser = argparse.ArgumentParser()
parser.add_argument('--publish', required=True, type=Path, help='Published Smoke directory')
parser.add_argument('--output', required=True, type=Path, help='New evidence directory')
args = parser.parse_args()
args.publish = args.publish.resolve()
args.output = args.output.resolve()
if not (args.publish / 'AElfScanServer.Elasticsearch.Smoke.dll').is_file():
    parser.error('Publish the Smoke project first')
args.output.mkdir(parents=True, exist_ok=False)
run_id = 'scan-es8-' + secrets.token_hex(5)
root = Path(tempfile.mkdtemp(prefix=run_id + '-'))
root.chmod(0o700)
certs = root / 'certs'
certs.mkdir()
secret_dir = root / 'secrets'
secret_dir.mkdir()
containers = []
secret_values = []
network_created = False
ES_IMAGE = 'docker.elastic.co/elasticsearch/elasticsearch:8.17.10'
RUNTIME_IMAGE = 'mcr.microsoft.com/dotnet/aspnet:8.0'
CONTROL_IMAGE = 'python:3.11-slim'


def redact(value):
    for secret in secret_values:
        value = value.replace(secret, '[REDACTED]')
    return value


def command(*parts, check=True, timeout=240):
    result = subprocess.run(list(map(str, parts)), text=True, stdout=subprocess.PIPE,
                            stderr=subprocess.STDOUT, timeout=timeout)
    if check and result.returncode:
        raise RuntimeError(redact(f'{parts[0]} failed ({result.returncode}):\n' + result.stdout[-4000:]))
    return result.stdout


def docker(*parts, **kwargs):
    return command('docker', *parts, **kwargs)


def note(value):
    value = redact(value)
    print(value, flush=True)
    with (args.output / 'summary.txt').open('a') as output:
        output.write(value + '\n')


def abort(signum, frame):
    raise SystemExit(128 + signum)


signal.signal(signal.SIGTERM, abort)
try:
    paths = command('git', '-C', REPO, 'ls-files', '--cached', '--others', '--exclude-standard', '-z').split('\0')
    manifest = {
        'timeUtc': datetime.now(timezone.utc).isoformat(),
        'sourceHead': command('git', '-C', REPO, 'rev-parse', 'HEAD').strip(),
        'sourceStatus': command('git', '-C', REPO, 'status', '--short'),
        'sourceFileSha256': {p: hashlib.sha256((REPO / p).read_bytes()).hexdigest()
                             for p in sorted(set(paths)) if p and (REPO / p).is_file()},
        'artifactSha256': {p.name: hashlib.sha256(p.read_bytes()).hexdigest()
                          for p in sorted(args.publish.glob('*.dll'))},
        'images': {image: docker('image', 'inspect', image, '--format', '{{json .RepoDigests}}').strip()
                   for image in [ES_IMAGE, RUNTIME_IMAGE, CONTROL_IMAGE]},
        'scope': 'Formal ES module/repositories + actual Worker index methods; not full production Hosts',
    }
    (args.output / 'manifest.json').write_text(json.dumps(manifest, indent=2))
    for key, username in [('admin-password', 'elastic'), ('app-password', 'scan-app')]:
        password = secrets.token_urlsafe(32)
        secret_values.extend([password, base64.b64encode((username + ':' + password).encode()).decode()])
        (secret_dir / key).write_text(password)
        (secret_dir / key).chmod(0o600)
    (root / 'admin.env').write_text('ELASTIC_PASSWORD=' + (secret_dir / 'admin-password').read_text() + '\n')
    (root / 'admin.env').chmod(0o600)
    command('openssl', 'req', '-x509', '-newkey', 'rsa:2048', '-nodes', '-keyout', root / 'ca.key',
            '-out', certs / 'ca.crt', '-days', '1', '-subj', '/CN=Scan isolated test CA')
    command('openssl', 'req', '-newkey', 'rsa:2048', '-nodes', '-keyout', certs / 'server.key',
            '-out', root / 'server.csr', '-subj', '/CN=scan-es')
    (root / 'extensions').write_text('subjectAltName=DNS:scan-es\nextendedKeyUsage=serverAuth\n')
    command('openssl', 'x509', '-req', '-in', root / 'server.csr', '-CA', certs / 'ca.crt',
            '-CAkey', root / 'ca.key', '-CAcreateserial', '-out', certs / 'server.crt',
            '-days', '1', '-extfile', root / 'extensions')
    (certs / 'server.key').chmod(0o644)  # Disposable ES uid can read; parent temp directory remains 0700.
    docker('network', 'create', '--internal', run_id)
    network_created = True
    es_name = run_id + '-es'
    containers.append(es_name)
    docker('run', '-d', '--name', es_name, '--network', run_id, '--network-alias', 'scan-es',
           '--network-alias', 'wrong-scan-es', '--memory', '2g', '--cpus', '2',
           '-v', f'{certs}:/usr/share/elasticsearch/config/test-certs:ro',
           '--env-file', root / 'admin.env', '-e', 'discovery.type=single-node',
           '-e', 'xpack.security.enabled=true', '-e', 'xpack.security.http.ssl.enabled=true',
           '-e', 'xpack.security.http.ssl.key=test-certs/server.key',
           '-e', 'xpack.security.http.ssl.certificate=test-certs/server.crt', '-e', 'xpack.ml.enabled=false',
           '-e', 'ES_JAVA_OPTS=-Xms512m -Xmx512m -XX:ActiveProcessorCount=2', ES_IMAGE)
    control_name = run_id + '-control'
    containers.append(control_name)
    note(docker('run', '--rm', '--name', control_name, '--network', run_id,
                '-v', f'{HERE}:/tools:ro', '-v', f'{certs}:/certs:ro',
                '-v', f'{secret_dir}:/run/scan-secrets:ro', CONTROL_IMAGE,
                'python', '/tools/control.py').strip())
    for mode in ['crud', 'tls-untrusted', 'tls-hostname']:
        name = run_id + '-' + mode
        containers.append(name)
        trust = '' if mode == 'tls-untrusted' else (
            'cp /certs/ca.crt /usr/local/share/ca-certificates/scan-test.crt && '
            'update-ca-certificates >/dev/null 2>&1 && ')
        result = docker('run', '--rm', '--name', name, '--network', run_id, '--memory', '768m',
                        '-e', 'DOTNET_PROCESSOR_COUNT=2', '-v', f'{args.publish}:/app:ro',
                        '-v', f'{certs}:/certs:ro', '-v', f'{secret_dir}:/run/scan-secrets:ro',
                        RUNTIME_IMAGE, 'sh', '-c', trust +
                        'exec dotnet /app/AElfScanServer.Elasticsearch.Smoke.dll ' + mode)
        (args.output / (mode + '.log')).write_text(redact(result))
        note(result.strip())
    note('PASS: isolated ES acceptance completed; production services were not contacted')
finally:
    failures = []
    for name in reversed(containers):
        try:
            docker('rm', '-f', name, check=False, timeout=30)
        except Exception:
            failures.append('container-removal:' + name)
    if network_created:
        try:
            docker('network', 'rm', run_id, check=False, timeout=30)
        except Exception:
            failures.append('network-removal')
    try:
        remaining = set(docker('container', 'ls', '-a', '--format', '{{.Names}}', timeout=20).splitlines())
        failures.extend(set(containers) & remaining)
        networks = set(docker('network', 'ls', '--format', '{{.Name}}', timeout=20).splitlines())
        if run_id in networks:
            failures.append(run_id)
    except Exception:
        failures.append('resource-inventory-unavailable')
    shutil.rmtree(root)
    if root.exists():
        failures.append('temporary-secrets')
    if failures:
        note('FAIL: cleanup could not be verified: ' + ', '.join(failures))
        raise RuntimeError('Isolated resource cleanup failed')
    note('PASS: all test containers, network and temporary secrets removed and absence verified')
