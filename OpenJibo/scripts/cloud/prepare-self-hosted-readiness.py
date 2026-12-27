#!/usr/bin/env python3
"""Observe host/runtime configuration and export a self-hosted conversion target."""
import argparse
from datetime import datetime, timezone
import hashlib
import html
import importlib.util
import ipaddress
import json
import os
from pathlib import Path
import re
import socket
import ssl
import stat
import subprocess
import sys
import urllib.error
import urllib.parse
import urllib.request

spec=importlib.util.spec_from_file_location('host_check',Path(__file__).with_name('inspect-openjibo-host.py'))
H=importlib.util.module_from_spec(spec); spec.loader.exec_module(H)
LIMIT=8192
LAN4=tuple(ipaddress.ip_network(value) for value in ('10.0.0.0/8','172.16.0.0/12','192.168.0.0/16','169.254.0.0/16'))
LAN6=ipaddress.ip_network('fc00::/7')


def require(value):
    if not value: raise ValueError('self_hosted_readiness_refused')


def canonical(value): return json.dumps(value,sort_keys=True,separators=(',',':'),ensure_ascii=True).encode('ascii')
def sha(raw): return hashlib.sha256(raw).hexdigest()


def origin(value,allow_http,loopback=False):
    require(type(value) is str and 0<len(value)<=512 and value.isascii() and all(33<=ord(c)<=126 for c in value))
    require(not any(delimiter in value for delimiter in ('?', '#', '\\')))
    parsed=urllib.parse.urlsplit(value)
    require(parsed.scheme in ('http','https') and parsed.path in ('','/'))
    require(parsed.username is None and parsed.password is None and parsed.hostname)
    require(re.fullmatch(r'(?:\[[^\]]+\]|[^:\[\]]+)(?::[0-9]+)?',parsed.netloc))
    hostname=parsed.hostname.lower(); port=parsed.port
    require('%' not in hostname)
    require(port is None or 1<=port<=65535)
    try:
        address=ipaddress.ip_address(hostname)
    except ValueError:
        require(not parsed.netloc.startswith('[') and not re.fullmatch(r'[0-9.]+',hostname) and ':' not in hostname)
        labels=hostname.split('.')
        is_loopback=hostname=='localhost' or hostname.endswith('.localhost')
        require(not is_loopback or loopback)
        require(hostname=='localhost' or (len(labels)>1 and len(hostname)<=253 and
                all(re.fullmatch(r'[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?',label) for label in labels)))
        # Match AutoMod's conversion-target rule for IPv4-like DNS names.
        require(not re.fullmatch(r'[0-9]+|0x[0-9a-f]*',labels[-1]))
        local=is_loopback or hostname.endswith('.local')
    else:
        mapped=getattr(address,'ipv4_mapped',None)
        endpoint=mapped if mapped is not None else address
        require(not endpoint.is_unspecified and (not endpoint.is_loopback or loopback))
        local=endpoint.is_loopback or (any(address in net for net in LAN4) if address.version==4 else address in LAN6)
        hostname='['+address.compressed+']' if address.version==6 else address.compressed
    require(parsed.scheme!='http' or (allow_http and local))
    return parsed.scheme+'://'+hostname+(':'+str(port) if port and port!=(443 if parsed.scheme=='https' else 80) else '')


def parse(raw):
    require(type(raw) is bytes and 0<len(raw)<=LIMIT)
    def pairs(items):
        value={}
        for key,item in items: require(key not in value); value[key]=item
        return value
    value=json.loads(raw.decode('utf-8'),object_pairs_hook=pairs,parse_constant=lambda _:require(False))
    require(type(value) is dict and len(value)<=32)
    return value


