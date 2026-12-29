"""Offline contract checks for the neutral static-site payload."""
import hashlib
from html.parser import HTMLParser
from pathlib import Path
import importlib.util
import os
import json
import re
import shutil
import subprocess
import tempfile
import unittest
import xml.etree.ElementTree as ET
import zipfile
from urllib.parse import urlsplit

ROOT = Path(__file__).resolve().parents[1] / "src" / "OpenJibo.Site"
DOC_URL_PREFIX = "/transcendentsoftware-jd/JiboExperiments/blob/main/OpenJibo/docs/"


def plain_markdown_anchors(markdown):
    """Find simple, unique ATX heading anchors outside fenced examples."""
    anchors = set()
    duplicates = set()
    fence = None
    for line in markdown.splitlines():
        marker = re.match(r"^ {0,3}(`{3,}|~{3,})(.*)$", line)
        if marker:
            delimiter, rest = marker.groups()
            if fence is None:
                fence = delimiter
            elif delimiter.startswith(fence) and not rest.strip():
                fence = None
            continue
        if fence is not None:
            continue
        heading = re.fullmatch(r" {0,3}#{1,6} +([A-Za-z0-9][A-Za-z0-9 -]*?) *(?: +#+ *)?", line)
        if heading:
            anchor = heading[1].lower().replace(" ", "-")
            if anchor in anchors:
                duplicates.add(anchor)
            anchors.add(anchor)
    return anchors - duplicates


class Page(HTMLParser):
    def __init__(self):
        super().__init__()
        self.links = []
        self.ids = set()
        self.h1 = 0
        self.lang = None
        self.duplicate_ids = []
        self.copy_targets = []
        self.commands = {}
        self.current_command = None

    def handle_starttag(self, tag, attrs):
        attrs = dict(attrs)
        if tag == "html":
            self.lang = attrs.get("lang")
        if tag == "h1":
            self.h1 += 1
        if "id" in attrs:
            if attrs["id"] in self.ids:
                self.duplicate_ids.append(attrs["id"])
            self.ids.add(attrs["id"])
        if tag == "button" and "data-copy" in attrs:
            self.copy_targets.append(attrs["data-copy"])
        if tag == "code" and attrs.get("id", "").endswith("-command"):
            self.current_command = attrs["id"]
            self.commands[self.current_command] = ""
        for key in ("href", "src"):
            if key in attrs:
                self.links.append(attrs[key])

    def handle_data(self, data):
        if self.current_command:
            self.commands[self.current_command] += data

    def handle_endtag(self, tag):
        if tag == "code":
            self.current_command = None


