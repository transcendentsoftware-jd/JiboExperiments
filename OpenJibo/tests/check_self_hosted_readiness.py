"""Retain a synthetic setup packet, or check the actual disposable CI runtime wire contract."""
import argparse
import hashlib
import json
from pathlib import Path
import platform
import re
import shutil
import subprocess
import sys

sys.path.insert(0,str(Path(__file__).resolve().parent))
import test_self_hosted_readiness as fixture
Q=fixture.Q


def verify_transferred_target(root, report):
    received = root / 'received-packet'
    received.mkdir(mode=0o700)
    for name in ('readiness.json', 'target.json'):
        shutil.copyfile(root / 'packet' / name, received / name)
    report_sha = Q.sha(Q.canonical(report))
    result = subprocess.run([sys.executable, '-I', '-B', str(Path(Q.__file__)),
                             '--verify-target', str(received), report_sha],
                            capture_output=True, check=True, timeout=15)
    assert json.loads(result.stdout) == dict(targetVerified=True, reportSha256=report_sha,
                                            targetSha256=report['targetSha256'], readyForApply=False)
    (root / 'target-verification.json').write_bytes(result.stdout)
    return received / 'target.json'


def check_automod_plan(planner, root, report, verified_target):
    inventory = root / 'synthetic-inventory.json'
    plan_path = root / 'automod-plan.json'
    inventory.write_text(json.dumps({
        'schema': 'openjibo.conversion-inventory.v1',
        'deviceFingerprintSha256': hashlib.sha256(b'synthetic CI fixture').hexdigest(),
        'releaseFamily': 'unknown',
        'observedAtUtc': '2026-01-01T00:00:00Z',
        'auditEvidenceSha256': hashlib.sha256(b'no physical audit').hexdigest(),
        'backups': [],
    }), encoding='utf-8')
    subprocess.run([sys.executable, '-I', '-B', str(planner), '--inventory', str(inventory),
                    '--target', str(verified_target), '--output', str(plan_path)],
                   capture_output=True, check=True, timeout=15)
    plan = json.loads(plan_path.read_bytes())
    assert plan['target'] == json.loads(verified_target.read_bytes())
    assert plan['targetSha256'] == report['targetCanonicalSha256']
    assert not any(plan[field] for field in (
        'providerOnboardingRequired', 'managedMembershipRequiredForIsolatedMode', 'executionSupported',
        'readyForApply', 'deviceWritesPerformed', 'networkRequestsPerformed', 'recoveryBytesVerified',
        'cloudOwnershipVerified', 'robotCompatibilityVerified'))
    assert set(plan['preparationBlockers']) == {
        'unknown-device-release-needs-audit', 'calibration-recovery-evidence-missing',
        'affected-storage-recovery-evidence-missing'}
    combined = root / 'automod-combined-plan.json'
    subprocess.run([sys.executable, '-I', '-B', str(Path(Q.__file__)), '--plan-target', str(verified_target.parent),
                    Q.sha(Q.canonical(report)), '--automod-planner', str(planner), '--inventory', str(inventory),
                    '--output', str(combined)], capture_output=True, check=True, timeout=20)
    assert combined.read_bytes() == plan_path.read_bytes()


def main():
    parser=argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--output',required=True,type=Path)
    parser.add_argument('--source-revision',required=True)
    parser.add_argument('--live-origin')
    parser.add_argument('--target-origin', help='Match the disposable runtime probe to its non-loopback target')
    parser.add_argument('--automod-planner', type=Path)
    args=parser.parse_args()
    assert re.fullmatch('[0-9a-f]{40}',args.source_revision)
    if args.target_origin and args.target_origin != args.live_origin:
        parser.error('--target-origin must match --live-origin')
    root=args.output.resolve(); root.mkdir(exist_ok=False)
    kwargs=(dict(probe_origin=args.live_origin) if args.live_origin else
            dict(host=lambda **_:fixture.host(platform.system(),platform.machine()),
                 request=lambda *_:dict(status='ok',profile=fixture.profile())))
    report=Q.build(args.target_origin or 'http://192.168.50.20:8080','http://hub.local:8080',root/'packet',True,**kwargs)
    assert report['runtime']['status']=='ok' and report['runtime']['profile']['persistentStorageConfigured']
    assert report['targetExported'] is (args.live_origin is None or args.target_origin is not None)
    assert not any(report[field] for field in ('readyForApply','databaseConnectivityVerified','restartPersistenceVerified',
                                               'restoreVerified','robotProtocolVerified','oobeDeploymentVerified','repeatDeploymentVerified'))
    for item in report['files']:
        assert Q.sha((root/'packet'/item['file']).read_bytes())==item['sha256']
    verified_target = verify_transferred_target(root, report) if report['targetExported'] else None
    if args.automod_planner:
        assert verified_target is not None, 'AutoMod requires a verified target'
        planner = args.automod_planner.resolve(strict=True)
        check_automod_plan(planner, root, report, verified_target)
    sources=root/'reviewed-source'; sources.mkdir()
    for name in ('prepare-self-hosted-readiness.py','inspect-openjibo-host.py'):
        shutil.copyfile(Path(Q.__file__).with_name(name),sources/name)
    cloud=Path(__file__).parents[1]
    for name in ('Program.cs','Hosting/SelfHostedConfigurationProfile.cs'):
        source=cloud/'src/Jibo.Cloud/dotnet/src/Jibo.Cloud.Api'/name
        shutil.copyfile(source,sources/Path(name).name)
    shutil.copyfile(Path(__file__),sources/'check_self_hosted_readiness.py')
    proof=dict(schema='openjibo.self-hosted-readiness-check.v1',sourceRevision=args.source_revision,
               liveDisposableRuntimeObserved=bool(args.live_origin),syntheticHostAndRuntime=not bool(args.live_origin),
               targetContractChecked=report['targetExported'],apiOriginMatchesProbe=report['apiOriginMatchesProbe'],
               autoModPlanChecked=bool(args.automod_planner), targetTransferVerified=verified_target is not None,
               readyForApply=False,robotAcceptanceVerified=False,
               files=[dict(file=p.relative_to(root).as_posix(),sizeBytes=p.stat().st_size,sha256=hashlib.sha256(p.read_bytes()).hexdigest())
                      for p in sorted(root.rglob('*')) if p.is_file()])
    if args.automod_planner:
        proof['autoModPlannerSha256'] = Q.sha(planner.read_bytes())
    (root/'proof.json').write_text(json.dumps(proof,indent=2)+'\n',encoding='utf-8')
    print('Self-hosted readiness packet passed: configuration wire contract, target export boundary and false robot/readiness acceptance flags.')


if __name__=='__main__': main()