def profile(value):
    expected={'schema','service','deploymentMode','stateBackend','personalMemoryBackend','persistentStorageConfigured',
              'tokenlessSingleRobotHubConfigured','configurationOnly','databaseConnectivityVerified','robotCompatibilityVerified','readyForApply'}
    require(type(value) is dict and set(value)==expected)
    require(value['schema']=='openjibo.self-hosted-configuration.v1' and value['service']=='OpenJibo Cloud Api')
    require(value['deploymentMode']=='self-hosted-isolated')
    require(value['stateBackend'] in ('postgresql','sqlite','other-or-unspecified') and value['personalMemoryBackend'] in ('postgresql','sqlite','other-or-unspecified'))
    for key in expected-{'schema','service','deploymentMode','stateBackend','personalMemoryBackend'}: require(type(value[key]) is bool)
    require(value['configurationOnly'] and not any(value[k] for k in ('databaseConnectivityVerified','robotCompatibilityVerified','readyForApply')))
    require(value['persistentStorageConfigured'] is (value['stateBackend']=='postgresql' and value['personalMemoryBackend']=='postgresql'))
    return value


class NoRedirect(urllib.request.HTTPRedirectHandler):
    def redirect_request(self,*args,**kwargs): return None


def fetch(origin_value,timeout):
    """Runs only in the supervised child: no redirects, proxy, credentials or raw output."""
    try:
        normalized=origin(origin_value,True,loopback=True)
        opener=urllib.request.build_opener(urllib.request.ProxyHandler({}),NoRedirect())
        request=urllib.request.Request(normalized+'/health/self-hosted',headers={'Accept':'application/json'},method='GET')
        with opener.open(request,timeout=timeout) as response:
            require(response.status==200 and response.headers.get_content_type()=='application/json')
            result=profile(parse(response.read(LIMIT+1)))
        return dict(status='ok',profile=result)
    except urllib.error.HTTPError: return dict(status='http-error',profile=None)
    except urllib.error.URLError as error:
        return dict(status='tls-error' if isinstance(error.reason,ssl.SSLError) else 'unavailable',profile=None)
    except (socket.timeout,TimeoutError): return dict(status='timeout',profile=None)
    except (ValueError,OSError,UnicodeError,TypeError,KeyError,RecursionError): return dict(status='invalid-response',profile=None)


def run_probe(option, origin_value, timeout):
    result = subprocess.run([sys.executable, '-I', '-B', str(Path(__file__).resolve()), option, origin_value, str(timeout)],
                            stdout=subprocess.PIPE, stderr=subprocess.DEVNULL, timeout=timeout, check=False, shell=False)
    require(result.returncode == 0)
    return parse(result.stdout)


def query(origin_value,timeout):
    try:
        value = run_probe('--_probe', origin_value, timeout)
        require(set(value)=={'status','profile'} and value['status'] in ('ok','http-error','tls-error','unavailable','timeout','invalid-response'))
        if value['status']=='ok': profile(value['profile'])
        else: require(value['profile'] is None)
        return value
    except subprocess.TimeoutExpired: return dict(status='timeout',profile=None)
    except (ValueError,OSError,UnicodeError,RecursionError): return dict(status='invalid-response',profile=None)


def probe_hub(origin_value, timeout):
    """Open the selected transport without sending application data."""
    try:
        endpoint = urllib.parse.urlsplit(origin(origin_value, True, loopback=True))
        https = endpoint.scheme == 'https'
        port = endpoint.port or (443 if https else 80)
        with socket.create_connection((endpoint.hostname, port), timeout=timeout) as connection:
            if https:
                with ssl.create_default_context().wrap_socket(connection, server_hostname=endpoint.hostname):
                    return 'tls-verified'
            return 'tcp-connected'
    except ssl.SSLError:
        return 'tls-error'
    except (socket.timeout, TimeoutError):
        return 'timeout'
    except OSError:
        return 'unavailable'
    except (ValueError, UnicodeError):
        return 'invalid-response'


def query_hub(origin_value, timeout):
    try:
        result = run_probe('--_probe-hub', origin_value, timeout)
        require(set(result) == {'status'})
        success = 'tls-verified' if origin_value.startswith('https:') else 'tcp-connected'
        require(result['status'] in (success, 'tls-error', 'timeout', 'unavailable', 'invalid-response'))
        return result['status']
    except subprocess.TimeoutExpired:
        return 'timeout'
    except (ValueError, OSError, UnicodeError, RecursionError):
        return 'invalid-response'


