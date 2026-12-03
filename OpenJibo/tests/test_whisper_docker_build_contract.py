"""Offline checks for the distributable Whisper build settings."""

from pathlib import Path
import re
import unittest
import importlib.util


DOCKERFILE = Path(__file__).resolve().parents[1] / "Dockerfile"


class WhisperDockerBuildContractTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        dockerfile = DOCKERFILE.read_text(encoding="utf-8")
        cls.whisper_stage = dockerfile.split("FROM build AS whisper-true", 1)[1].split(
            "FROM debian:bookworm-slim AS whisper-false", 1
        )[0]

    def test_parallelism_has_bounded_configurable_default(self):
        stage = self.whisper_stage
        self.assertRegex(stage, r"(?m)^ARG WHISPER_BUILD_JOBS=2$")
        self.assertIn('case "${WHISPER_BUILD_JOBS}" in', stage)
        self.assertIn("*[!0-9]*", stage)
        self.assertRegex(stage, r'\[ "\$\{WHISPER_BUILD_JOBS\}" -ge 1 \]')
        self.assertRegex(stage, r'\[ "\$\{WHISPER_BUILD_JOBS\}" -le 32 \]')
        self.assertIn('-j"${WHISPER_BUILD_JOBS}"', stage)
        self.assertNotIn("$(nproc)", stage)

    def test_release_ref_is_guarded_by_exact_commit_before_compilation(self):
        dockerfile = DOCKERFILE.read_text(encoding="utf-8")
        self.assertIn("ARG WHISPER_CPP_COMMIT=371b5a7561823ab2bb32142d2751e35e7534727b", dockerfile)
        stage = self.whisper_stage
        clone = stage.index("git clone")
        guard = stage.index('test "$(git -C /usr/bin/whisper.cpp rev-parse HEAD)" = "${WHISPER_CPP_COMMIT}"')
        archive = stage.index("git -C /usr/bin/whisper.cpp archive")
        compile = stage.index("cmake -S")
        self.assertLess(clone, guard)
        self.assertLess(guard, archive)
        self.assertLess(archive, compile)
        self.assertIn('test "${#WHISPER_CPP_COMMIT}" -eq 40', stage)
        self.assertIn("*[!0-9a-f]*", stage)
        self.assertIn("git -C /usr/bin/whisper.cpp diff --exit-code HEAD --", stage)
        self.assertIn("gzip -n /usr/bin/whisper.cpp/openjibo-source.tar", stage)
        self.assertIn("openjibo-source-commit.txt", stage)
        self.assertIn("openjibo-source-sha256.txt", stage)

    def test_cpu_build_does_not_require_builder_or_modern_x86_features(self):
        configure = re.search(r"cmake -S /usr/bin/whisper\.cpp .*?&& cmake --build", self.whisper_stage, re.S)
        self.assertIsNotNone(configure)
        self.assertIn("ARG WHISPER_CPU_PROFILE=portable", self.whisper_stage)
        self.assertIn("portable) w_sse42=OFF; w_avx=OFF; w_avx2=OFF ;;", self.whisper_stage)
        self.assertIn("-DGGML_NATIVE=OFF", configure.group())
        for option, variable in {
            "GGML_SSE42": "w_sse42",
            "GGML_AVX": "w_avx",
            "GGML_AVX2": "w_avx2",
            "GGML_FMA": "w_avx2",
            "GGML_F16C": "w_avx2",
            "GGML_BMI2": "w_avx2",
        }.items():
            with self.subTest(option=option):
                self.assertIn(f'-D{option}="${variable}"', configure.group())

    def test_optimized_profile_is_explicit_and_rejects_unknown_profiles(self):
        stage = self.whisper_stage
        self.assertIn('case "${WHISPER_CPU_PROFILE}" in', stage)
        self.assertRegex(stage, r'avx\) test "\$\(uname -m\)" = x86_64[^\n]+w_sse42=ON; w_avx=ON; w_avx2=OFF ;;')
        self.assertRegex(stage, r'avx2\) test "\$\(uname -m\)" = x86_64[^\n]+w_sse42=ON; w_avx=ON; w_avx2=ON ;;')
        self.assertIn("*) echo 'WHISPER_CPU_PROFILE must be portable, avx or avx2' >&2; exit 1 ;;", stage)
        self.assertNotIn("-DGGML_NATIVE=ON", stage)

    def test_runtime_library_path_is_explicit_and_checked_in_the_build(self):
        stage = self.whisper_stage
        self.assertIn("-DCMAKE_BUILD_WITH_INSTALL_RPATH=ON", stage)
        self.assertIn("-DCMAKE_INSTALL_RPATH=/usr/bin/whisper.cpp/build/bin", stage)
        self.assertIn('readelf -d "/usr/bin/whisper.cpp/build/bin/$binary"', stage)
        self.assertIn(r'\((RPATH|RUNPATH)\).*\[/usr/bin/whisper\.cpp/build/bin\]$', stage)

    def test_default_model_download_binds_payload_and_notice(self):
        stage = self.whisper_stage
        self.assertIn('if [ "$WHISPER_MODEL" = base.en ]; then', stage)
        self.assertIn(
            "/resolve/fb5ed9369c26eaf08392504d8446da431e0fffb9/ggml-base.en.bin", stage
        )
        self.assertIn(
            "a03779c86df3323075f5e796cb2ce5029f00ec8869eee3fdfb897afe36c6d002  ggml-base.en.bin", stage
        )
        self.assertIn(
            "b5d65a59060e68c4ff940e1eddfa6f94b2d68fdf58ed7f4dd57721c997e35e9d  OPENAI-WHISPER-LICENSE.txt",
            stage,
        )
        self.assertIn("| sha256sum -c -", stage)
        self.assertIn('bash /usr/bin/whisper.cpp/models/download-ggml-model.sh "$WHISPER_MODEL"', stage)

    def test_final_image_uses_the_staged_whisper_runtime(self):
        dockerfile = DOCKERFILE.read_text(encoding="utf-8")
        self.assertIn(
            'RUN sh /tmp/stage-whisper-runtime.sh /usr/bin/whisper.cpp /opt/openjibo-whisper-runtime "$WHISPER_MODEL"',
            self.whisper_stage,
        )
        self.assertIn(
            "COPY --from=whisper-stage /opt/openjibo-whisper-runtime /usr/bin/whisper.cpp",
            dockerfile,
        )
        self.assertNotIn("COPY --from=whisper-stage /usr/bin/whisper.cpp", dockerfile)

    def test_preview_workflows_preserve_and_check_source_evidence(self):
        root = DOCKERFILE.parent.parent
        for name in ("openjibo-runtime-preview-publish.yml", "openjibo-speech-build-preview.yml"):
            workflow = (root / ".github/workflows" / name).read_text(encoding="utf-8")
            with self.subTest(workflow=name):
                self.assertIn("docker create --network none", workflow)
                self.assertIn("whisper-source-commit.txt", workflow)
                self.assertIn("whisper-source.tar.gz", workflow)
                self.assertIn("whisper-source-sha256.txt", workflow)
                self.assertIn("models/OPENAI-WHISPER-LICENSE.txt", workflow)
                self.assertIn("whisper-model-license.txt | sha256sum --check --strict -", workflow)
                self.assertIn("grep -qx '371b5a7561823ab2bb32142d2751e35e7534727b'", workflow)
                self.assertRegex(workflow, r'test "\$\(sha256sum .*whisper-source.tar.gz.*\)" = "\$\(cut .*whisper-source-sha256.txt\)"')

    def test_preview_build_and_rehearsals_omit_the_legacy_mim_assets(self):
        root = DOCKERFILE.parent.parent
        dockerfile = DOCKERFILE.read_text(encoding="utf-8")
        self.assertEqual(dockerfile.count('"/p:IncludeLegacyMims=$INCLUDE_LEGACY_MIMS"'), 2)
        for name in (
            "openjibo-runtime-preview-publish.yml",
            "openjibo-speech-build-preview.yml",
            "openjibo-arm64-source-rehearsal.yml",
        ):
            with self.subTest(workflow=name):
                workflow = (root / ".github/workflows" / name).read_text(encoding="utf-8")
                self.assertIn("--build-arg INCLUDE_LEGACY_MIMS=false", workflow)
                self.assertIn('legacy=$(find /app -iname "*.mim" -print -quit)', workflow)
                self.assertIn('test -z "$legacy"', workflow)


