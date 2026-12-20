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

    def test_the_attest_job_checks_out_nothing_and_signs_after_merge(self):
        job = self.jobs()["attest"]
        self.assertNotIn("actions/checkout", job)
        self.assertNotIn("run: ./", job)
        self.assertIn("needs: merge", job)
        self.assertIn("actions/attest@", job)
        # Kept off GHCR: a pushed attestation is an untagged manifest the prune
        # would have to learn about.
        self.assertNotIn("push-to-registry: true", job)


if __name__ == "__main__":
    unittest.main()