def ordinary(path):
    require(not str(path).startswith(('\\\\','//')))
    if os.name=='nt': require(':' not in str(Path(path).absolute())[2:])
    path=Path(path).absolute()
    for item in (path,*path.parents):
        info=item.lstat(); require(not stat.S_ISLNK(info.st_mode) and not getattr(info,'st_file_attributes',0)&1024)
    return path


def write(path,raw):
    with os.fdopen(os.open(str(path),os.O_WRONLY|os.O_CREAT|os.O_EXCL|getattr(os,'O_BINARY',0),0o600),'wb') as stream:
        stream.write(raw); stream.flush(); os.fsync(stream.fileno())


def read_packet_file(path, limit):
    path = ordinary(path)
    flags = os.O_RDONLY | getattr(os, 'O_BINARY', 0) | getattr(os, 'O_NOFOLLOW', 0) | getattr(os, 'O_NONBLOCK', 0)
    with os.fdopen(os.open(path, flags), 'rb') as stream:
        info = os.fstat(stream.fileno())
        require(stat.S_ISREG(info.st_mode) and 0 < info.st_size <= limit)
        contents = stream.read(limit + 1)
    require(len(contents) == info.st_size)
    return contents


class TargetVerificationError(ValueError):
    """A fixed diagnostic suitable for an owner's terminal or support log."""


def verified_target(packet, expected_report_sha):
    if not re.fullmatch(r'[0-9a-f]{64}', expected_report_sha):
        raise TargetVerificationError('Use the 64-character reportSha256 from the original export.')
    try:
        raw = read_packet_file(packet / 'readiness.json', 65536)
    except (OSError, ValueError):
        raise TargetVerificationError('Copy the original readiness.json as a regular file into the packet folder.') from None
    # Report hashes printed by the exporter exclude its one trailing LF.
    if not raw.endswith(b'\n') or sha(raw[:-1]) != expected_report_sha:
        raise TargetVerificationError('readiness.json does not match the saved reportSha256. Recopy the original bytes.')
    try:
        report = json.loads(raw)
        require(raw == canonical(report) + b'\n' and
                report['schema'] == 'openjibo.self-hosted-readiness.v1' and report['reportComplete'] is True)
    except (ValueError, KeyError, TypeError, RecursionError):
        raise TargetVerificationError('The pinned report is not a complete readiness export.') from None
    if report.get('targetExported') is False:
        raise TargetVerificationError('The exporter withheld the target. Review the readiness report and rerun the checks.')
    try:
        require(report['targetExported'] is True and report['observationsPassed'] is True and
                report['readyForApply'] is False and report['apiOriginMatchesProbe'] is True and
                report['apiOrigin'] == report['probeOrigin'] and type(report['allowIsolatedHttp']) is bool)
        api = origin(report['apiOrigin'], report['allowIsolatedHttp'])
        expected = canonical(dict(schema='openjibo.conversion-target.v1', mode='isolated',
                                  providerId='self-hosted', apiOrigin=api))
        entries = [item for item in report['files'] if item['file'] == 'target.json']
        require(len(entries) == 1)
        require(report['targetCanonicalSha256'] == sha(expected))
        target_hash = report['targetSha256']
    except (ValueError, KeyError, TypeError, RecursionError):
        raise TargetVerificationError('The pinned report does not describe a valid conversion target.') from None
    try:
        target = read_packet_file(packet / 'target.json', LIMIT)
    except (OSError, ValueError):
        raise TargetVerificationError('Copy target.json from the same export as a regular file into the packet folder.') from None
    if (target != expected + b'\n' or sha(target) != target_hash or
            entries != [dict(file='target.json', sizeBytes=len(target), sha256=target_hash)]):
        raise TargetVerificationError('target.json does not match the pinned report. Recopy both files from the same export.')
    return (dict(targetVerified=True, targetSha256=target_hash,
                 reportSha256=expected_report_sha, readyForApply=False), target)


