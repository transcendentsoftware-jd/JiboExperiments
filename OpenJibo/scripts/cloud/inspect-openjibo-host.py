#!/usr/bin/env python3
"""Read-only host prerequisite check for the existing Compose starter."""
import argparse
from functools import partial
import json
import os
import platform
import re
import shutil
import subprocess


def probe(command, timeout, env=None):
    try:
        result = subprocess.run(command, stdout=subprocess.PIPE,
                                stderr=subprocess.DEVNULL, timeout=timeout,
                                check=False, shell=False, env=env)
    except subprocess.TimeoutExpired:
        return 'timeout', None
    except OSError:
        return 'unavailable', None
    if result.returncode != 0:
        return 'failed', None
    if len(result.stdout) > 8192:
        return 'invalid-response', None
    try:
        return 'ok', result.stdout.decode('utf-8').strip()
    except UnicodeError:
        return 'invalid-response', None


def inspect(timeout=5, system=None, machine=None, find=shutil.which, run=None,
            published_preview=False, native_arm64_source=False):
    system = system or platform.system()
    machine = machine or platform.machine()
    # Do not include paths, environment, CLI errors, config files or credentials.
    family = {'Windows': 'windows', 'Darwin': 'macos', 'Linux': 'linux'}.get(system, 'other')
    host_arch = {'x86_64': 'amd64', 'AMD64': 'amd64', 'aarch64': 'arm64',
                 'arm64': 'arm64'}.get(machine, 'other')
    checks = [{'name': 'host-os', 'status': 'ok' if family != 'other' else 'unsupported'}]
    if published_preview:
        supported = family in ('windows', 'linux') and host_arch == 'amd64'
        checks.append({'name': 'published-preview-host', 'status': 'ok' if supported else 'unsupported'})
    elif native_arm64_source:
        supported = family == 'linux' and host_arch == 'arm64'
        checks.append({'name': 'arm64-source-host', 'status': 'ok' if supported else 'unsupported'})
    docker = find('docker')
    checks.append({'name': 'docker-cli', 'status': 'ok' if docker else 'missing'})
    engine_os = engine_arch = None
    command = [docker] if docker else []
    if run is None:
        env = None
        if published_preview:
            env = {key: value for key, value in os.environ.items() if not key.startswith('DOCKER_')}
        run = partial(probe, env=env)
    if command and published_preview:
        status, endpoint = run(command + ['context', 'inspect', '--format', '{{.Endpoints.docker.Host}}'], timeout)
        prefix = 'npipe:////./pipe/' if system == 'Windows' else 'unix:///'
        if status == 'ok' and (not endpoint or not endpoint.lower().startswith(prefix)
                               or len(endpoint) <= len(prefix) or any(ord(char) < 32 for char in endpoint)):
            status = 'local-context-required'
        checks.append({'name': 'docker-local-context', 'status': status})
        command = command + ['--host', endpoint] if status == 'ok' else []
    if command:
        status, output = run(command + ['compose', 'version', '--short'], timeout)
        if status == 'ok':
            if published_preview:
                version = re.fullmatch(r'v?(\d+)\.(\d+)\.(\d+)(?:[-+].*)?', output or '')
                supported = version and tuple(map(int, version.groups())) >= (2, 24, 4)
            else:
                version = re.fullmatch(r'v?(\d+)\.(\d+)\.[0-9A-Za-z.+_-]+', output or '')
                supported = version and int(version[1]) >= 2
            status = 'ok' if supported else 'unsupported-version'
        checks.append({'name': 'compose-v2', 'status': status})
        status, output = run(command + ['version', '--format', '{{json .Server}}'], timeout)
        if status == 'ok':
            try:
                server = json.loads(output)
                engine_os, engine_arch = server['Os'], server['Arch']
                if engine_os not in ('linux', 'windows') or engine_arch not in ('amd64', 'arm64'):
                    raise ValueError()
            except (ValueError, KeyError, TypeError):
                status, engine_os, engine_arch = 'invalid-response', None, None
        checks.append({'name': 'docker-engine', 'status': status})
        if status == 'ok':
            checks.append({'name': 'linux-containers', 'status': 'ok' if engine_os == 'linux' else 'switch-required'})
            if native_arm64_source:
                checks.append({'name': 'arm64-source-engine', 'status': 'ok' if engine_arch == 'arm64' else 'unsupported'})
            else:
                checks.append({'name': 'preview-architecture', 'status': 'ok' if engine_arch == 'amd64' else 'unvalidated'})
    ready = all(check['status'] == 'ok' for check in checks)
    actions = []
    for check in checks:
        if check['status'] == 'ok':
            continue
        actions.append({
            'host-os': 'Use the documented Windows, macOS or Linux host path.',
            'published-preview-host': 'Use x86-64 Windows or Linux for the published preview, or see the source-build host matrix.',
            'arm64-source-host': 'Run this source preflight on a Linux ARM64 host.',
            'docker-cli': 'Install Docker with the Compose v2 plugin, then rerun this check.',
            'docker-local-context': 'Select a local Docker context on this computer and rerun this check.',
            'compose-v2': 'Use Docker Compose 2.24.4 or newer for the published preview.' if published_preview
            else 'Make docker compose version --short work with Compose v2 or later.',
            'docker-engine': 'Start the selected Docker engine and check its context/permissions; rerun this check.',
            'linux-containers': 'Select Linux containers in the Docker engine.',
            'preview-architecture': (
                'Use a Linux/amd64 engine for the published preview.' if published_preview
                else 'Rerun with --native-arm64-source.' if family == 'linux' and host_arch == 'arm64'
                else 'For an ARM64 source build, run --native-arm64-source on the Linux ARM64 host.'
            ),
            'arm64-source-engine': 'Select a Linux ARM64 Docker engine for the portable source build.',
        }[check['name']])
    return {'schema': 'openjibo.host-prerequisites.v1', 'hostOs': family,
            'hostArchitecture': host_arch, 'engineOs': engine_os, 'engineArchitecture': engine_arch,
            'checks': checks, 'prerequisitesPassed': ready, 'nextActions': actions,
            'installCertified': False, 'robotConversionVerified': False,
            'filesModified': False, 'containersStarted': False,
            'documentation': 'docs/platform-setup-guide.md'}


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--json', action='store_true', help='Print a redacted machine-readable report.')
    mode = parser.add_mutually_exclusive_group()
    mode.add_argument('--published-preview', action='store_true',
                      help='Check the published preview launcher host and Compose requirements.')
    mode.add_argument('--native-arm64-source', action='store_true',
                      help='Check Linux ARM64 host and Docker prerequisites for a portable source build.')
    parser.add_argument('--timeout', type=int, default=5, choices=range(1, 31), metavar='1-30',
                        help='Maximum seconds for each read-only Docker query (default: 5).')
    args = parser.parse_args()
    report = inspect(args.timeout, published_preview=args.published_preview,
                     native_arm64_source=args.native_arm64_source)
    if args.json:
        print(json.dumps(report, indent=2))
    else:
        print('Host prerequisites: ' + ('passed' if report['prerequisitesPassed'] else 'needs attention'))
        for check in report['checks']:
            print('  ' + check['name'] + ': ' + check['status'])
        for action in report['nextActions']:
            print('  Next: ' + action)
        print('Continue with docs/platform-setup-guide.md. This check does not certify an installation or robot conversion.')
    return 0 if report['prerequisitesPassed'] else 2


if __name__ == '__main__':
    raise SystemExit(main())
