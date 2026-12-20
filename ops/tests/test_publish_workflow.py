"""publish-images.yml: a manual run must not build a commit CI has not passed.

The workflow's header promises that a release image is a build that passed CI
on main. The workflow_run trigger only fires on green CI, but a manual dispatch
had no such trigger behind it and built main's head as it stood.
"""
import pathlib
import re
import unittest

REPO = pathlib.Path(__file__).resolve().parents[2]
TEXT = (REPO / ".github" / "workflows" / "publish-images.yml").read_text()
BUILD = TEXT[TEXT.index("\n  build:"):TEXT.index("\n  promote:")]


class ManualRunGate(unittest.TestCase):
    def step_positions(self):
        gate = BUILD.index("name: Require green CI for a manual run")
        return gate, BUILD.index("docker/login-action"), BUILD.index("docker/build-push-action")

    def test_the_gate_runs_before_the_registry_login_and_the_build(self):
        gate, login, build = self.step_positions()
        self.assertLess(gate, login)
        self.assertLess(gate, build)

    def test_the_gate_applies_to_manual_runs_and_fails_closed(self):
        gate, login, _ = self.step_positions()
        step = BUILD[gate:login]
        self.assertIn("if: github.event_name == 'workflow_dispatch'", step)
        # A successful CI run for a PUSH of exactly this commit, nothing looser.
        self.assertRegex(step, r"workflows/ci\.yml/runs\?head_sha=\$sha&event=push&status=success")
        self.assertIn("set -euo pipefail", step)
        self.assertIn("exit 1", step)
        self.assertNotIn("continue-on-error", step)

    def test_the_workflow_may_read_actions_results(self):
        self.assertRegex(TEXT, r"(?m)^permissions:\n(?:  .*\n)*?  actions: read")

    def test_ci_is_the_workflow_file_the_gate_names(self):
        self.assertTrue((REPO / ".github" / "workflows" / "ci.yml").exists())
        self.assertRegex((REPO / ".github" / "workflows" / "ci.yml").read_text(), r"(?m)^  push:\n    branches: \[main\]")


class OnMainGate(unittest.TestCase):
    """head_branch is a tag's name for a tag push: a tag called `main` must not
    pass for the branch. Both build and attest check ancestry of the branch."""

    def gate(self, job_text, before):
        start = job_text.index("name: Require the commit to be on main")
        self.assertLess(start, job_text.index(before))
        step = job_text[start:job_text.index("\n      - ", start)]
        self.assertIn("git/ref/heads/main", step)
        self.assertRegex(step, r"compare/\$\{main\}\.\.\.")
        self.assertIn("identical|behind)", step)
        self.assertIn("exit 1", step)
        self.assertNotIn("continue-on-error", step)
        return step

    def test_build_checks_ancestry_before_login_or_any_repo_code(self):
        self.gate(BUILD, "docker/login-action")
        self.assertLess(BUILD.index("name: Require the commit to be on main"),
                        BUILD.index("name: Require green CI for a manual run"))

    def test_attest_checks_ancestry_of_the_event_commit_before_signing(self):
        attest = TEXT[TEXT.index("\n  attest:"):TEXT.index("\n  promote:")]
        step = self.gate(attest, "actions/attest@")
        self.assertIn("github.event.workflow_run.head_sha", step)
        self.assertNotIn("needs.build", step)


class Checkouts(unittest.TestCase):
    def test_no_checkout_names_a_ref_that_can_move_between_jobs(self):
        # github.ref on a manual run is refs/heads/main, resolved again by
        # each job: two architectures could build two different commits.
        refs = re.findall(r"(?m)^\s+ref: (.*)$", TEXT)
        self.assertTrue(refs)
        for ref in refs:
            self.assertNotIn("github.ref", ref)
            self.assertIn("github.sha", ref)

    def test_no_checkout_leaves_the_token_in_the_work_tree(self):
        steps = re.split(r"(?m)^      - ", TEXT)
        checkouts = [s for s in steps if s.startswith("uses: actions/checkout@")]
        self.assertEqual(len(checkouts), TEXT.count("actions/checkout@"))
        for step in checkouts:
            self.assertIn("persist-credentials: false", step)