def verify_target(packet, expected_report_sha):
    return verified_target(packet, expected_report_sha)[0]


def plan_verified_target(packet, report_sha, planner, inventory, output):
    receipt, target = verified_target(packet, report_sha)
    # Pass the verified bytes over stdin. The planner never reopens the packet.
    command = [sys.executable, '-I', '-B', str(Path(__file__).resolve()), '--_export-verified-plan',
               str(planner.resolve(strict=True)), str(inventory.absolute()), str(output.absolute())]
    result = subprocess.run(command, input=target, capture_output=True, timeout=15, check=False)
    require(result.returncode == 0 and len(result.stdout) <= 4096)
    plan = json.loads(result.stdout)
    require(plan['planExported'] is True and plan['readyForApply'] is False and
            plan['deviceWritesPerformed'] is False and plan['networkRequestsPerformed'] is False and
            re.fullmatch(r'[0-9a-f]{64}', plan['planSha256']))
    return dict(receipt, planExported=True, planSha256=plan['planSha256'])


def export_verified_plan(planner_path, inventory, output):
    target_bytes = sys.stdin.buffer.read(LIMIT + 1)
    require(0 < len(target_bytes) <= LIMIT)
    target = json.loads(target_bytes)
    require(canonical(target) + b'\n' == target_bytes)
    spec = importlib.util.spec_from_file_location('automod_offline_plan', planner_path)
    require(spec is not None and spec.loader is not None)
    planner = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(planner)
    plan = planner.plan(planner.read_input(inventory), target)
    require(plan['schema'] == 'openjibo.conversion-preparation-plan.v1' and
            canonical(plan['target']) + b'\n' == target_bytes and
            plan['executionSupported'] is False and plan['readyForApply'] is False and
            plan['deviceWritesPerformed'] is False and plan['networkRequestsPerformed'] is False)
    plan_sha = planner.digest(plan)
    require(re.fullmatch(r'[0-9a-f]{64}', plan_sha))
    planner.export(plan, output)
    return dict(planExported=True, planSha256=plan_sha, readyForApply=False,
                deviceWritesPerformed=False, networkRequestsPerformed=False)


