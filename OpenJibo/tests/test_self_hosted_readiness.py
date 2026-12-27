import copy
import importlib.util
import json
import os
from pathlib import Path
import shutil
import socket
import ssl
import subprocess
import sys
import tempfile
import threading
import time
import unittest
from http.server import BaseHTTPRequestHandler,ThreadingHTTPServer
from unittest.mock import patch
import urllib.error

SPEC=importlib.util.spec_from_file_location('readiness',Path(__file__).parents[1]/'scripts/cloud/prepare-self-hosted-readiness.py')
Q=importlib.util.module_from_spec(SPEC); SPEC.loader.exec_module(Q)


def profile():
    return dict(schema='openjibo.self-hosted-configuration.v1',service='OpenJibo Cloud Api',deploymentMode='self-hosted-isolated',
                stateBackend='postgresql',personalMemoryBackend='postgresql',persistentStorageConfigured=True,
                tokenlessSingleRobotHubConfigured=False,configurationOnly=True,databaseConnectivityVerified=False,
                robotCompatibilityVerified=False,readyForApply=False)


def host(system='Linux',machine='x86_64'):
    return Q.H.inspect(system=system,machine=machine,find=lambda _:'docker',
                       run=lambda args,_:('ok','2.30.1' if args[1]=='compose' else '{"Os":"linux","Arch":"amd64"}'))