class Attestation(unittest.TestCase):
    """The signing permission lives in a job that runs no repository code."""

    def jobs(self):
        body = TEXT[TEXT.index("\njobs:\n"):]
        parts = re.split(r"(?m)^  ([a-z][a-z0-9_-]*):\n", body)
        return dict(zip(parts[1::2], parts[2::2]))

    def test_only_the_attest_job_can_mint_an_oidc_token(self):
        jobs = self.jobs()
        self.assertIn("attest", jobs)
        self.assertNotRegex(TEXT[:TEXT.index("\njobs:\n")], r"id-token")
        for name, job in jobs.items():
            if name == "attest":
                self.assertIn("id-token: write", job)
            else:
                self.assertNotIn("id-token", job, name)

    def test_no_job_or_workflow_is_granted_everything(self):
        self.assertNotRegex(TEXT, r"permissions:\s*write-all")
        self.assertNotRegex(TEXT, r"permissions:\s*read-all")

    def test_the_attest_job_holds_exactly_the_permissions_it_needs(self):
        job = self.jobs()["attest"]
        block = re.search(r"(?m)^    permissions:\n((?:      .*\n)+)", job)
        self.assertIsNotNone(block)
        granted = {
            line.split("#")[0].strip()
            for line in block.group(1).splitlines()
            if line.split("#")[0].strip()
        }
        self.assertEqual(granted, {
            "contents: read", "packages: read", "id-token: write", "attestations: write",
        })

    def test_the_attest_job_runs_no_repository_code(self):
        job = self.jobs()["attest"]
        for forbidden in ("actions/checkout", "run: ./", "git clone", "git fetch", "curl ", "wget ", "bash ", "source "):
            self.assertNotIn(forbidden, job, forbidden)
        self.assertIn("actions/attest@", job)
        # Kept off GHCR: a pushed attestation is an untagged manifest the prune
        # would have to learn about. Any spelling of true.
        self.assertNotRegex(job, r"push-to-registry:\s*['\"]?(true|yes|on)")

    def test_what_attest_signs_comes_from_build_never_from_a_tag(self):
        job = self.jobs()["attest"]
        self.assertRegex(job, r"needs: \[build, merge\]")
        for key in ("app_amd64", "app_arm64", "mbsync_amd64", "mbsync_arm64"):
            self.assertIn(f"needs.build.outputs.{key}", job)
        # Manifests are fetched by digest and their bytes hashed here.
        self.assertIn("sha256sum", job)
        # No tag is ever resolved in this job.
        self.assertNotIn(":sha-", job)
        self.assertNotIn(":latest", job)
        self.assertNotIn("SHORT_SHA", job)


class Promote(unittest.TestCase):
    """A v* tag is added to a verified DIGEST, never copied from a tag by name."""

    PROMOTE = TEXT[TEXT.index("\n  promote:"):]

    def test_promote_verifies_the_attestation_with_an_exact_identity(self):
        self.assertIn("gh attestation verify", self.PROMOTE)
        self.assertIn("--cert-identity", self.PROMOTE)
        self.assertIn(".github/workflows/publish-images.yml@refs/heads/main", self.PROMOTE)
        self.assertIn("--deny-self-hosted-runners", self.PROMOTE)

    def test_nothing_uses_the_prefix_matching_signer_flag(self):
        # gh builds an unanchored regex from --signer-workflow, so a workflow
        # whose path merely starts with this one's would also pass.
        used = r"--signer-workflow[ =]\S"
        self.assertNotRegex(TEXT, used)
        self.assertNotRegex((REPO / "docs" / "deploy-docker.md").read_text(), used)

    def test_promote_binds_the_tag_commit_and_tags_by_digest(self):
        self.assertIn("org.opencontainers.image.revision", self.PROMOTE)
        self.assertIn('imagetools create --tag "$TARGET" "${IMAGE}@${DIGEST}"', self.PROMOTE)
        self.assertNotRegex(self.PROMOTE, r'imagetools create --tag "\$TARGET" "\$SOURCE"')

    def test_each_image_names_itself_and_promote_checks_the_name(self):
        # Both images of one commit share signer and revision, so only the
        # title tells mailvec's index from mailvec-mbsync's.
        self.assertIn("org.opencontainers.image.title=mailvec\n", BUILD)
        self.assertIn("org.opencontainers.image.title=mailvec-mbsync\n", BUILD)
        self.assertIn('TITLE="${IMAGE##*/}"', self.PROMOTE)
        self.assertIn("org.opencontainers.image.title", self.PROMOTE)
        self.assertIn('"${COMMIT} ${TITLE}"', self.PROMOTE)
        self.assertIn("org.opencontainers.image.title", (REPO / "docs" / "deploy-docker.md").read_text())

    def test_attestation_lookups_are_not_capped_at_the_default(self):
        # gh fetches 30 by default; anything with attestations:write can store
        # more than that for a digest and push the real one out of view.
        for text in (self.PROMOTE, (REPO / "docs" / "deploy-docker.md").read_text()):
            calls = re.findall(r"gh attestation verify \"?oci://.*?(?:`|>/dev/null)", text, re.S)
            self.assertTrue(calls)
            for call in calls:
                self.assertIn("--limit 1000", call)

    def test_short_shas_are_a_fixed_prefix_never_git_s_variable_abbreviation(self):
        self.assertNotRegex(TEXT, r"rev-parse[^\n#]*--short")

    def test_promote_may_read_attestations_and_mints_nothing(self):
        self.assertIn("attestations: read", self.PROMOTE)
        self.assertNotIn("id-token", self.PROMOTE)


if __name__ == "__main__":
    unittest.main()