def build(api_origin,hub_origin,output,allow_http=False,probe_origin=None,timeout=5,host=None,request=None,
          *,native_arm64_source=False,check_hub_transport=False):
    require(type(timeout) is int and 1<=timeout<=30 and type(allow_http) is bool and type(native_arm64_source) is bool)
    require(type(check_hub_transport) is bool)
    api=origin(api_origin,allow_http); hub=origin(hub_origin,allow_http)
    probe=origin(probe_origin or api,allow_http,loopback=True)
    output=Path(output).absolute(); ordinary(output.parent); require(not output.exists())
    host_options={'native_arm64_source': True} if native_arm64_source else {}
    host_report=(host or H.inspect)(timeout=timeout,**host_options)
    observation=(request or query)(probe,timeout)
    if observation['status']=='ok': profile(observation['profile'])
    host_ok=host_report['prerequisitesPassed'] is True
    profile_ok=observation['status']=='ok' and observation['profile']['persistentStorageConfigured'] is True
    matched=api==probe
    hub_status = query_hub(hub, timeout) if check_hub_transport else 'not-requested'
    hub_ok = not check_hub_transport or hub_status in ('tcp-connected', 'tls-verified')
    passed=host_ok and profile_ok and matched and hub_ok
    actions=[]
    if not host_ok: actions.extend(host_report['nextActions'])
    if observation['status']!='ok': actions.append('Run a runtime containing /health/self-hosted and check the selected origin, HTTP acknowledgement and host TLS trust.')
    elif not profile_ok: actions.append('Configure PostgreSql for state and personal memory using the self-hosted runbook.')
    if not matched: actions.append('Probe the selected robot-facing API origin before exporting its conversion target; loopback-only observation is insufficient.')
    if not hub_ok:
        actions.append('Check the selected Hub address and port. For HTTPS, also check the hostname and certificate chain from this computer.')
    actions.extend(['Verify database connectivity, migrations, restart persistence and isolated restore.',
                    'Verify robot reachability, issued-token API/Hub sockets and speech; configuration is not protocol acceptance.'])
    if observation['status']=='ok' and observation['profile']['tokenlessSingleRobotHubConfigured']:
        actions.append('Tokenless compatibility admits one client address only; multi-robot/OOBE tests require issued tokens or separately isolated instances.')
    report=dict(schema='openjibo.self-hosted-readiness.v1',checkedAtUtc=datetime.now(timezone.utc).isoformat(),
                apiOrigin=api,hubOrigin=hub,probeOrigin=probe,allowIsolatedHttp=allow_http,
                host=host_report,runtime=observation,apiOriginMatchesProbe=matched,hubTransportStatus=hub_status,
                observationsPassed=passed,targetExported=passed,
                configurationOnly=True,databaseConnectivityVerified=False,migrationsVerified=False,restartPersistenceVerified=False,
                restoreVerified=False,engineToRuntimeAssociationVerified=False,runtimeImageDigestVerified=False,
                robotNetworkingVerified=False,robotProtocolVerified=False,oobeDeploymentVerified=False,repeatDeploymentVerified=False,
                installCertified=False,readyForApply=False,containersStarted=False,deviceWritesPerformed=False,databaseWritesPerformed=False,
                inputTrust='operator-selected-origins-and-runtime-self-report',nextActions=actions,
                codeSha256=dict(reporter=sha(Path(__file__).read_bytes()),hostChecker=sha(Path(H.__file__).read_bytes())))
    output.mkdir(mode=0o700,exist_ok=False)
    if passed:
        target=dict(schema='openjibo.conversion-target.v1',mode='isolated',providerId='self-hosted',apiOrigin=api)
        raw=canonical(target)+b'\n'; write(output/'target.json',raw)
        report['targetSha256']=sha(raw); report['targetCanonicalSha256']=sha(canonical(target))
    escape=lambda value:html.escape(str(value),quote=True)
    rows=''.join('<tr><td>'+escape(row['name'])+'</td><td>'+escape(row['status'])+'</td></tr>' for row in host_report['checks'])
    page=('<!doctype html><html lang="en"><meta charset="utf-8"><title>Self-hosted setup observations</title>'
          '<meta name="viewport" content="width=device-width,initial-scale=1"><meta http-equiv="Content-Security-Policy" content="default-src \'none\'; style-src \'unsafe-inline\'; base-uri \'none\'; form-action \'none\'">'
          '<style>body{font:16px system-ui;max-width:850px;margin:40px auto;padding:20px}td{padding:8px;border-bottom:1px solid #ddd}li{margin:10px 0}</style>'
          '<h1>Self-hosted setup observations</h1><p>'+('Observations passed' if passed else 'Needs attention')+' Â· Installation and robot acceptance unverified</p>'
          '<h2>Host prerequisites</h2><table>'+rows+'</table><h2>Runtime configuration</h2><p>API: '+escape(api)+'<br>Hub: '+escape(hub)+'<br>Probe: '+escape(probe)+
          '<br>Profile response: '+escape(observation['status'])+'<br>Hub transport: '+escape(hub_status)+
          '</p><p>Database connectivity and robot protocols require separate checks.</p>'+
          ('<p><a href="target.json">Generated conversion target</a></p>' if passed else '<p>Conversion target not exported.</p>')+
          '<h2>Next checks</h2><ul>'+''.join('<li>'+escape(action)+'</li>' for action in actions)+'</ul><a href="readiness.json">Report and file hashes</a></html>').encode('utf-8')
    write(output/'readiness.html',page)
    report['files']=[dict(file=p.name,sizeBytes=p.stat().st_size,sha256=sha(p.read_bytes())) for p in sorted(output.iterdir())]
    report['reportComplete']=True
    write(output/'readiness.json',canonical(report)+b'\n')
    return report