class PublicSiteTests(unittest.TestCase):
    def test_accessible_structure_and_local_links(self):
        for path in ROOT.glob("*.html"):
            with self.subTest(page=path.name):
                parsed = Page()
                parsed.feed(path.read_text(encoding="utf-8"))
                self.assertEqual(parsed.lang, "en")
                self.assertEqual(parsed.h1, 1)
                self.assertIn("main", parsed.ids)
                self.assertIn("#main", parsed.links)
                self.assertFalse(parsed.duplicate_ids)
                for target in parsed.copy_targets:
                    self.assertIn(target, parsed.commands)
                for link in parsed.links:
                    if link.startswith("#"):
                        self.assertIn(link[1:], parsed.ids)
                    elif not link.startswith("https://"):
                        file, _, anchor = link.partition("#")
                        self.assertNotIn(":", file)
                        target = ROOT / file
                        self.assertTrue(target.is_file(), link)
                        if anchor:
                            other = Page()
                            other.feed(target.read_text(encoding="utf-8"))
                            self.assertIn(anchor, other.ids)

    def test_repository_guide_links_and_sections_exist(self):
        docs = ROOT.parents[1] / "docs"
        for path in ROOT.glob("*.html"):
            page = Page()
            page.feed(path.read_text(encoding="utf-8"))
            for link in page.links:
                url = urlsplit(link)
                if url.netloc != "github.com" or not url.path.startswith(DOC_URL_PREFIX):
                    continue
                with self.subTest(page=path.name, guide=link):
                    filename = url.path.removeprefix(DOC_URL_PREFIX)
                    self.assertRegex(filename, r"\A[a-z0-9][a-z0-9-]*\.md\Z")
                    self.assertEqual(url.scheme, "https")
                    self.assertFalse(url.query)
                    guide = docs / filename
                    self.assertTrue(guide.is_file())
                    if url.fragment:
                        self.assertIn(url.fragment, plain_markdown_anchors(guide.read_text(encoding="utf-8")))

    def test_downloads_are_targeted_preview(self):
        page = (ROOT / "downloads.html").read_text(encoding="utf-8")
        for profile in ("portable", "avx2"):
            self.assertIn(f"runtime-preview-36863178102/starter-{profile}-preview.zip", page)
        for checksum in ("68f7181b4c50b08c632a482efd9f0a20be3ab3a2ad1de97fe6281a5e320b6a91", "eaab909b46e1166d08344c7582fb3833fe9bdc596a005e0ce4ee4a8c3bdb6466"):
            self.assertIn(checksum, page)
        self.assertIn("Not a stable release", page)
        self.assertIn("loopback port", page)
        self.assertIn("operator-reviewed", page)

    def test_conversion_demo_download_matches_the_reviewed_guide(self):
        page = (ROOT / "downloads.html").read_text(encoding="utf-8")
        guide = (ROOT.parents[1] / "docs" / "offline-conversion-review-preview-20261104.md").read_text(encoding="utf-8")
        archive, = re.findall(r"\[review ZIP\]\((https://[^)]+\.zip)\)", guide)
        section = page.split('id="conversion-demo"', 1)[1].split("</section>", 1)[0]
        self.assertIn('href="#conversion-demo"', page)
        self.assertIn(f'href="{archive}"', section)
        self.assertIn('offline-conversion-review-preview-20261104.md#download-and-check"', section)

    def test_payload_has_no_operational_files(self):
        self.assertEqual({p.name for p in ROOT.iterdir()}, {"index.html", "downloads.html", "site.css"})

    def test_signed_preview_is_primary_without_claiming_stable_certification(self):
        page = (ROOT / "downloads.html").read_text(encoding="utf-8")
        self.assertLess(page.index('id="signed-preview"'), page.index('id="legacy-preview"'))
        for profile in ("portable", "avx2"):
            self.assertIn(f"runtime-preview-41768412801/starter-{profile}-preview.zip", page)
            self.assertIn(f"runtime-preview-41768412801/starter-{profile}-attestation.json", page)
        for digest in ("376fc6636319a7819125edb44ba4e0bc3813d483ad127f2ae9e44743d0feb857", "6124c5876c6f3fb4230ddea4c7a3129c16ede5d63bfb8fb87d255959006f9e50"):
            self.assertIn(digest, page)
        self.assertIn("gh attestation verify --help", page)
        self.assertIn("set -euo pipefail", page)
        self.assertIn("preview_port=8093", page)
        self.assertIn("--port 8094", page)
        self.assertIn("--cpu-profile avx2", page)
        self.assertIn("--avx2-local-daemon", page)
        self.assertNotIn("automatic preparer/launcher currently supports portable only", page)
        self.assertIn("--plan", page)
        self.assertIn("--start", page)
        self.assertIn("checksum-only ZIPs", page)
        self.assertIn("resumed restore", page)

    def test_primary_downloads_match_reviewed_preparer_pins(self):
        script = ROOT.parents[1] / "scripts/cloud/prepare-published-starter.py"
        spec = importlib.util.spec_from_file_location("site_reviewed_preparer", script)
        preparer = importlib.util.module_from_spec(spec)
        spec.loader.exec_module(preparer)
        page = (ROOT / "downloads.html").read_text(encoding="utf-8")
        primary = page.split('id="signed-preview"', 1)[1].split('</section>', 1)[0]
        for profile in ('portable', 'avx2'):
            record = preparer.release_identity(preparer.PRIVACY_VERSION, profile)
            self.assertIn(record["url"], primary)
            self.assertIn(record["archive_sha256"], primary)
            self.assertIn("--version " + record["version"], page)
            self.assertTrue(record["release_zip_attested"])
        for old in (preparer.VERSION, preparer.SIGNED_VERSION, preparer.AUDIO_VERSION, preparer.GUARDED_VERSION):
            self.assertNotIn(old, primary)

    def test_promotion_keeps_experimental_limits_and_prior_releases(self):
        page = (ROOT / 'downloads.html').read_text(encoding='utf-8')
        for phrase in ('not clearance or stable readiness', 'License/notice review',
                       'physical-robot acceptance remain open', '#opt-in-avx2-on-windows',
                       'self-hosted-recovery.md', 'self-hosted-readiness.md',
                       'integration-transfer-runtime-preview-20261103.md#source-and-inventory-downloads',
                       'No latest/stable selector', 'operator-reviewed'):
            self.assertIn(phrase, page)
        for version in ('runtime-preview-37540893708', 'runtime-preview-38139481435', 'runtime-preview-38165346370'):
            self.assertIn('/releases/tag/' + version, page)

    def test_closed_cloud_preview_is_not_presented_as_open_signup(self):
        page = (ROOT / 'index.html').read_text(encoding='utf-8')
        self.assertIn('cloud.openjibo.com', page)
        self.assertIn('<span class="badge">Closed preview</span>', page)
        self.assertIn('is open to approved members', page)
        self.assertIn('href="https://cloud.openjibo.com/"', page)
        self.assertIn('Managed enrollment is closed.', page)
        self.assertIn('href="https://cloud.openjibo.com/beta"', page)

    def test_guided_path_keeps_robot_help_separate_from_server_installation(self):
        home = (ROOT / 'index.html').read_text(encoding='utf-8')
        for phrase in ('I have a Jibo.', 'I want to try OpenJibo.',
                       'does not change or convert a physical robot',
                       'Managed enrollment is closed.', 'www.jiborevival.com'):
            self.assertIn(phrase, home)
        page = (ROOT / 'downloads.html').read_text(encoding='utf-8')
        for anchor in ('check', 'prepare', 'launch', 'verify', 'help'):
            self.assertIn(f'id="{anchor}"', page)
        verify = page.split('id="verify"', 1)[1].split('</section>', 1)[0]
        self.assertIn('integration-transfer-runtime-preview-20261103.md#recorded-acceptance', verify)
        self.assertNotIn('published-starter-provenance-20261006.md', verify)
        for phrase in ('Keep this terminal open', 'health_passed',
                       'The <code>--plan</code> output alone does not verify',
                       'Keep it—especially its private settings and data'):
            self.assertIn(phrase, page)

    def test_setup_options_offer_os_guides_and_community_fallbacks(self):
        home = (ROOT / 'index.html').read_text(encoding='utf-8')
        self.assertIn('href="downloads.html#setup-options"', home)
        self.assertIn('platform-setup-guide.md#recover-after-setup-fails', home)
        self.assertNotIn('://jiborevived.com/', home)
        self.assertNotIn('public DNS setup is still pending', home)
        hosting = home.split('id="hosting"', 1)[1].split('</section>', 1)[0]
        self.assertIn('href="https://cloud.openjibo.com/"', hosting)
        self.assertIn('href="https://servers.jiborevival.com/"', hosting)
        page = (ROOT / 'downloads.html').read_text(encoding='utf-8')
        self.assertNotIn('://jiborevived.com/', page)
        options = page.split('id="setup-options"', 1)[1].split('</section>', 1)[0]
        for link in ('href="#check"', 'href="#windows-preview"', 'href="#preview-recovery"',
                     'platform-setup-guide.md#linux-arm64-setup',
                     'platform-setup-guide.md#macos-setup',
                     'platform-setup-guide.md#choose-the-backup-that-matches-your-task',
                     'platform-setup-guide.md#recover-after-setup-fails',
                     'href="#conversion-demo"',
                     'https://www.jiborevival.com/', 'https://servers.jiborevival.com/',
                     'href="https://cloud.openjibo.com/"',
                     'href="https://cloud.openjibo.com/beta"'):
            self.assertIn(link, options)
        for limit in ('experimental build from source', 'Signed previews are x86-64.', 'with sample inputs',
                      'Managed enrollment is closed.'):
            self.assertIn(limit, options)
        guide = (ROOT.parents[1] / 'docs/platform-setup-guide.md').read_text(encoding='utf-8')
        for heading in ('### Linux ARM64 setup', '### macOS setup', '### Choose the backup that matches your task',
                        '## Recover after setup fails'):
            self.assertIn(heading, guide.splitlines())

    def test_guided_commands_keep_fresh_names_and_nondestructive_stop(self):
        page = Page()
        page.feed((ROOT / 'downloads.html').read_text(encoding='utf-8'))
        check = page.commands['check-command']
        prepare = page.commands['prepare-command']
        launch = page.commands['launch-command']
        health = page.commands['health-command']
        stop = page.commands['stop-command']
        resume = page.commands['resume-command']
        self.assertIn('preview_project="openjibo-preview-$(date -u +%Y%m%d%H%M%S)"', prepare)
        self.assertIn('preview_dir="$HOME/Downloads/$preview_project"', prepare)
        self.assertIn('preview_tools_dir="$PWD"', prepare)
        self.assertNotIn('git --version', check)
        for command in (prepare, launch, stop, resume):
            self.assertIn('cd "${preview_tools_dir:?', command)
            self.assertNotIn('$HOME/JiboExperiments', command)
        self.assertIn("sudo -v", check)
        self.assertIn("local_docker context inspect", check)
        self.assertIn("if [[ $endpoint != unix:///?* ]]", check)
        self.assertIn('local_docker --host "$endpoint" info >/dev/null', check)
        self.assertIn('local_docker --host "$endpoint" compose version', check)
        self.assertLess(check.index("if [[ $endpoint"), check.index('local_docker --host'))
        self.assertIn('--destination "$preview_dir" --plan', prepare)
        self.assertIn('--destination "$preview_dir" --download-with-gh', prepare)
        self.assertIn('--directory "$preview_dir"', launch)
        self.assertTrue(launch.startswith('preview_port=8093\n'))
        self.assertEqual(launch.count('--project "$preview_project" --port "$preview_port"'), 2)
        self.assertIn("http://127.0.0.1:%s/health", launch)
        self.assertIn('http://127.0.0.1:${preview_port:?Run step 3 in this terminal first}/health', health)
        self.assertIn('${preview_dir:?Run step 2 in this terminal first}', launch)
        self.assertIn('python3 -I -B scripts/cloud/launch-published-starter.py', stop)
        self.assertIn('--directory "$preview_dir" --project "$preview_project"', stop)
        self.assertIn('--port "${preview_port:?Use the original preview port}" --sudo-docker --stop', stop)
        self.assertIn('--directory "${preview_dir:?Use the original preview directory}"', resume)
        self.assertIn('--project "${preview_project:?Use the original preview project}"', resume)
        self.assertIn('--port "${preview_port:?Use the original preview port}" --sudo-docker --resume', resume)
        html = (ROOT / 'downloads.html').read_text(encoding='utf-8')
        self.assertIn('preview_port=8094</code> in your terminal', html)
        self.assertIn('keeps PostgreSQL running during capture', html)
        recovery = (ROOT.parents[1] / 'docs/self-hosted-recovery.md').read_text(encoding='utf-8')
        self.assertIn('## Verify bytes before recovery', recovery)
        self.assertIn('--port "${preview_port:?Use the original preview port}" --sudo-docker --resume', recovery)
        for command in page.commands.values():
            self.assertNotRegex(command, r'\b(?:rm|prune)\b|down\s+-v|curl[^\n]*\|\s*(?:sh|bash)')

    def test_copy_controls_without_a_real_clipboard(self):
        node = shutil.which('node')
        if not node:
            self.skipTest('Node is required for the copy-control behavior check')
        raw = (ROOT / 'downloads.html').read_text(encoding='utf-8')
        script = re.search(r'<script>([\s\S]*?)</script>', raw).group(1)
        harness = r'''
const vm = require('node:vm');
const script = JSON.parse(process.argv[1]);
(async () => {
  for (const scenario of ['success','windows','denied','insecure']) {
    let copied = null, callback = null;
    const button = {hidden:true,dataset:{copy:'command'},addEventListener:(_,fn)=>callback=fn};
    const status = {textContent:''};
    const windowsStatus = {textContent:''};
    if(scenario==='windows')Object.assign(button.dataset,{shell:'PowerShell',status:'windows-copy-status'});
    const context = {window:{isSecureContext:scenario!=='insecure',setTimeout:()=>{}},
      navigator:{clipboard:{writeText:async text=>{if(scenario==='denied')throw Error('denied');copied=text;}}},
      document:{querySelectorAll:()=>[button],getElementById:id=>id==='command'?{textContent:'safe test command'}
        :id==='windows-copy-status'?windowsStatus:status}};
    vm.runInNewContext(script,context);
    if(scenario==='insecure'){if(!button.hidden||callback)throw Error('insecure copy exposed');continue;}
    if(button.hidden||!callback)throw Error('copy unavailable');
    await callback();
    if(scenario==='success'&&(copied!=='safe test command'||!status.textContent.includes('copied')))throw Error('copy failed');
    if(scenario==='windows'&&(copied!=='safe test command'||!windowsStatus.textContent.includes('PowerShell')
      ||status.textContent))throw Error('wrong Windows copy announcement');
    if(scenario==='denied'&&!status.textContent.includes('manually'))throw Error('missing fallback');
  }
})().catch(error=>{console.error(error.message);process.exitCode=1});
'''
        result = subprocess.run([node, '-e', harness, json.dumps(script)],
                                text=True, capture_output=True, timeout=15)
        self.assertEqual(result.returncode, 0, result.stderr)

    def test_guided_commands_have_valid_bash_syntax(self):
        git_bash = Path(os.environ.get('ProgramFiles', 'C:/Program Files')) / 'Git/bin/bash.exe'
        bash = str(git_bash) if git_bash.is_file() else shutil.which('bash')
        if not bash:
            self.skipTest('Bash is required for command syntax checks')
        parsed = Page()
        parsed.feed((ROOT / 'downloads.html').read_text(encoding='utf-8'))
        for name, command in parsed.commands.items():
            if name.startswith('windows-'):
                continue
            with self.subTest(command=name):
                result = subprocess.run([bash, '-n'], input=command, text=True,
                                        capture_output=True, timeout=15)
                self.assertEqual(result.returncode, 0, result.stderr)

    def test_standalone_tools_download_pins_one_reviewed_zip(self):
        page = Page()
        page.feed((ROOT / "downloads.html").read_text(encoding="utf-8"))
        release = "https://github.com/transcendentsoftware-jd/JiboExperiments/releases"
        self.assertIn(f"{release}/download/preview-tools-03b4da030a59/openjibo-preview-tools-03b4da030a59.zip",
                      page.links)
        self.assertIn(f"{release}/tag/preview-tools-03b4da030a59", page.links)
        self.assertIn(
            "https://github.com/transcendentsoftware-jd/JiboExperiments/blob/"
            "03b4da030a596a62197f6accd167804c424d1fd3/OpenJibo/docs/standalone-preview-tools.md",
            page.links,
        )
        for name in ("standalone-unpack-command", "windows-standalone-unpack-command"):
            command = page.commands[name]
            self.assertIn("openjibo-preview-tools-03b4da030a59.zip", command)
            self.assertIn("7f1397f103786ade863ac580106d5483201e3e31830c30950f6e48f03881cea5", command)
            self.assertNotIn("git clone", command)
        self.assertIn("Expand-Archive", page.commands["windows-standalone-unpack-command"])

    def test_standalone_linux_command_verifies_bytes_before_unpacking(self):
        bash = shutil.which("bash")
        if not bash or os.name == "nt" or not shutil.which("python3"):
            self.skipTest("Linux Bash and python3 are required for the extracted-tools test")
        page = Page()
        page.feed((ROOT / "downloads.html").read_text(encoding="utf-8"))
        command = page.commands["standalone-unpack-command"]
        expected = "7f1397f103786ade863ac580106d5483201e3e31830c30950f6e48f03881cea5"
        with tempfile.TemporaryDirectory() as tmp:
            directory = Path(tmp)
            archive = directory / "openjibo-preview-tools-03b4da030a59.zip"
            with zipfile.ZipFile(archive, "w") as fixture:
                fixture.writestr("README.md", "Synthetic preview tools fixture")
            refusal = subprocess.run([bash, "-c", command], cwd=directory, capture_output=True, timeout=15)
            self.assertNotEqual(refusal.returncode, 0)
            self.assertEqual(list(directory.iterdir()), [archive])
            fixture_hash = hashlib.sha256(archive.read_bytes()).hexdigest()
            accepted = subprocess.run([bash, "-c", command.replace(expected, fixture_hash)],
                                      cwd=directory, capture_output=True, timeout=15)
            self.assertEqual(accepted.returncode, 0, accepted.stderr)
            self.assertEqual(len(list(directory.glob("openjibo-preview-tools.*/README.md"))), 1)

    def test_copied_linux_check_gates_platform_tools_and_daemon_access(self):
        git_bash = Path(os.environ.get('ProgramFiles', 'C:/Program Files')) / 'Git/bin/bash.exe'
        bash = str(git_bash) if git_bash.is_file() else shutil.which('bash')
        if not bash:
            self.skipTest('Bash is required to exercise the copied Linux check')
        page = Page()
        page.feed((ROOT / 'downloads.html').read_text(encoding='utf-8'))
        scenario = """
uname() {
  case $1 in
    -s) printf '%s\\n' "$TEST_SYSTEM" ;;
    -m) printf '%s\\n' "$TEST_MACHINE" ;;
    *) return 19 ;;
  esac
}
git() { :; }
python3() { :; }
openssl() { :; }
gh() { [[ $TEST_ATTESTATION == yes ]]; }
sudo() {
  if [[ $1 == -v ]]; then echo 'sudo-validated'; return 0; fi
  if [[ $* == *'docker context inspect'* ]]; then
    printf '%s\\n' "$TEST_ENDPOINT"
    return 0
  fi
  if [[ $* == *'--host unix:///var/run/docker.sock info'* ]]; then
    echo 'daemon-contacted' >&2
    return 0
  fi
  if [[ $* == *'--host unix:///var/run/docker.sock compose version --short'* ]]; then
    printf '%s\\n' "$TEST_COMPOSE"
    return 0
  fi
  echo 'Unexpected Docker invocation' >&2
  return 19
}
"""
        local = 'unix:///var/run/docker.sock'
        cases = (
            ('Linux', 'x86_64', 'yes', local, '2.24.4', None, True, True),
            ('Linux', 'amd64', 'yes', local, 'v2.25.0-desktop.1', None, True, True),
            ('Linux', 'aarch64', 'yes', local, '2.24.4', 'Linux x86-64', False, False),
            ('Darwin', 'x86_64', 'yes', local, '2.24.4', 'Linux x86-64', False, False),
            ('Linux', 'x86_64', 'no', local, '2.24.4', 'gh attestation verify', False, False),
            ('Linux', 'x86_64', 'yes', 'ssh://another-machine', '2.24.4', 'Select a local Docker context', True, False),
            ('Linux', 'x86_64', 'yes', local, '2.24.3', 'Docker Compose 2.24.4 or newer', True, False),
            ('Linux', 'x86_64', 'yes', local, 'unrecognized', 'Docker Compose 2.24.4 or newer', True, False),
        )
        for system, machine, attestation, endpoint, compose, error, sudo, daemon in cases:
            with self.subTest(system=system, machine=machine, endpoint=endpoint, compose=compose, error=error):
                result = subprocess.run([bash], input=scenario + page.commands['check-command'],
                                        env={**os.environ, 'TEST_SYSTEM': system, 'TEST_MACHINE': machine,
                                             'TEST_ATTESTATION': attestation, 'TEST_ENDPOINT': endpoint,
                                             'TEST_COMPOSE': compose}, text=True,
                                        capture_output=True, timeout=15)
                self.assertNotIn('Unexpected Docker invocation', result.stderr)
                self.assertNotIn(endpoint, result.stderr)
                self.assertEqual('sudo-validated' in result.stdout, sudo)
                self.assertEqual('daemon-contacted' in result.stderr, daemon)
                if error:
                    self.assertEqual(result.returncode, 1)
                    self.assertIn(error, result.stderr)
                    self.assertNotIn('Tool checks completed.', result.stdout)
                else:
                    self.assertEqual(result.returncode, 0, result.stderr)
                    self.assertIn('Tool checks completed.', result.stdout)

    def test_windows_guide_checks_before_starting_a_fresh_preview(self):
        powershell = shutil.which('powershell.exe') or shutil.which('pwsh')
        if not powershell:
            self.skipTest('PowerShell is required to exercise the Windows guide')
        guide = ROOT.parents[1] / 'docs/windows-portable-runtime-preview-20261103.md'
        commands = dict(re.findall(r'## (Prepare and check|Start and verify)\n.*?'
                                   r'\x60{3}powershell\n(.*?)\n\x60{3}',
                                   guide.read_text(encoding='utf-8'), re.S))
        self.assertEqual(set(commands), {'Prepare and check', 'Start and verify'})
        page = Page()
        page.feed((ROOT / 'downloads.html').read_text(encoding='utf-8'))
        prepare_command = page.commands['windows-prepare-command']
        start_command = page.commands['windows-start-command']
        self.assertEqual(prepare_command, commands['Prepare and check'])
        self.assertEqual(start_command, commands['Start and verify'])
        harness = r'''
param($Prepare, $Start, $Scenario)
$ErrorActionPreference = 'Stop'
$script:calls = @()
function py {
    $global:LASTEXITCODE = 0
    if ($args -contains '--destination') {
        $script:calls += 'prepare'
        $destination = $args[[array]::IndexOf($args, '--destination') + 1]
        if ([IO.Directory]::Exists($destination) -or
            -not [IO.Directory]::Exists([IO.Path]::GetDirectoryName($destination)) -or
            $destination -notlike "$env:LOCALAPPDATA*" -or
            $args -notcontains 'runtime-preview-41768412801' -or $args -notcontains 'portable') {
            throw 'Invalid fresh preview destination or release.'
        }
        if ($Scenario -eq 'download-failed') { $global:LASTEXITCODE = 1; return }
        if ($Scenario -eq 'unverified') {
            '{"provenance_verified":false,"docker_started":false}'
            return
        }
        [IO.Directory]::CreateDirectory($destination) | Out-Null
        '{"provenance_verified":true,"docker_started":false}'
    } elseif ($args -contains '--directory') {
        $directory = $args[[array]::IndexOf($args, '--directory') + 1]
        $project = $args[[array]::IndexOf($args, '--project') + 1]
        if ($directory -ne $previewDir -or (Split-Path -Leaf $directory) -ne $project) {
            throw 'Preview project identity changed.'
        }
        if ($args -contains '--start') {
            $script:calls += 'start'
            '{"health_passed":true}'
        } else {
            $script:calls += 'check'
            if ($Scenario -eq 'check-failed') { $global:LASTEXITCODE = 1; return }
            '{"checked":true,"docker_started":false}'
        }
    } else {
        throw 'Unrecognized Python command.'
    }
}

try { . $Prepare | Out-Null } catch {
    if ($Scenario -eq 'good' -or $_.Exception.Message -notmatch '^Preview preparation failed|^Expected verified provenance|^Preview preflight failed') {
        throw
    }
}
try {
    . $Start | Out-Null
    if ($Scenario -ne 'good') { throw 'Startup should have been refused.' }
} catch {
    if ($Scenario -eq 'good' -or $_.Exception.Message -notmatch '^Complete Prepare and check') { throw }
}
$script:calls -join ','
'''
        with tempfile.TemporaryDirectory(prefix='Open Jibo Windows guide ') as directory:
            root = Path(directory)
            env = dict(os.environ, LOCALAPPDATA=directory)
            fixture = root / 'fixture.ps1'
            fixture.write_text(harness, encoding='utf-8')
            prepare = root / 'prepare.ps1'
            prepare.write_text(prepare_command, encoding='utf-8')
            start = root / 'start.ps1'
            start.write_text(start_command, encoding='utf-8')
            for scenario, expected in (
                ('download-failed', 'prepare'),
                ('unverified', 'prepare'),
                ('check-failed', 'prepare,check'),
                ('good', 'prepare,check,start'),
            ):
                with self.subTest(scenario=scenario):
                    result = subprocess.run([powershell, '-NoProfile', '-NonInteractive',
                                             '-ExecutionPolicy', 'Bypass', '-File', str(fixture),
                                             str(prepare), str(start), scenario], env=env, cwd=root,
                                            text=True, capture_output=True, timeout=25)
                    self.assertEqual(result.returncode, 0, result.stderr)
                    self.assertEqual(result.stdout.strip(), expected)

    def test_core_text_colors_meet_normal_text_contrast(self):
        css = (ROOT / 'site.css').read_text(encoding='utf-8')
        colors = dict(re.findall(r'--([a-z]+):\s*(#[0-9a-f]{6})', css))

        def luminance(value):
            channels = [int(value[i:i + 2], 16) / 255 for i in (1, 3, 5)]
            linear = [c / 12.92 if c <= .04045 else ((c + .055) / 1.055) ** 2.4 for c in channels]
            return sum(c * w for c, w in zip(linear, (.2126, .7152, .0722)))

        for foreground, background in [('ink', 'paper'), ('muted', 'paper'),
                                      ('accent', 'paper'), ('white', 'ink'),
                                      ('muted', 'mint')]:
            with self.subTest(foreground=foreground, background=background):
                values = sorted([luminance(colors[foreground]), luminance(colors[background])])
                self.assertGreaterEqual((values[1] + .05) / (values[0] + .05), 4.5)

    def test_robot_illustration_preserves_owner_reference_features(self):
        home = (ROOT / 'index.html').read_text(encoding='utf-8')
        raw = re.search(r'<svg class="robot-art"[\s\S]*?</svg>', home).group(0)
        svg = ET.fromstring(raw)
        self.assertEqual(svg.attrib['viewBox'], '0 0 460 460')
        self.assertEqual(svg.attrib['role'], 'img')
        features = {element.attrib['id']: element for element in svg.iter() if 'id' in element.attrib}
        self.assertEqual(features['jibo-round-face'].tag, 'circle')
        self.assertEqual(len([element for element in svg.iter('circle')
                              if element.attrib.get('class') == 'jibo-camera']), 2)
        self.assertIn('jibo-white-body', features)
        self.assertIn('jibo-lower-body', features)
        for reference in re.findall(r'url\(#([^)]+)\)', raw):
            self.assertIn(reference, features)
        self.assertNotIn('codex-clipboard', home)


if __name__ == "__main__":
    unittest.main()
