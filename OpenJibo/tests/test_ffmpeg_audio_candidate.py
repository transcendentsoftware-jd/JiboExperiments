import importlib.util
import array
from pathlib import Path
import sys
import tempfile
import unittest
import wave

ROOT = Path(__file__).resolve().parents[2]
spec = importlib.util.spec_from_file_location("probe", ROOT / "OpenJibo/scripts/cloud/probe-ffmpeg-audio-candidate.py")
probe = importlib.util.module_from_spec(spec)
spec.loader.exec_module(probe)


class AudioCandidateTests(unittest.TestCase):
    def test_existing_builds_remain_distro_and_audio_is_separate(self):
        dockerfile = (ROOT / "OpenJibo/Dockerfile").read_text()
        self.assertIn("ARG FFMPEG_PROFILE=distro", dockerfile)
        self.assertIn("AS ffmpeg-distro", dockerfile)
        self.assertIn("AS ffmpeg-audio", dockerfile)
        self.assertIn("FROM ffmpeg-${FFMPEG_PROFILE} AS runtime", dockerfile)
        audio = dockerfile.split("AS ffmpeg-audio\n", 1)[1].split("FROM ffmpeg-${", 1)[0]
        self.assertNotIn("install -y --no-install-recommends ffmpeg", audio)
        self.assertIn("/usr/share/openjibo-ffmpeg", audio)
        publication = (ROOT / ".github/workflows/openjibo-runtime-preview-publish.yml").read_text()
        self.assertNotIn("FFMPEG_PROFILE=audio", publication)
        self.assertIn("default: distro", publication)
        self.assertIn('--build-arg FFMPEG_PROFILE="$FFMPEG_PROFILE"', publication)
        self.assertIn('org.openjibo.ffmpeg-profile=$FFMPEG_PROFILE', publication)
        self.assertIn('sbom-path: release-evidence/runtime.spdx.json', publication)
        verification = (ROOT / ".github/workflows/openjibo-runtime-preview-verify.yml").read_text()
        self.assertIn('default: legacy', verification)
        self.assertIn('--predicate-type https://spdx.dev/Document/v2.3', verification)
        self.assertIn('sha256sum --check SOURCE-SHA256SUMS', verification)

    def test_source_and_signer_pins_precede_extraction_and_compile(self):
        script = (ROOT / "OpenJibo/scripts/cloud/build-ffmpeg-audio.sh").read_text()
        self.assertIn("version=6.1.6", script)
        self.assertIn("FCF986EA15E6E293A5644F10B4322F04D67658D8", script)
        for token in ("sha256sum --check SOURCE-SHA256SUMS", 'test "$actual" = "$fingerprint"',
                      '--verify "ffmpeg-$version.tar.xz.asc"', 'VALIDSIG $fingerprint'):
            self.assertLess(script.index(token), script.index("tar -xJf"))
        self.assertIn('--max-time 120', script)
        self.assertIn('make -j"$jobs"', script)
        self.assertIn('test "$jobs" -ge 1 && test "$jobs" -le 32', script)
        for name in ("SOURCE-SHA256SUMS", "source-signature-status.txt", "config.mak", "config.h",
                     "COPYING.LGPLv2.1", "LICENSE.md", "build-ffmpeg-audio.sh"):
            self.assertIn(name, script)

    def test_configuration_is_audio_only_with_runtime_filters(self):
        script = (ROOT / "OpenJibo/scripts/cloud/build-ffmpeg-audio.sh").read_text()
        for flag in ("--disable-everything", "--disable-autodetect", "--disable-network",
                     "--disable-gpl", "--disable-version3", "--disable-nonfree", "--enable-shared",
                     "--enable-decoder=opus,flac,pcm_s16le", "--enable-protocol=file,pipe",
                     "silenceremove,volume", "aresample", "--enable-muxer=wav,pcm_s16le"):
            self.assertIn(flag, script)
        for forbidden in ("--enable-gpl", "--enable-nonfree", "--enable-libopus", "--enable-libx264"):
            self.assertNotIn(forbidden, script)
        for path in (ROOT / "OpenJibo/src/Jibo.Cloud/dotnet/src/Jibo.Cloud.Infrastructure/Audio").glob("*BufferedAudioSttStrategy.cs"):
            if "FfmpegAudioPreprocessFilter" in path.read_text():
                self.assertIn(probe.FILTER, path.read_text())

    def test_candidate_workflow_cannot_publish_or_deploy(self):
        workflow = (ROOT / ".github/workflows/openjibo-ffmpeg-audio-candidate.yml").read_text()
        self.assertIn("--target ffmpeg-audio", workflow)
        self.assertIn("--network none --read-only", workflow)
        self.assertIn("--results evidence", workflow)
        for forbidden in ("docker push", "gh release", "az ", "packages: write", "contents: write", "secrets."):
            self.assertNotIn(forbidden, workflow)

    def test_full_runtime_acceptance_is_opt_in_and_azure_is_disabled(self):
        workflow = (ROOT / ".github/workflows/openjibo-speech-build-preview.yml").read_text()
        self.assertIn("options: [distro, audio]", workflow)
        self.assertIn("default: distro", workflow)
        self.assertIn('if: env.FFMPEG_PROFILE == \'audio\'', workflow)
        self.assertIn('--build-arg FFMPEG_PROFILE="$FFMPEG_PROFILE"', workflow)
        self.assertIn("--turns 3", workflow)
        self.assertIn("--mode authenticated --robots 2", workflow)
        self.assertIn("provider=whisper-server-buffered-audio", workflow)
        self.assertIn("-page_duration 100000", workflow)
        self.assertIn("compose --profile self-hosted down --volumes", workflow)
        self.assertIn("options: [portable, linux-x64]\n        default: portable", workflow)
        self.assertIn("portable:amd64|portable:arm64|linux-x64:amd64", workflow)
        self.assertIn('--build-arg OPENJIBO_APP_RUNTIME="$app_runtime"', workflow)
        self.assertIn('org.openjibo.application-publish=$APP_PUBLISH', workflow)
        self.assertLess(workflow.index('verify-runtime-app-publish.sh "openjibo-speech-preview:$CPU_PROFILE"'),
                        workflow.index("Exercise full local runtime with synthetic acoustic turns"))
        self.assertNotIn("docker push", workflow)
        overlay = (ROOT / "OpenJibo/scripts/cloud/compose-speech-audio-candidate.yml").read_text()
        self.assertIn('OpenJibo__Stt__EnableAzureSpeech: "false"', overlay)
        self.assertIn('"127.0.0.1:8080:8080"', overlay)
        self.assertIn("ports: !reset []", overlay)

    def test_native_arm64_rehearsal_has_a_single_portable_job(self):
        workflow = (ROOT / ".github/workflows/openjibo-speech-build-preview.yml").read_text()
        self.assertIn("options: [amd64, arm64]", workflow)
        self.assertIn("default: amd64", workflow)
        self.assertIn("'ubuntu-24.04-arm'", workflow)
        self.assertIn("""== 'arm64' && '["portable"]' || '["portable","avx2"]'""", workflow)
        self.assertIn("arm64:portable:aarch64", workflow)
        self.assertIn('test "$daemon_platform" = "linux/$TARGET_ARCH"', workflow)
        self.assertIn('--platform "linux/$TARGET_ARCH"', workflow)
        self.assertIn('grep -q " Platform=linux/$TARGET_ARCH$"', workflow)

    def test_arm64_publisher_binds_native_evidence_and_the_pushed_digest(self):
        workflow = (ROOT / ".github/workflows/openjibo-runtime-preview-publish.yml").read_text()
        self.assertIn("default: amd64", workflow)
        self.assertIn("arm64:portable:aarch64", workflow)
        self.assertIn("test \"$FFMPEG_PROFILE\" = audio", workflow)
        self.assertIn(".path == $path and .head_sha == $sha", workflow)
        self.assertIn("restoredStackRestartPassed == true", workflow)
        self.assertIn(".phraseMatched == true and .cloudInstruction == true", workflow)
        self.assertLess(workflow.index('require_run "$ARM64_SOURCE_RUN"'), workflow.index("docker/login-action@"))
        self.assertEqual(workflow.count('docker push "$tag"'), 1)
        self.assertIn('docker pull --platform "linux/$TARGET_ARCH" "$reference"', workflow)
        self.assertIn('test "$(docker image inspect "$reference" --format \'{{.Id}}\')" = "$built_id"', workflow)
        self.assertIn('test "$platform" = "linux/$TARGET_ARCH"', workflow)
        self.assertIn('platform_args=(--runtime-platform linux/arm64)', workflow)
        self.assertIn('.declared_runtime_platform == "linux/arm64"', workflow)

    def test_optional_linux_x64_publish_is_verified_before_push_and_after_pull(self):
        publisher = (ROOT / ".github/workflows/openjibo-runtime-preview-publish.yml").read_text()
        verifier = (ROOT / ".github/workflows/openjibo-runtime-preview-verify.yml").read_text()
        self.assertIn("options: [portable, linux-x64]\n        default: portable", publisher)
        self.assertIn("portable:amd64|portable:arm64|linux-x64:amd64", publisher)
        self.assertIn('--build-arg OPENJIBO_APP_RUNTIME="$app_runtime"', publisher)
        self.assertIn('org.openjibo.application-publish=$APP_PUBLISH', publisher)
        self.assertLess(publisher.index('verify-runtime-app-publish.sh "$tag"'), publisher.index('docker push "$tag"'))
        self.assertIn("options: [legacy, portable, linux-x64]\n        default: legacy", verifier)
        self.assertIn('verify-runtime-app-publish.sh "$IMAGE@$digest" "$APP_PUBLISH"', verifier)
        self.assertIn('cmp "$directory/application-publish.json" "verification/$profile-application-publish.json"',
                      verifier)

    def test_comparison_detects_duration_or_content_regressions(self):
        pcm = [1000, -1000] * 8000
        self.assertEqual(probe.compare(pcm, pcm)["normalized_rmse"], 0)
        with self.assertRaises(ValueError):
            probe.compare(pcm, pcm[:-321])
        with self.assertRaises(ValueError):
            probe.compare(pcm, [-value for value in pcm])
        args = probe.convert_args("raw.pcm", "output.wav")
        self.assertEqual(args[:7], ["-y", "-f", "s16le", "-ar", "48000", "-ac", "2"])
        self.assertIn(probe.FILTER, args)

    def test_fixture_duration_includes_stop_detection_interval(self):
        with tempfile.TemporaryDirectory() as temp:
            output = Path(temp) / "fixture.wav"
            for count, expected in ((24000, True), (16000, False), (32000, False)):
                samples = array.array("h", [2000, -2000] * (count // 2))
                if sys.byteorder != "little":
                    samples.byteswap()
                with wave.open(str(output), "wb") as wav:
                    wav.setnchannels(1)
                    wav.setsampwidth(2)
                    wav.setframerate(16000)
                    wav.writeframes(samples.tobytes())
                if expected:
                    self.assertEqual(len(probe.read_pcm(output)), count)
                else:
                    with self.assertRaises(ValueError):
                        probe.read_pcm(output)


if __name__ == "__main__":
    unittest.main()