def main():
    if len(sys.argv)==4 and sys.argv[1]=='--_probe':
        print(json.dumps(fetch(sys.argv[2],min(30,max(1,int(sys.argv[3])))),sort_keys=True)); return 0
    if len(sys.argv) == 4 and sys.argv[1] == '--_probe-hub':
        print(json.dumps(dict(status=probe_hub(sys.argv[2], min(30, max(1, int(sys.argv[3])))))))
        return 0
    if len(sys.argv) == 5 and sys.argv[1] == '--_export-verified-plan':
        try:
            receipt = export_verified_plan(*map(Path, sys.argv[2:]))
        except (AttributeError, ImportError, KeyError, OSError, ValueError, TypeError, RecursionError):
            return 2
        print(json.dumps(receipt, sort_keys=True))
        return 0
    if sys.argv[1:2] == ['--plan-target']:
        parser = argparse.ArgumentParser(usage='%(prog)s --plan-target PACKET REPORT_SHA256 '
            '--automod-planner PATH --inventory PATH --output PATH',
            description='Verify a copied readiness packet and run a trusted local offline AutoMod planner.')
        parser.add_argument('packet', type=Path)
        parser.add_argument('report_sha256')
        parser.add_argument('--automod-planner', type=Path, required=True)
        parser.add_argument('--inventory', type=Path, required=True)
        parser.add_argument('--output', type=Path, required=True)
        args = parser.parse_args(sys.argv[2:])
        try:
            receipt = plan_verified_target(args.packet, args.report_sha256, args.automod_planner,
                                           args.inventory, args.output)
        except TargetVerificationError as error:
            print(f'Plan handoff stopped. {error}', file=sys.stderr)
            return 2
        except (ValueError, OSError, UnicodeError, KeyError, TypeError, RecursionError, subprocess.TimeoutExpired):
            print('Plan handoff stopped. Check the original report hash, target, trusted planner, inventory and new output path.',
                  file=sys.stderr)
            return 2
        print(json.dumps(receipt, sort_keys=True))
        return 0
    if sys.argv[1:2] == ['--verify-target']:
        if len(sys.argv) != 4:
            print('Usage: prepare-self-hosted-readiness.py --verify-target PACKET REPORT_SHA256', file=sys.stderr)
            return 2
        try:
            receipt = verify_target(Path(sys.argv[2]), sys.argv[3])
        except TargetVerificationError as error:
            print(f'Target verification failed. {error}', file=sys.stderr)
            return 2
        print(json.dumps(receipt, sort_keys=True))
        return 0
    class Parser(argparse.ArgumentParser):
        def error(self,message): self.exit(2,'Readiness packet refused. Use --help to check the required arguments.\n')
    parser=Parser(description=__doc__)
    for name in ('api-origin','hub-origin','output'): parser.add_argument('--'+name,required=True,type=Path if name=='output' else str)
    parser.add_argument('--probe-origin')
    parser.add_argument('--check-hub-transport', action='store_true',
                        help='Check TCP and, for HTTPS, host TLS trust for the selected Hub.')
    parser.add_argument('--allow-isolated-http',action='store_true')
    parser.add_argument('--native-arm64-source',action='store_true',
                        help='Check Linux ARM64 source-build host prerequisites.')
    parser.add_argument('--timeout',type=int,choices=range(1,31),default=5)
    parser.epilog = 'For an offline plan from a verified packet, run --plan-target --help.'
    args=parser.parse_args()
    try: report=build(args.api_origin,args.hub_origin,args.output,args.allow_isolated_http,args.probe_origin,args.timeout,
                     native_arm64_source=args.native_arm64_source,check_hub_transport=args.check_hub_transport)
    except (ValueError,OSError,UnicodeError,KeyError,TypeError,RecursionError):
        parser.exit(2,'Readiness packet refused; check explicit origins, isolated HTTP acknowledgement and new output.\n')
    print(json.dumps(dict(reportExported=True,observationsPassed=report['observationsPassed'],targetExported=report['targetExported'],
                          hubTransportStatus=report['hubTransportStatus'],reportSha256=sha(canonical(report)),readyForApply=False),sort_keys=True))
    return 0 if report['observationsPassed'] else 2


if __name__=='__main__': raise SystemExit(main())
