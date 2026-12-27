"""Safety checks for explicit targeted preview preparation, without network."""
import hashlib
import importlib.util
import io
from pathlib import Path
import tempfile
import sys
import subprocess
import unittest
from unittest.mock import patch

ROOT = Path(__file__).resolve().parents[2]


def load(name, path):
    spec = importlib.util.spec_from_file_location(name, path)
    module = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(module)
    return module


installer = load("published_preparer", ROOT / "OpenJibo/scripts/cloud/prepare-published-starter.py")
builder = load("published_builder", ROOT / "OpenJibo/scripts/cloud/prepare-openjibo-starter-bundle.py")


class PublishedStarterTests(unittest.TestCase):
    def test_privacy_preview_exact_archives_require_signature_for_both_profiles(self):
        for profile in ('portable', 'avx2'):
            identity = installer.release_identity(installer.PRIVACY_VERSION, profile)
            self.assertEqual(identity['source_commit'], installer.PRIVACY_SOURCE_COMMIT)
            self.assertTrue(identity['release_zip_attested'])
            with tempfile.TemporaryDirectory() as temp:
                base = Path(temp)
                data = (ROOT / 'OpenJibo/tests/fixtures/published-starters' / identity['version'] /
                        f'starter-{profile}-preview.zip').read_bytes()
                # Actual immutable release bytes; current bundled documentation may evolve.
                self.assertEqual(hashlib.sha256(data).hexdigest(), identity['archive_sha256'])
                with patch.object(installer, 'verify_provenance', side_effect=ValueError('invalid signature')):
                    with self.assertRaises(ValueError):
                        installer.prepare(data, base / 'refused', version=installer.PRIVACY_VERSION, cpu_profile=profile)
                self.assertFalse((base / 'refused').exists())
                with patch.object(installer, 'verify_provenance') as verify:
                    report = installer.prepare(data, base / 'prepared', version=installer.PRIVACY_VERSION, cpu_profile=profile)
                verify.assert_called_once()
                self.assertTrue(report['provenance_verified'])
                self.assertEqual(report['runtime_image'], identity['runtime_image'])
                self.assertFalse((base / 'prepared' / '.env').exists())
        self.assertEqual(installer.release_identity(installer.VERSION)['runtime_image'], installer.IMAGE)
        with self.assertRaises(ValueError):
            installer.release_identity(installer.PRIVACY_VERSION, 'auto')

    def test_portal_preview_exact_archives_require_signature_for_both_profiles(self):
        for profile in ('portable', 'avx2'):
            identity = installer.release_identity(installer.PORTAL_VERSION, profile)
            self.assertEqual(identity['source_commit'], installer.PORTAL_SOURCE_COMMIT)
            self.assertTrue(identity['release_zip_attested'])
            with tempfile.TemporaryDirectory() as temp:
                base = Path(temp)
                data = (ROOT / 'OpenJibo/tests/fixtures/published-starters' / identity['version'] /
                        f'starter-{profile}-preview.zip').read_bytes()
                # Actual immutable release bytes; current bundled documentation may evolve.
                self.assertEqual(hashlib.sha256(data).hexdigest(), identity['archive_sha256'])
                with patch.object(installer, 'verify_provenance', side_effect=ValueError('invalid signature')):
                    with self.assertRaises(ValueError):
                        installer.prepare(data, base / 'refused', version=installer.PORTAL_VERSION, cpu_profile=profile)
                self.assertFalse((base / 'refused').exists())
                with patch.object(installer, 'verify_provenance') as verify:
                    report = installer.prepare(data, base / 'prepared', version=installer.PORTAL_VERSION, cpu_profile=profile)
                verify.assert_called_once()
                self.assertTrue(report['provenance_verified'])
                self.assertEqual(report['runtime_image'], identity['runtime_image'])
                self.assertFalse((base / 'prepared' / '.env').exists())
        self.assertEqual(installer.release_identity(installer.VERSION)['runtime_image'], installer.IMAGE)
        with self.assertRaises(ValueError):
            installer.release_identity(installer.PORTAL_VERSION, 'auto')

    def test_durable_preview_exact_archives_require_signature_for_both_profiles(self):
        for profile in ('portable', 'avx2'):
            identity = installer.release_identity(installer.DURABLE_VERSION, profile)
            self.assertEqual(identity['source_commit'], installer.DURABLE_SOURCE_COMMIT)
            self.assertTrue(identity['release_zip_attested'])
            with tempfile.TemporaryDirectory() as temp:
                base = Path(temp)
                data = (ROOT / 'OpenJibo/tests/fixtures/published-starters' / identity['version'] /
                        f'starter-{profile}-preview.zip').read_bytes()
                # Actual immutable release bytes; current bundled documentation may evolve.
                self.assertEqual(hashlib.sha256(data).hexdigest(), identity['archive_sha256'])
                with patch.object(installer, 'verify_provenance', side_effect=ValueError('invalid signature')):
                    with self.assertRaises(ValueError):
                        installer.prepare(data, base / 'refused', version=installer.DURABLE_VERSION, cpu_profile=profile)
                self.assertFalse((base / 'refused').exists())
                with patch.object(installer, 'verify_provenance') as verify:
                    report = installer.prepare(data, base / 'prepared', version=installer.DURABLE_VERSION, cpu_profile=profile)
                verify.assert_called_once()
                self.assertTrue(report['provenance_verified'])
                self.assertEqual(report['runtime_image'], identity['runtime_image'])
                self.assertFalse((base / 'prepared' / '.env').exists())
        self.assertEqual(installer.release_identity(installer.VERSION)['runtime_image'], installer.IMAGE)
        with self.assertRaises(ValueError):
            installer.release_identity(installer.DURABLE_VERSION, 'auto')

    def test_guarded_preview_is_explicit_signed_and_fail_closed(self):
        for profile in ('portable', 'avx2'):
            identity = installer.release_identity(installer.GUARDED_VERSION, profile)
            self.assertTrue(identity['release_zip_attested'])
            self.assertEqual(identity['source_commit'], installer.GUARDED_SOURCE_COMMIT)
            self.assertIn(f'/starter-{profile}-preview.zip', identity['url'])
            with tempfile.TemporaryDirectory() as temp:
                root = Path(temp)
                archive = root / 'fixture.zip'
                builder.write_bundle(ROOT, identity['runtime_image'], archive, cpu_profile=profile)
                data = archive.read_bytes()
                hash_name = 'GUARDED_AVX2_SHA256' if profile == 'avx2' else 'GUARDED_SHA256'
                with patch.object(installer, hash_name, hashlib.sha256(data).hexdigest()), patch.object(installer, 'verify_provenance', side_effect=ValueError('invalid signature')):
                    with self.assertRaises(ValueError):
                        installer.prepare(data, root / 'new', version=installer.GUARDED_VERSION, cpu_profile=profile)
                self.assertFalse((root / 'new').exists())
                with patch.object(installer, hash_name, hashlib.sha256(data).hexdigest()), patch.object(installer, 'verify_provenance') as verify:
                    result = installer.prepare(data, root / 'valid', version=installer.GUARDED_VERSION, cpu_profile=profile)
                    self.assertTrue(result['provenance_verified'])
                    self.assertEqual(result['runtime_image'], identity['runtime_image'])
                    self.assertFalse((root / 'valid' / '.env').exists())
                    verify.assert_called_once()
                wrong_profile = 'avx2' if profile == 'portable' else 'portable'
                builder.write_bundle(ROOT, identity['runtime_image'], root / 'wrong.zip', cpu_profile=wrong_profile)
                wrong = (root / 'wrong.zip').read_bytes()
                with patch.object(installer, hash_name, hashlib.sha256(wrong).hexdigest()), patch.object(installer, 'verify_provenance'), self.assertRaises(ValueError):
                    installer.prepare(wrong, root / 'wrong', version=installer.GUARDED_VERSION, cpu_profile=profile)
                self.assertFalse((root / 'wrong').exists())
        self.assertEqual(installer.release_identity(installer.VERSION)['runtime_image'], installer.IMAGE)
        with self.assertRaises(ValueError):
            installer.release_identity(installer.GUARDED_VERSION, 'auto')

    def test_reviewed_platform_distinguishes_portable_arm64_and_amd64(self):
        version = installer.GUARDED_VERSION
        identity = installer.release_identity(version)
        self.assertEqual(identity["runtime_platform"], "linux/amd64")
        for platform, declaration, other_platform in (
            ("linux/amd64", None, "linux/arm64"),
            ("linux/arm64", "linux/arm64", "linux/amd64"),
        ):
            with self.subTest(platform=platform), tempfile.TemporaryDirectory() as temp:
                root = Path(temp)
                archive = root / "portable.zip"
                builder.write_bundle(ROOT, identity["runtime_image"], archive, runtime_platform=declaration)
                data = archive.read_bytes()
                destination = root / "prepared"
                reviewed = dict(identity, archive_sha256=hashlib.sha256(data).hexdigest(),
                                runtime_platform=other_platform)

                with patch.object(installer, "release_identity", return_value=reviewed):
                    with patch.object(installer, "verify_provenance") as verify:
                        with self.assertRaisesRegex(ValueError, "Starter platform differs"):
                            installer.prepare(data, destination, version=version)
                        verify.assert_not_called()
                        self.assertFalse(destination.exists())

                        reviewed["runtime_platform"] = platform
                        result = installer.prepare(data, destination, version=version)
                        verify.assert_called_once_with(data, None, version)
                        self.assertEqual(result["runtime_platform"], platform)
                        self.assertTrue(result["provenance_verified"])
                        self.assertFalse(result["docker_started"])

    def test_avx2_is_explicit_signed_and_profile_bound(self):
        identity = installer.release_identity(installer.AUDIO_VERSION, 'avx2')
        self.assertTrue(identity['release_zip_attested'])
        self.assertEqual(identity['runtime_image'], installer.AUDIO_AVX2_IMAGE)
        self.assertIn('/starter-avx2-preview.zip', identity['url'])
        for version, profile in ((installer.VERSION, 'avx2'), (installer.SIGNED_VERSION, 'avx2'), (installer.AUDIO_VERSION, 'auto')):
            with self.assertRaises(ValueError):
                installer.release_identity(version, profile)
        with tempfile.TemporaryDirectory() as temp:
            root = Path(temp)
            archive = root / 'avx2.zip'
            builder.write_bundle(ROOT, installer.AUDIO_AVX2_IMAGE, archive, cpu_profile='avx2')
            data = archive.read_bytes()
            with patch.object(installer, 'AUDIO_AVX2_SHA256', hashlib.sha256(data).hexdigest()), patch.object(installer, 'verify_provenance') as verify:
                result = installer.prepare(data, root / 'prepared', version=installer.AUDIO_VERSION, cpu_profile='avx2')
                self.assertEqual(result['cpu_profile'], 'avx2')
                self.assertTrue(result['provenance_verified'])
                verify.assert_called_once_with(data, None, installer.AUDIO_VERSION, 'avx2')
            builder.write_bundle(ROOT, installer.AUDIO_AVX2_IMAGE, root / 'wrong.zip')
            wrong = (root / 'wrong.zip').read_bytes()
            with patch.object(installer, 'AUDIO_AVX2_SHA256', hashlib.sha256(wrong).hexdigest()), self.assertRaises(ValueError):
                installer.prepare(wrong, root / 'wrong', version=installer.AUDIO_VERSION, cpu_profile='avx2')
            self.assertFalse((root / 'wrong').exists())

    def test_audio_candidate_is_explicit_and_always_signed(self):
        identity = installer.release_identity(installer.AUDIO_VERSION)
        self.assertTrue(identity['release_zip_attested'])
        self.assertEqual(identity['runtime_image'], installer.AUDIO_IMAGE)
        self.assertEqual(identity['archive_sha256'], installer.AUDIO_SHA256)
        self.assertNotEqual(installer.AUDIO_IMAGE, installer.SIGNED_IMAGE)
        with tempfile.TemporaryDirectory() as temp:
            bundle = Path(temp) / 'audio.zip'
            builder.write_bundle(ROOT, installer.AUDIO_IMAGE, bundle)
            data = bundle.read_bytes()
            target = Path(temp) / 'new'
            with patch.object(installer, 'AUDIO_SHA256', hashlib.sha256(data).hexdigest()), patch.object(installer, 'verify_provenance', side_effect=ValueError('invalid signature')) as verify:
                with self.assertRaises(ValueError):
                    installer.prepare(data, target, version=installer.AUDIO_VERSION)
                verify.assert_called_once_with(data, None, installer.AUDIO_VERSION)
            self.assertFalse(target.exists())

    def test_old_cli_is_identified_as_prerequisite_failure(self):
        for result in (subprocess.CompletedProcess([], 1, "", 'unknown command "attestation"'),
                       subprocess.CompletedProcess([], 0, "--source-digest", "")):
            with patch.object(installer.subprocess, "run", return_value=result), self.assertRaises(installer.ProvenancePrerequisiteError):
                installer.check_provenance_cli()

    def test_supported_cli_is_accepted(self):
        help_text = "--source-digest --signer-workflow --deny-self-hosted-runners --cert-oidc-issuer --predicate-type --format --bundle --repo"
        with patch.object(installer.subprocess, "run", return_value=subprocess.CompletedProcess([], 0, help_text, "")):
            installer.check_provenance_cli()

    def test_reject_untrusted_redirects(self):
        for url in ("http://github.com/file", "https://evil.example/file", "https://github.com.evil.example/file", "https://user@github.com/file", "https://github.com:8443/file"):
            with self.subTest(url=url), self.assertRaises(ValueError):
                installer.trusted_url(url)

    def test_accept_release_hosts(self):
        for url in (installer.URL, "https://release-assets.githubusercontent.com/file?token=example"):
            self.assertEqual(installer.trusted_url(url), url)

    def test_bounded_download(self):
        for data in (b"", b"x" * (installer.LIMIT + 1)):
            with self.assertRaises(ValueError):
                installer.read_bounded(io.BytesIO(data))

    def test_corrupt_bundle_creates_nothing(self):
        with tempfile.TemporaryDirectory() as temp:
            target = Path(temp) / "new"
            with self.assertRaises(ValueError):
                installer.prepare(b"corrupt", target)
            self.assertFalse(target.exists())

    def test_verified_bundle_prepares_but_never_initializes_secrets(self):
        with tempfile.TemporaryDirectory() as temp:
            base = Path(temp)
            bundle = base / "fixture.zip"
            builder.write_bundle(ROOT, installer.IMAGE, bundle)
            data = bundle.read_bytes()
            with patch.object(installer, "SHA256", hashlib.sha256(data).hexdigest()):
                target = base / "new"
                result = installer.prepare(data, target)
                self.assertFalse(result["docker_started"])
                self.assertFalse(result["provenance_verified"])
                self.assertEqual(result["verification_policy"], "reviewed-preview-checksum-only")
                self.assertTrue((target / "docker-compose.yml").is_file())
                self.assertFalse((target / ".env").exists())
                if sys.platform != "win32":
                    self.assertEqual((target / "scripts/cloud/postgres-init").stat().st_mode & 0o777, 0o755)
                    self.assertEqual((target / "scripts/cloud/postgres-init/01-create-databases.sh").stat().st_mode & 0o777, 0o755)
                with self.assertRaises(ValueError):
                    installer.prepare(data, target)

    def test_wrong_profile_rejected_before_extraction(self):
        with tempfile.TemporaryDirectory() as temp:
            base = Path(temp)
            bundle = base / "fixture.zip"
            builder.write_bundle(ROOT, installer.IMAGE, bundle, cpu_profile="avx2")
            data = bundle.read_bytes()
            with patch.object(installer, "SHA256", hashlib.sha256(data).hexdigest()):
                with self.assertRaises(ValueError):
                    installer.prepare(data, base / "new")
            self.assertFalse((base / "new").exists())

    def test_provenance_failure_creates_no_destination(self):
        with tempfile.TemporaryDirectory() as temp:
            base = Path(temp)
            bundle = base / "fixture.zip"
            builder.write_bundle(ROOT, installer.IMAGE, bundle)
            data = bundle.read_bytes()
            target = base / "new"
            with patch.object(installer, "SHA256", hashlib.sha256(data).hexdigest()), patch.object(installer, "verify_provenance", side_effect=ValueError("missing signature")) as verify:
                with self.assertRaises(ValueError):
                    installer.prepare(data, target, require_provenance=True)
                verify.assert_called_once_with(data, None, installer.VERSION)
            self.assertFalse(target.exists())

    def test_signed_policy_verifies_before_extraction(self):
        with tempfile.TemporaryDirectory() as temp:
            base = Path(temp)
            bundle = base / "fixture.zip"
            builder.write_bundle(ROOT, installer.IMAGE, bundle)
            data = bundle.read_bytes()
            target = base / "new"
            proof = base / "proof.json"
            def verify(snapshot, attestation, version):
                self.assertFalse(target.exists())
                self.assertEqual(snapshot, data)
                self.assertEqual(attestation, proof)
                self.assertEqual(version, installer.VERSION)
            with patch.object(installer, "SHA256", hashlib.sha256(data).hexdigest()), patch.object(installer, "verify_provenance", side_effect=verify):
                result = installer.prepare(data, target, require_provenance=True, attestation=proof)
            self.assertTrue(result["provenance_verified"])
            self.assertEqual(result["verification_policy"], "signed-provenance")
            self.assertFalse((target / ".env").exists())

    def test_attestation_cannot_be_silently_ignored(self):
        with tempfile.TemporaryDirectory() as temp:
            target = Path(temp) / "new"
            with self.assertRaises(ValueError):
                installer.prepare(b"invalid", target, attestation=Path(temp) / "proof.json")
            self.assertFalse(target.exists())

    def test_signed_release_always_checks_provenance(self):
        with tempfile.TemporaryDirectory() as temp:
            base = Path(temp)
            bundle = base / "fixture.zip"
            builder.write_bundle(ROOT, installer.SIGNED_IMAGE, bundle)
            data = bundle.read_bytes()
            target = base / "new"
            with patch.object(installer, "SIGNED_SHA256", hashlib.sha256(data).hexdigest()), patch.object(installer, "verify_provenance") as verify:
                result = installer.prepare(data, target, version=installer.SIGNED_VERSION)
                verify.assert_called_once_with(data, None, installer.SIGNED_VERSION)
            self.assertTrue(result["provenance_verified"])
            self.assertEqual(result["runtime_image"], installer.SIGNED_IMAGE)

    def test_signed_release_signature_failure_cannot_downgrade(self):
        with tempfile.TemporaryDirectory() as temp:
            base = Path(temp)
            bundle = base / "fixture.zip"
            builder.write_bundle(ROOT, installer.SIGNED_IMAGE, bundle)
            data = bundle.read_bytes()
            target = base / "new"
            with patch.object(installer, "SIGNED_SHA256", hashlib.sha256(data).hexdigest()), patch.object(installer, "verify_provenance", side_effect=ValueError("signature failed")):
                with self.assertRaises(ValueError):
                    installer.prepare(data, target, require_provenance=False, version=installer.SIGNED_VERSION)
            self.assertFalse(target.exists())

    def test_github_cli_path_downloads_exact_signed_assets_and_attests_before_extraction(self):
        version = installer.PRIVACY_VERSION
        archive = ROOT / "OpenJibo/tests/fixtures/published-starters" / version / "starter-portable-preview.zip"
        with tempfile.TemporaryDirectory() as temp:
            target = Path(temp) / "new"
            def fetch(argv, **kwargs):
                self.assertEqual(argv[:6], ["gh", "release", "download", version, "--repo",
                                            "transcendentsoftware-jd/JiboExperiments"])
                self.assertEqual(argv[8:], ["--pattern", archive.name, "--pattern",
                                            "starter-portable-attestation.json"])
                output = Path(argv[7])
                (output / archive.name).write_bytes(archive.read_bytes())
                (output / "starter-portable-attestation.json").write_bytes(b"fixture proof")
                return subprocess.CompletedProcess(argv, 0)

            def verify(data, proof, requested_version):
                self.assertEqual(hashlib.sha256(data).hexdigest(), installer.PRIVACY_SHA256)
                self.assertEqual(proof.read_bytes(), b"fixture proof")
                self.assertEqual(requested_version, version)
                self.assertFalse(target.exists())

            with patch.object(installer.subprocess, "run", side_effect=fetch), \
                    patch.object(installer, "verify_provenance", side_effect=verify) as attested:
                result = installer.prepare_with_github_cli(target, version, "portable")
            self.assertTrue(result["provenance_verified"])
            attested.assert_called_once()
            self.assertFalse((target / ".env").exists())

    def test_github_cli_download_failure_does_not_prepare_or_downgrade(self):
        with tempfile.TemporaryDirectory() as temp:
            target = Path(temp) / "new"
            with patch.object(installer.subprocess, "run", return_value=subprocess.CompletedProcess([], 1)) as fetch:
                with self.assertRaises(ValueError):
                    installer.prepare_with_github_cli(target, installer.VERSION, "portable")
                fetch.assert_not_called()
                with self.assertRaises(RuntimeError):
                    installer.prepare_with_github_cli(target, installer.PRIVACY_VERSION, "portable")
            self.assertFalse(target.exists())

    def test_unknown_versions_cannot_supply_download_pins(self):
        for version in ("latest", "stable", "runtime-preview-999", "../other"):
            with self.subTest(version=version), self.assertRaises(ValueError):
                installer.release_identity(version)


if __name__ == "__main__":
    unittest.main()
