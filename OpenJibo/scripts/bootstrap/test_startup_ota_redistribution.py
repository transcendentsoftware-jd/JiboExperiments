import copy
import runpy
import unittest
from pathlib import Path


builder = runpy.run_path(str(Path(__file__).with_name("build-startup-ota-lab.py")))
verify_review = builder["verify_redistribution_review"]
sha256 = builder["sha256"]
json_bytes = builder["json_bytes"]


class StartupRedistributionReviewTests(unittest.TestCase):
    def setUp(self):
        self.files = {
            path.as_posix(): {
                "sourceSha256": sha256(path.as_posix().encode()),
                "license": "synthetic test license",
                "evidence": "synthetic evidence only",
                "redistributionApproved": True,
            }
            for path in builder["PAYLOAD"].values()
        }
        self.source = {
            "sourceRevision": "1" * 40,
            "bundleSha256": "2" * 64,
            "sourceFiles": {
                path: {"sha256": file["sourceSha256"]} for path, file in self.files.items()
            },
        }
        self.review = {
            "schema": "openjibo.startup-ota-redistribution-review.v1",
            "sourceRevision": self.source["sourceRevision"],
            "bundleSha256": self.source["bundleSha256"],
            "files": self.files,
        }

    def test_pinned_review_covers_all_inputs_without_claiming_release_readiness(self):
        raw = json_bytes(self.review)
        receipt = verify_review(raw, sha256(raw), self.source)
        self.assertTrue(receipt["redistributionReviewVerified"])
        self.assertEqual(receipt["reviewedFileCount"], len(self.files))
        self.assertEqual(receipt["redistributionReviewSha256"], sha256(raw))
        self.assertFalse(receipt["readyToDistribute"])
        self.assertNotIn("files", receipt)

    def test_refuses_unpinned_or_ambiguous_review_bytes(self):
        raw = json_bytes(self.review)
        with self.assertRaisesRegex(ValueError, "retained SHA-256"):
            verify_review(raw, "0" * 64, self.source)
        duplicate = raw.replace(b'{\n', b'{\n  "sourceRevision": "shadowed",\n', 1)
        with self.assertRaisesRegex(ValueError, "duplicate JSON keys"):
            verify_review(duplicate, sha256(duplicate), self.source)

    def test_refuses_a_different_bundle_revision_or_incomplete_file_decision(self):
        artwork = next(path for path in self.files if path.endswith(".png"))
        cases = {
            "different bundle": {"bundleSha256": "3" * 64},
            "different revision": {"sourceRevision": "4" * 40},
            "missing artwork": {"files": {path: value for path, value in self.files.items() if path != artwork}},
            "unexpected input": {"files": {**self.files, "extra": self.files[artwork]}},
        }
        for field, value in (
            ("sourceSha256", "5" * 64),
            ("redistributionApproved", False),
            ("redistributionApproved", 1),
            ("license", ""),
            ("evidence", " "),
        ):
            files = copy.deepcopy(self.files)
            files[artwork][field] = value
            cases[f"{field}={value!r}"] = {"files": files}
        for label, changes in cases.items():
            with self.subTest(label=label):
                raw = json_bytes({**self.review, **changes})
                with self.assertRaises(ValueError):
                    verify_review(raw, sha256(raw), self.source)


if __name__ == "__main__":
    unittest.main()