class Readiness(unittest.TestCase):
    def setUp(self):
        self.temp=tempfile.TemporaryDirectory(); self.addCleanup(self.temp.cleanup)
        self.root=Path(self.temp.name).resolve(); self.output=self.root/'report'

    def build(self,host_report=None,observation=None,**kwargs):
        return Q.build('http://192.168.50.20:8080','http://hub.local:8080',self.output,True,
                       host=lambda **_:host_report or host(),request=lambda *_:observation or dict(status='ok',profile=profile()),**kwargs)

    def test_three_os_reports_export_exact_conversion_target_and_false_acceptance(self):
        for system,machine in [('Windows','AMD64'),('Linux','x86_64'),('Darwin','arm64')]:
            self.output=self.root/system
            value=self.build(host_report=host(system,machine))
            self.assertTrue(value['observationsPassed']); self.assertTrue(value['targetExported'])
            raw=(self.output/'target.json').read_bytes(); target=json.loads(raw)
            self.assertEqual(target,dict(schema='openjibo.conversion-target.v1',mode='isolated',providerId='self-hosted',apiOrigin='http://192.168.50.20:8080'))
            self.assertEqual(Q.sha(raw),value['targetSha256'])
            for field in ('readyForApply','installCertified','databaseConnectivityVerified','migrationsVerified','restartPersistenceVerified',
                          'restoreVerified','engineToRuntimeAssociationVerified','robotNetworkingVerified','robotProtocolVerified',
                          'oobeDeploymentVerified','repeatDeploymentVerified','containersStarted','deviceWritesPerformed','databaseWritesPerformed'):
                self.assertFalse(value[field])
            for item in value['files']:
                self.assertEqual(Q.sha((self.output/item['file']).read_bytes()),item['sha256'])

    def test_missing_host_and_failed_runtime_export_attention_report_without_target(self):
        value=self.build(host_report=Q.H.inspect(find=lambda _:None),observation=dict(status='unavailable',profile=None))
        self.assertTrue(value['reportComplete']); self.assertFalse(value['targetExported'])
        self.assertFalse((self.output/'target.json').exists())
        self.assertIn('Needs attention',(self.output/'readiness.html').read_text())

    def test_arm64_source_mode_reaches_host_checker_and_keeps_observation_boundaries(self):
        def arm_host(**options):
            return Q.H.inspect(system='Linux',machine='aarch64',find=lambda _:'docker',
                               run=lambda args,_:('ok','2.30.1' if args[1]=='compose' else '{"Os":"linux","Arch":"arm64"}'),
                               **options)

        for opted_in in (False,True):
            with self.subTest(opted_in=opted_in):
                output=self.root/f'arm64-{opted_in}'
                value=Q.build('http://192.168.50.20:8080','http://hub.local:8080',output,True,
                              host=arm_host,request=lambda *_:dict(status='ok',profile=profile()),
                              native_arm64_source=opted_in)
                self.assertEqual((output/'target.json').exists(),opted_in)
                self.assertEqual(value['observationsPassed'],opted_in)
                self.assertFalse(value['readyForApply'])
                self.assertFalse(value['engineToRuntimeAssociationVerified'])

    def test_loopback_probe_does_not_certify_robot_facing_origin(self):
        value=self.build(probe_origin='http://127.0.0.1:8080')
        self.assertFalse(value['apiOriginMatchesProbe']); self.assertFalse(value['targetExported'])
        self.assertEqual(value['runtime']['status'],'ok')

    def test_requested_hub_transport_gates_export_at_the_selected_origin(self):
        for status in ('tcp-connected', 'tls-error', 'unavailable', 'timeout'):
            with self.subTest(status=status):
                self.output = self.root / status
                with patch.object(Q, 'query_hub', return_value=status) as probe:
                    value = self.build(check_hub_transport=True)
                    probe.assert_called_once_with('http://hub.local:8080', 5)
                expected = status == 'tcp-connected'
                self.assertEqual(value['hubTransportStatus'], status)
                self.assertEqual(value['targetExported'], expected)
                self.assertEqual((self.output / 'target.json').exists(), expected)
                self.assertFalse(value['robotProtocolVerified'])
                self.assertFalse(value['readyForApply'])

    def test_default_handoff_preserves_export_without_contacting_the_hub(self):
        with patch.object(Q, 'query_hub', side_effect=AssertionError('unexpected Hub probe')):
            value = self.build()
        self.assertEqual(value['hubTransportStatus'], 'not-requested')
        self.assertTrue(value['targetExported'])

    def test_verify_target_accepts_copied_pair_against_original_hash(self):
        report = self.build()
        report_hash = Q.sha(Q.canonical(report))
        copied = self.root / 'copied packet'
        copied.mkdir()
        for name in ('readiness.json', 'target.json'):
            shutil.copyfile(self.output / name, copied / name)
        result = subprocess.run([sys.executable, '-I', '-B', str(Path(Q.__file__)),
                                 '--verify-target', str(copied), report_hash],
                                capture_output=True, text=True, timeout=5)
        self.assertEqual(result.returncode, 0, result.stderr)
        self.assertEqual(json.loads(result.stdout), dict(targetVerified=True,
            targetSha256=report['targetSha256'], reportSha256=report_hash, readyForApply=False))

    def test_verify_target_rejects_edited_or_mismatched_files(self):
        report = self.build()
        report_hash = Q.sha(Q.canonical(report))
        with self.assertRaises(ValueError):
            Q.verify_target(self.output, '0' * 64)
        target = self.output / 'target.json'
        original = target.read_bytes()
        target.write_bytes(original.replace(b'192.168.50.20', b'192.168.50.21'))
        with self.assertRaises(ValueError):
            Q.verify_target(self.output, report_hash)
        target.write_bytes(original)
        (self.output / 'readiness.json').write_bytes(Q.canonical(dict(report, reportComplete=False)) + b'\n')
        with self.assertRaises(ValueError):
            Q.verify_target(self.output, report_hash)

    def test_verify_target_refuses_a_report_that_withheld_export(self):
        report = self.build(probe_origin='http://127.0.0.1:8080')
        with self.assertRaisesRegex(ValueError, 'exporter withheld the target'):
            Q.verify_target(self.output, Q.sha(Q.canonical(report)))

    def test_verify_target_reports_which_copy_step_failed_without_printing_origins(self):
        report = self.build()
        report_hash = Q.sha(Q.canonical(report))
        target = self.output / 'target.json'
        original_target = target.read_bytes()

        def check(pin, expected):
            result = subprocess.run([sys.executable, '-I', '-B', str(Path(Q.__file__)),
                                     '--verify-target', str(self.output), pin],
                                    capture_output=True, text=True, timeout=5)
            self.assertEqual(result.returncode, 2)
            self.assertEqual(result.stdout, '')
            self.assertIn(expected, result.stderr)
            self.assertNotIn(report['apiOrigin'], result.stderr)
            self.assertNotIn(str(self.output), result.stderr)

        check('invalid', '64-character reportSha256')
        check('0' * 64, 'readiness.json does not match')
        target.unlink()
        check(report_hash, 'Copy target.json from the same export')
        target.write_bytes(original_target + b'\n')
        check(report_hash, 'target.json does not match')
        (self.output / 'readiness.json').unlink()
        check(report_hash, 'Copy the original readiness.json')

    def test_offline_planner_receives_the_verified_target_without_reopening_the_packet(self):
        report = self.build()
        report_hash = Q.sha(Q.canonical(report))
        planner = self.root / 'trusted planner.py'
        planner.touch()
        inventory = self.root / 'inventory.json'
        plan_output = self.root / 'plan.json'
        plan = dict(planExported=True, planSha256='a' * 64, readyForApply=False,
                    deviceWritesPerformed=False, networkRequestsPerformed=False)
        complete = subprocess.CompletedProcess([], 0, json.dumps(plan).encode(), b'')
        with patch.object(Q.subprocess, 'run', return_value=complete) as run:
            receipt = Q.plan_verified_target(self.output, report_hash, planner, inventory, plan_output)
            run.assert_called_once_with([sys.executable, '-I', '-B', str(Path(Q.__file__).resolve()),
                '--_export-verified-plan', str(planner), str(inventory), str(plan_output)],
                input=(self.output / 'target.json').read_bytes(), capture_output=True, timeout=15, check=False)
        self.assertEqual(receipt, dict(targetVerified=True, reportSha256=report_hash,
            targetSha256=report['targetSha256'], planExported=True, planSha256='a' * 64, readyForApply=False))

    def test_edited_target_stops_before_starting_the_planner(self):
        report = self.build()
        (self.output / 'target.json').write_bytes(b'{}')
        with patch.object(Q.subprocess, 'run') as run, self.assertRaises(ValueError):
            Q.plan_verified_target(self.output, Q.sha(Q.canonical(report)), self.root / 'planner.py',
                                   self.root / 'inventory.json', self.root / 'plan.json')
        run.assert_not_called()


    def test_plan_target_cli_preserves_blockers_and_uses_the_verified_bytes(self):
        report = self.build()
        report_hash = Q.sha(Q.canonical(report))
        target_file = self.output / 'target.json'
        target = json.loads(target_file.read_bytes())
        planner = self.root / 'trusted planner.py'
        planner.write_text("""
import hashlib
import json

def read_input(path):
    return json.loads(path.read_bytes())

def plan(inventory, target):
    if inventory.get('mutateTarget'):
        target['apiOrigin'] = 'https://other.example.test'
    result = dict(schema='openjibo.conversion-preparation-plan.v1', target=target,
                  blockers=inventory['blockers'], executionSupported=False, readyForApply=False,
                  deviceWritesPerformed=False, networkRequestsPerformed=False)
    result.update(inventory.get('overrides', {}))
    return result

def digest(candidate):
    return hashlib.sha256(json.dumps(candidate, sort_keys=True).encode()).hexdigest()

def export(candidate, output):
    output.write_text(json.dumps(candidate))
""", encoding='utf-8')
        inventory = self.root / 'inventory.json'
        plan_output = self.root / 'plan.json'
        fixtures = {'blockers': ['missing-recovery-receipt']}
        command = [sys.executable, '-I', '-B', str(Path(Q.__file__)), '--plan-target',
                   str(self.output), report_hash, '--automod-planner', str(planner),
                   '--inventory', str(inventory), '--output', str(plan_output)]

        inventory.write_text(json.dumps(fixtures), encoding='utf-8')
        result = subprocess.run(command, capture_output=True, text=True, timeout=10)
        self.assertEqual(result.returncode, 0, result.stderr)

        spec = importlib.util.spec_from_file_location('fixture_planner', planner)
        separate_planner = importlib.util.module_from_spec(spec)
        spec.loader.exec_module(separate_planner)
        expected_plan = separate_planner.plan(separate_planner.read_input(inventory), target)
        self.assertEqual(json.loads(plan_output.read_bytes()), expected_plan)
        self.assertEqual(expected_plan['blockers'], fixtures['blockers'])
        self.assertEqual(json.loads(result.stdout), dict(targetVerified=True,
            targetSha256=report['targetSha256'], reportSha256=report_hash, readyForApply=False,
            planExported=True, planSha256=separate_planner.digest(expected_plan)))
        plan_output.unlink()

        unsafe = [dict(target=dict(target, apiOrigin='https://other.example.test'))]
        unsafe.extend({name: True} for name in ('executionSupported', 'readyForApply',
                                                 'deviceWritesPerformed', 'networkRequestsPerformed'))
        for override in unsafe:
            with self.subTest(override=override):
                inventory.write_text(json.dumps(dict(fixtures, overrides=override)), encoding='utf-8')
                result = subprocess.run(command, capture_output=True, text=True, timeout=10)
                self.assertEqual(result.returncode, 2)
                self.assertEqual(result.stdout, '')
                self.assertFalse(plan_output.exists())

        inventory.write_text(json.dumps(dict(fixtures, mutateTarget=True)), encoding='utf-8')
        result = subprocess.run(command, capture_output=True, text=True, timeout=10)
        self.assertEqual(result.returncode, 2)
        self.assertEqual(result.stdout, '')
        self.assertFalse(plan_output.exists())

        inventory.write_text(json.dumps(fixtures), encoding='utf-8')
        target_file.write_bytes(target_file.read_bytes().replace(b'192.168.50.20', b'192.168.50.21'))
        result = subprocess.run(command, capture_output=True, text=True, timeout=10)
        self.assertEqual(result.returncode, 2)
        self.assertEqual(result.stdout, '')
        self.assertIn('target.json does not match the pinned report', result.stderr)
        self.assertNotIn(str(self.output), result.stderr)
        self.assertNotIn(target['apiOrigin'], result.stderr)
        self.assertFalse(plan_output.exists())

    def test_plan_target_cli_refuses_bad_worker_receipts(self):
        report_hash = Q.sha(Q.canonical(self.build()))
        planner = self.root / 'trusted planner.py'
        planner.touch()
        inventory = self.root / 'inventory.json'
        plan_output = self.root / 'plan.json'
        argv = ['prepare-self-hosted-readiness.py', '--plan-target', str(self.output), report_hash,
                '--automod-planner', str(planner), '--inventory', str(inventory), '--output', str(plan_output)]
        valid = dict(planExported=True, planSha256='a' * 64, readyForApply=False,
                     deviceWritesPerformed=False, networkRequestsPerformed=False)
        replies = {
            'failed exit': (1, json.dumps(valid).encode()),
            'oversize': (0, json.dumps(valid).encode().ljust(4097)),
            'malformed': (0, b'{'),
            'missing hash': (0, json.dumps({k: v for k, v in valid.items() if k != 'planSha256'}).encode()),
            'invalid hash': (0, json.dumps(dict(valid, planSha256='xyz')).encode()),
        }
        for name in ('planExported', 'readyForApply', 'deviceWritesPerformed', 'networkRequestsPerformed'):
            replies[name] = (0, json.dumps(dict(valid, **{name: not valid[name]})).encode())

        for case, (status, stdout) in replies.items():
            with (self.subTest(case=case), patch.object(sys, 'argv', argv),
                  patch.object(Q.subprocess, 'run', return_value=subprocess.CompletedProcess([], status, stdout)),
                  patch('builtins.print') as emit):
                self.assertEqual(Q.main(), 2)
                emit.assert_called_once()
                self.assertIs(emit.call_args.kwargs['file'], sys.stderr)
        with (patch.object(sys, 'argv', argv),
              patch.object(Q.subprocess, 'run', side_effect=subprocess.TimeoutExpired('worker', 15)),
              patch('builtins.print') as emit):
            self.assertEqual(Q.main(), 2)
            emit.assert_called_once()
            self.assertIs(emit.call_args.kwargs['file'], sys.stderr)

    def test_http_requires_explicit_acknowledgement_and_private_origin(self):
        for url,allow in [('http://192.168.0.2',False),('http://example.test',True),('http://8.8.8.8',True)]:
            with self.subTest(url=url),self.assertRaises(ValueError): Q.origin(url,allow)
        self.assertEqual(Q.origin('https://api.example.test:443/',False),'https://api.example.test')
        self.assertEqual(Q.origin('http://[fd00::1]:8080',True),'http://[fd00::1]:8080')

    def test_unsafe_urls_credentials_paths_and_loopback_targets_refused(self):
        for url in ('https://user:password@example.test','http://127.0.0.1','https://[::1]','https://localhost',
                    'https://example.test/path','https://example.test?token=secret','https://example.test#secret',
                    'ftp://example.test','https://example.test:0','https://example.test:99999','https://2130706433',
                    'https://example.test/\nsecret','https://â˜ƒ.test','https://example.test\\evil'):
            with self.subTest(url=url),self.assertRaises(ValueError): Q.origin(url,True)

    def test_unreachable_robot_targets_are_refused_before_observing_the_host(self):
        for api in ('https://0.0.0.0','https://[::]','https://[::ffff:0.0.0.0]',
                    'https://[::ffff:127.0.0.1]','https://api.localhost'):
            with self.subTest(api=api),patch.object(Q.H,'inspect',side_effect=AssertionError('no host call')):
                with self.assertRaises(ValueError):
                    Q.build(api,'https://hub.example.test',self.output)
                self.assertFalse(self.output.exists())

    def test_ambiguous_ipv4_names_are_refused_before_any_observation(self):
        for ambiguous in ('https://0x7f.0x1', 'https://gateway.123', 'https://gateway.0xAB'):
            for position in ('api', 'hub', 'probe'):
                origins = dict.fromkeys(('api', 'hub', 'probe'), 'https://api.example.test')
                origins[position] = ambiguous
                with self.subTest(origin=ambiguous, position=position), self.assertRaises(ValueError):
                    Q.build(origins['api'], origins['hub'], self.output, probe_origin=origins['probe'],
                            host=lambda **_: self.fail('Unexpected host check'),
                            request=lambda *_: self.fail('Unexpected HTTP probe'))
                self.assertFalse(self.output.exists())

    def test_loopback_probe_accepts_local_endpoints_but_requires_a_concrete_address(self):
        for probe in ('http://api.localhost','http://[::ffff:127.0.0.1]'):
            with self.subTest(probe=probe):
                self.assertTrue(Q.origin(probe,True,loopback=True).startswith('http://'))
        with self.assertRaises(ValueError):
            Q.origin('https://[::]',True,loopback=True)

    def test_malformed_origins_are_not_normalized_into_different_targets(self):
        for url in ('https://api.example.test?','https://api.example.test/#','https://api.example.test:',
                    'https://[fd00::1]suffix:8080','https://[v1.example]'):
            with self.subTest(url=url),self.assertRaises(ValueError): Q.origin(url,True)
        self.assertEqual(Q.origin('https://[FD00::1]:8443/',False),'https://[fd00::1]:8443')

    def test_sqlite_profile_is_observed_but_not_postgresql_starter_readiness(self):
        data=profile(); data.update(stateBackend='sqlite',persistentStorageConfigured=False)
        value=self.build(observation=dict(status='ok',profile=data))
        self.assertFalse(value['observationsPassed']); self.assertFalse(value['targetExported'])

    def test_positive_or_wrong_type_runtime_claim_cannot_promote_acceptance(self):
        for key,value in [('readyForApply',True),('databaseConnectivityVerified',True),('persistentStorageConfigured',1),
                          ('service','PRIVATE_RESPONSE'),('deploymentMode','managed')]:
            data=profile(); data[key]=value
            with self.subTest(key=key),self.assertRaises(ValueError): Q.profile(data)

    def test_tokenless_single_client_limit_is_visible_for_the_multi_robot_lab(self):
        data=profile(); data['tokenlessSingleRobotHubConfigured']=True
        value=self.build(observation=dict(status='ok',profile=data))
        self.assertTrue(any('one client address' in action for action in value['nextActions']))
        self.assertFalse(value['robotProtocolVerified'])

    def test_existing_output_refused_before_docker_or_http(self):
        self.output.mkdir(); (self.output/'keep').write_bytes(b'keep')
        with patch.object(Q.H,'inspect',side_effect=AssertionError('no host call')),self.assertRaises(ValueError):
            Q.build('https://api.example.test','https://hub.example.test',self.output)
        self.assertEqual((self.output/'keep').read_bytes(),b'keep')

    def server(self,body=None,status=200,delay=0):
        requests=[]
        class Handler(BaseHTTPRequestHandler):
            def log_message(self,*args): pass
            def do_GET(self):
                requests.append(self.path)
                if delay: time.sleep(delay)
                self.send_response(status); self.send_header('Content-Type','application/json')
                if status==302: self.send_header('Location','/private-secret')
                self.end_headers()
                try: self.wfile.write(body if body is not None else json.dumps(profile()).encode())
                except OSError: pass
        server=ThreadingHTTPServer(('127.0.0.1',0),Handler)
        thread=threading.Thread(target=server.serve_forever,daemon=True); thread.start()
        def stop(): server.shutdown(); server.server_close(); thread.join(timeout=2)
        self.addCleanup(stop)
        return 'http://127.0.0.1:'+str(server.server_address[1]),requests

    def test_real_supervised_http_probe_uses_only_fixed_read_only_path(self):
        url,requests=self.server()
        value=Q.query(url,5)
        self.assertEqual(value,dict(status='ok',profile=profile()))
        self.assertEqual(requests,['/health/self-hosted'])

    def test_real_supervised_hub_tcp_probe_sends_no_http_request(self):
        url, requests = self.server()
        self.assertEqual(Q.query_hub(url, 5), 'tcp-connected')
        self.assertEqual(requests, [])

    def test_hub_tls_uses_the_selected_hostname_and_default_trust(self):
        url = 'https://hub.example.test:8443'
        error = ssl.SSLCertVerificationError('PRIVATE_CERTIFICATE')
        with patch.object(Q.socket, 'create_connection') as connect, patch.object(Q.ssl, 'create_default_context') as context:
            self.assertEqual(Q.probe_hub(url, 3), 'tls-verified')
            connect.assert_called_once_with(('hub.example.test', 8443), timeout=3)
            context.return_value.wrap_socket.assert_called_once_with(
                connect.return_value.__enter__.return_value, server_hostname='hub.example.test')
            context.return_value.wrap_socket.side_effect = error
            self.assertEqual(Q.probe_hub(url, 3), 'tls-error')

    def test_hub_child_timeout_and_invalid_output_return_bounded_status(self):
        for failure, expected in ((subprocess.TimeoutExpired('hub', 1), 'timeout'),
                                  (ValueError('PRIVATE_OUTPUT'), 'invalid-response')):
            with self.subTest(expected=expected), patch.object(Q, 'run_probe', side_effect=failure):
                self.assertEqual(Q.query_hub('https://hub.example.test', 1), expected)

    def test_redirect_and_sensitive_invalid_or_oversized_json_are_not_exported(self):
        for body,status in [(None,302),(b'{"password":"PRIVATE_RESPONSE"}',200),(b'x'*8193,200),
                            (b'{"schema":"PRIVATE_RESPONSE","schema":"duplicate"}',200)]:
            url,requests=self.server(body,status)
            value=Q.query(url,5)
            self.assertNotEqual(value['status'],'ok'); self.assertIsNone(value['profile'])
            self.assertNotIn('PRIVATE_RESPONSE',json.dumps(value))
            self.assertEqual(requests,['/health/self-hosted'])

    def test_slow_http_child_is_killed_and_reaped_at_parent_deadline(self):
        url,_=self.server(delay=10)
        started=time.monotonic(); value=Q.query(url,1)
        self.assertEqual(value,dict(status='timeout',profile=None))
        self.assertLess(time.monotonic()-started,5)

    def test_tls_failure_is_classified_without_exception_or_certificate_contents(self):
        error=urllib.error.URLError(ssl.SSLError('PRIVATE_CERTIFICATE'))
        with patch.object(Q.urllib.request.OpenerDirector,'open',side_effect=error): value=Q.fetch('https://api.example.test',2)
        self.assertEqual(value,dict(status='tls-error',profile=None))

    def test_cli_without_docker_exports_redacted_attention_report_outside_checkout(self):
        url,_=self.server()
        env=os.environ.copy(); env['PATH']=''
        command=[sys.executable,'-I','-B',str(Path(Q.__file__)),'--api-origin','http://192.168.50.20:8080',
                 '--hub-origin','http://hub.local:8080','--probe-origin',url,'--allow-isolated-http','--output',str(self.output)]
        run=subprocess.run(command,cwd=self.root,env=env,capture_output=True,timeout=15)
        self.assertEqual(run.returncode,2,run.stderr)
        summary=json.loads(run.stdout)
        self.assertTrue(summary['reportExported']); self.assertFalse(summary['targetExported'])
        self.assertNotIn(str(self.root).encode(),run.stdout+run.stderr)
        self.assertTrue((self.output/'readiness.json').is_file())


if __name__=='__main__': unittest.main()