class Avx2PreflightTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        path = DOCKERFILE.parent / "scripts/cloud/preflight-whisper-avx2.py"
        spec = importlib.util.spec_from_file_location("avx2_preflight", path)
        cls.module = importlib.util.module_from_spec(spec)
        spec.loader.exec_module(cls.module)

    def test_all_processors_must_support_required_flags(self):
        flags = " ".join(sorted(self.module.REQUIRED))
        good = f"processor : 0\nflags : {flags}\n\nprocessor : 1\nflags : {flags}"
        self.assertTrue(self.module.assess("Linux", "x86_64", good)["avx2_cpu_prerequisites_passed"])
        bad = good.replace("processor : 1\nflags :", "processor : 1\nunknown :")
        self.assertFalse(self.module.assess("Linux", "x86_64", bad)["avx2_cpu_prerequisites_passed"])

    def test_missing_evidence_and_other_platforms_fail_closed(self):
        flags = " ".join(sorted(self.module.REQUIRED))
        for system, machine, info in [("Linux", "x86_64", ""), ("Windows", "x86_64", f"processor:0\nflags:{flags}"), ("Linux", "aarch64", f"processor:0\nflags:{flags}")]:
            self.assertFalse(self.module.assess(system, machine, info)["avx2_cpu_prerequisites_passed"])

    def test_each_required_flag_is_checked(self):
        for absent in self.module.REQUIRED:
            flags = " ".join(sorted(self.module.REQUIRED - {absent}))
            result = self.module.assess("Linux", "x86_64", f"processor:0\nflags:{flags}")
            self.assertFalse(result["avx2_cpu_prerequisites_passed"])
            self.assertEqual([absent], result["missing_flags"])


if __name__ == "__main__":
    unittest.main()
