"""ops/mailvec-update.sh: the unattended host updater.

Runs the real script against real git repositories (a bare origin and a clone
used as the Compose directory) with stand-in `docker` and `gh` on PATH. The
stand-ins model the registry (tag -> digest, labels per digest), GitHub's
attestations (which digests carry one, and with what identity the caller
asked), and the stack (which pins are running, which containers come back,
what `mailvec doctor` says). Nothing here touches a real Docker daemon.

Run with: python3 -m unittest discover -s ops/tests -v
"""
import hashlib
import json
import os
import pathlib
import shutil
import stat
import subprocess
import tempfile
import textwrap
import time
import unittest

REPO = pathlib.Path(__file__).resolve().parents[2]
SCRIPT = REPO / "ops" / "mailvec-update.sh"
OWNER = "djdelaney"
APP = f"ghcr.io/{OWNER}/mailvec"
MBSYNC = f"ghcr.io/{OWNER}/mailvec-mbsync"
SIGNER = f"https://github.com/{OWNER}/Mailvec/.github/workflows/publish-images.yml@refs/heads/main"

# The stand-in docker. Its whole world is one JSON file: the registry, the
# attestations and the stack, so a test states a scenario by editing it.
DOCKER_STUB = r'''#!/usr/bin/env python3
import json, os, re, signal, sys
cfg_path = os.environ["STUB_CONFIG"]
cfg = json.load(open(cfg_path))
args = sys.argv[1:]
with open(os.environ["STUB_LOG"], "a") as log:
    log.write("docker " + " ".join(args) + "\n")

def save():
    json.dump(cfg, open(cfg_path, "w"))

def env_pins():
    pins = {}
    for line in open(".env"):
        k, _, v = line.rstrip("\n").partition("=")
        if k in ("MAILVEC_IMAGE", "MAILVEC_MBSYNC_IMAGE"):
            pins[k] = v
    return pins

def by_digest(pin):
    return pin.split(":v")[0] + "@" + pin.split("@")[1] if "@" in pin else pin

def image_id(ref):
    return "sha256:" + ("1" * 8) + ref.split("@")[-1][-56:]

if args[:3] == ["buildx", "imagetools", "inspect"]:
    ref, fmt = args[3], args[5]
    if fmt == "{{json .Manifest.Digest}}":
        if ref not in cfg["tags"]:
            sys.exit("not found: " + ref)
        print(json.dumps(cfg["tags"][ref]))
    elif fmt == "{{json .Image}}":
        print(json.dumps(cfg["labels"][ref]))
    sys.exit(0)

if args[0] == "pull":
    sys.exit(0 if args[-1] in cfg["pullable"] else 1)

if args[:2] == ["image", "inspect"]:
    ref = args[-1]
    sys.exit("no such image") if ref not in cfg["pullable"] else print(image_id(ref))
    sys.exit(0)

if args[0] == "inspect":
    # --format '{{.Image}} {{.RestartCount}} {{.State.StartedAt}}' <id>
    service = args[-1][len("c-"):]
    pin = cfg["running"]["MAILVEC_MBSYNC_IMAGE" if service == "mbsync" else "MAILVEC_IMAGE"]
    if cfg.get("ups", 0) >= 1 and service in cfg.get("stale_after_up", {}):
        pin = cfg["stale_after_up"][service]
    restarts = 0
    if cfg["running"]["MAILVEC_IMAGE"] in cfg.get("crashloop_pins", []) and service == "indexer":
        # Never unhealthy, always "running" when sampled: only the restart
        # count gives a crash loop away.
        cfg["inspects"] = cfg.get("inspects", 0) + 1
        save()
        restarts = cfg["inspects"]
    print(f"{image_id(by_digest(pin))} {restarts} 2026-12-20T00:00:00Z")
    sys.exit(0)

if args[0] == "compose":
    rest = args[1:]
    while rest and rest[0] == "--profile":
        rest = rest[2:]
    if rest[0] == "ps":
        pin = cfg["running"]["MAILVEC_IMAGE"]
        broken = (pin in cfg.get("broken_pins", [])
                  or (cfg.get("ups", 0) >= 1 and pin in cfg.get("broken_after_up", [])))
        for svc in cfg["services"]:
            if svc == "tunnel":
                image = "cloudflare/cloudflared:2026.12.0"
            else:
                image = cfg["running"]["MAILVEC_MBSYNC_IMAGE" if svc == "mbsync" else "MAILVEC_IMAGE"]
            state, health = "running", ("healthy" if svc in ("mcp", "parse") else "")
            if broken and svc == "mcp":
                state, health = "restarting", "unhealthy"
            print(json.dumps({"Service": svc, "State": state, "Health": health, "Image": image, "ID": "c-" + svc}))
        sys.exit(0)
    if rest[0] == "pull":
        sys.exit(1 if cfg.get("registry_down_after_up") and cfg.get("ups", 0) >= 1 else 0)
    if rest[:2] == ["up", "-d"]:
        if cfg.get("registry_down_after_up") and cfg.get("ups", 0) >= 1 and rest[2:] != ["--pull", "never"]:
            sys.exit(1)
        cfg["running"] = env_pins()
        cfg["ups"] = cfg.get("ups", 0) + 1
        save()
        # The script is this process's parent: kill it mid-update, the way a
        # timeout or a reboot would.
        if cfg["ups"] == 1 and cfg.get("signal_on_first_up"):
            os.kill(os.getppid(), getattr(signal, cfg["signal_on_first_up"]))
        sys.exit(0)
    if rest[0] == "exec" and rest[3:5] == ["mailvec", "doctor"]:
        pin = cfg["running"]["MAILVEC_IMAGE"]
        if pin in cfg.get("doctor_cannot_run", []):
            sys.exit(137)
        if pin in cfg.get("doctor_silent_for", []):
            sys.exit(1)  # what compose exec answers when it cannot exec at all
        fails = cfg.get("doctor_fail_always", []) + cfg.get("doctor_fail_for", {}).get(pin, [])
        checks = [{"section": "config", "name": "Database", "status": "ok", "detail": ""}]
        checks += [{"section": "pipeline", "name": n, "status": "fail", "detail": ""} for n in fails]
        print(json.dumps({"summary": {}, "checks": checks}))
        sys.exit(1 if fails else 0)
    if rest[0] == "exec" and rest[3:5] == ["mailvec", "status"]:
        sys.exit(0)
sys.exit("docker stub: unhandled " + " ".join(args))
'''

GH_STUB = r'''#!/usr/bin/env python3
import json, os, sys
cfg = json.load(open(os.environ["STUB_CONFIG"]))
args = sys.argv[1:]
with open(os.environ["STUB_LOG"], "a") as log:
    log.write("gh " + " ".join(args) + "\n")
if args[:2] != ["attestation", "verify"]:
    sys.exit("gh stub: unhandled")
subject = args[2][len("oci://"):]
def opt(name):
    return args[args.index(name) + 1] if name in args else None
ok = (bool(os.environ.get("GH_TOKEN"))
      and subject in cfg["attested"]
      and opt("--cert-identity") == cfg["signer"]
      and opt("--source-ref") == "refs/heads/main"
      and "--deny-self-hosted-runners" in args
      and opt("--limit") == "1000")
sys.exit(0 if ok else 1)
'''


def digest(name, tag):
    return "sha256:" + hashlib.sha256(f"{name}:{tag}".encode()).hexdigest()


def git(cwd, *args):
    return subprocess.run(["git", *args], cwd=cwd, check=True, capture_output=True, text=True).stdout.strip()


class UpdaterTests(unittest.TestCase):

    def setUp(self):
        self.tmp = pathlib.Path(tempfile.mkdtemp())
        self.addCleanup(shutil.rmtree, self.tmp)
        work = self.tmp / "work"
        work.mkdir()
        git(work, "init", "-q", "-b", "main")
        git(work, "config", "user.email", "test@example.com")
        git(work, "config", "user.name", "test")
        (work / "schema").mkdir()
        (work / "schema" / "001_initial.sql").write_text("CREATE TABLE t(x);\n")
        (work / "compose.yml").write_text("services: {}\n")
        (work / ".gitignore").write_text(".env\n")
        self.commits = {}
        self.release(work, "v0.14.3")
        self.work = work

        origin = self.tmp / "origin.git"
        git(self.tmp, "clone", "-q", "--bare", str(work), str(origin))
        git(work, "remote", "add", "origin", str(origin))
        self.origin = origin

        self.stack = self.tmp / "stack"
        git(self.tmp, "clone", "-q", str(origin), str(self.stack))
        git(self.stack, "-c", "advice.detachedHead=false", "checkout", "-q", "--detach", "refs/tags/v0.14.3")
        self.old_app = f"{APP}:v0.14.3@{digest('mailvec', 'v0.14.3')}"
        self.old_mbsync = f"{MBSYNC}:v0.14.3@{digest('mailvec-mbsync', 'v0.14.3')}"
        env = self.stack / ".env"
        env.write_text(textwrap.dedent(f"""\
            SOME_SECRET=do-not-copy-me
            MAILVEC_IMAGE={self.old_app}
            MAILVEC_MBSYNC_IMAGE={self.old_mbsync}
            COMPOSE_PROFILES=tunnel
            """))
        env.chmod(0o600)

        bin_dir = self.tmp / "bin"
        bin_dir.mkdir()
        for name, body in (("docker", DOCKER_STUB), ("gh", GH_STUB)):
            path = bin_dir / name
            path.write_text(body)
            path.chmod(0o755)
        self.config_path = self.tmp / "stub.json"
        self.log_path = self.tmp / "stub.log"
        self.log_path.write_text("")
        self.backups = self.tmp / "backups.log"
        self.config = {
            "signer": SIGNER,
            "tags": {}, "labels": {}, "attested": [], "pullable": [],
            "running": {"MAILVEC_IMAGE": self.old_app, "MAILVEC_MBSYNC_IMAGE": self.old_mbsync},
            "services": ["mcp", "indexer", "embedder", "parse", "mbsync", "tunnel"],
        }
        self.publish("v0.14.3")
        self.env = dict(os.environ,
                        PATH=f"{bin_dir}:{os.environ['PATH']}",
                        HOME=str(self.tmp),
                        GH_TOKEN="dummy",
                        STUB_CONFIG=str(self.config_path),
                        STUB_LOG=str(self.log_path))

    # --- fixture helpers ------------------------------------------------------

    def release(self, work, tag, schema_change=False):
        """Commits <Version> for tag on main (and a schema file if asked), tags it."""
        version = tag[1:]
        (work / "Directory.Build.props").write_text(
            f"<Project><PropertyGroup><Version>{version}</Version></PropertyGroup></Project>\n")
        if schema_change:
            (work / "schema" / f"{version}.sql").write_text("ALTER TABLE t ADD y;\n")
        git(work, "add", "-A")
        git(work, "commit", "-q", "-m", f"Bump version to {version}")
        git(work, "tag", "-a", tag, "-m", tag)
        self.commits[tag] = git(work, "rev-parse", "HEAD")

    def push_release(self, tag, **kw):
        self.release(self.work, tag, **kw)
        git(self.work, "push", "-q", "origin", "main", f"refs/tags/{tag}")
        self.publish(tag)

    def publish(self, tag, revision=None, titles=None, attested=True):
        """Puts both images of tag in the registry, labelled and attested."""
        for name, image in (("mailvec", APP), ("mailvec-mbsync", MBSYNC)):
            d = digest(name, tag)
            self.config["tags"][f"{image}:{tag}"] = d
            rev = revision or self.commits.get(tag)
            title = (titles or {}).get(name, name)
            label = {"org.opencontainers.image.revision": rev, "org.opencontainers.image.title": title}
            self.config["labels"][f"{image}@{d}"] = {
                "linux/amd64": {"config": {"Labels": label}},
                "linux/arm64": {"config": {"Labels": label}},
                "unknown/unknown": {"config": {}},
            }
            if attested:
                self.config["attested"].append(f"{image}@{d}")
            self.config["pullable"].append(f"{image}@{d}")

    def run_update(self, *args, apply=True, backup=True, env=None):
        self.config_path.write_text(json.dumps(self.config))
        argv = [str(SCRIPT), "--stack", str(self.stack), "--profile", "tunnel"]
        if "--wait-seconds" not in args:
            argv += ["--wait-seconds", "0", "--settle-seconds", "0"]
        if apply:
            argv.append("--apply")
            if backup:
                argv += ["--backup-cmd", f"echo backup >> {self.backups}"]
        argv += list(args)
        result = subprocess.run(argv, env=env or self.env, capture_output=True, text=True, timeout=120)
        self.config = json.loads(self.config_path.read_text())
        return result

    def pin(self, image, tag):
        name = "mailvec" if image == APP else "mailvec-mbsync"
        return f"{image}:{tag}@{digest(name, tag)}"

    def state_dir(self):
        return self.stack / ".git" / "mailvec-update"

    def pins(self):
        return {k: v for k, v in (l.split("=", 1) for l in (self.stack / ".env").read_text().splitlines())
                if k.startswith("MAILVEC_")}

    def assert_unchanged(self, result):
        self.assertEqual(self.pins(), {"MAILVEC_IMAGE": self.old_app, "MAILVEC_MBSYNC_IMAGE": self.old_mbsync},
                         result.stdout + result.stderr)
        self.assertEqual(git(self.stack, "rev-parse", "HEAD"), self.commits["v0.14.3"])
        self.assertEqual(self.config.get("ups", 0), 0, "compose up ran")
        self.assertFalse(self.backups.exists(), "the backup ran")

    # --- what it applies -------------------------------------------------------

    def test_nothing_newer_is_nothing_to_do(self):
        result = self.run_update()
        self.assertEqual(result.returncode, 0, result.stderr)
        self.assertIn("nothing to do", result.stdout)
        self.assert_unchanged(result)

    def test_a_patch_is_deployed_by_digest_and_verified(self):
        self.push_release("v0.14.4")
        result = self.run_update()
        self.assertEqual(result.returncode, 0, result.stdout + result.stderr)
        new_app = f"{APP}:v0.14.4@{digest('mailvec', 'v0.14.4')}"
        new_mbsync = f"{MBSYNC}:v0.14.4@{digest('mailvec-mbsync', 'v0.14.4')}"
        self.assertEqual(self.pins(), {"MAILVEC_IMAGE": new_app, "MAILVEC_MBSYNC_IMAGE": new_mbsync})
        self.assertEqual(git(self.stack, "rev-parse", "HEAD"), self.commits["v0.14.4"])
        self.assertEqual(self.config["running"]["MAILVEC_IMAGE"], new_app)
        self.assertEqual(self.backups.read_text(), "backup\n")

    def test_env_keeps_its_other_lines_owner_and_mode(self):
        self.push_release("v0.14.4")
        env = self.stack / ".env"
        before = env.stat()
        result = self.run_update()
        self.assertEqual(result.returncode, 0, result.stdout + result.stderr)
        after = env.stat()
        self.assertEqual(stat.S_IMODE(after.st_mode), 0o600)
        self.assertEqual((after.st_uid, after.st_gid), (before.st_uid, before.st_gid))
        text = env.read_text()
        self.assertIn("SOME_SECRET=do-not-copy-me\n", text)
        self.assertIn("COMPOSE_PROFILES=tunnel\n", text)
        self.assertEqual(list(self.stack.glob(".env.mailvec-update.*")), [])

    def test_the_record_holds_pins_and_commit_never_the_env(self):
        self.push_release("v0.14.4")
        result = self.run_update()
        self.assertEqual(result.returncode, 0, result.stdout + result.stderr)
        self.assertFalse((self.state_dir() / "in-progress").exists())
        records = list((self.state_dir() / "history").iterdir())
        self.assertEqual(len(records), 1)
        self.assertTrue(records[0].name.endswith("-v0.14.3-to-v0.14.4-deployed"), records[0].name)
        record = (records[0] / "record").read_text()
        self.assertIn(f"MAILVEC_IMAGE={self.old_app}", record)
        self.assertIn(f"commit={self.commits['v0.14.3']}", record)
        for f in self.state_dir().rglob("*"):
            if f.is_file():
                self.assertNotIn("do-not-copy-me", f.read_text(), f)

    def test_the_backup_runs_before_anything_changes(self):
        self.push_release("v0.14.4")
        seen = self.tmp / "seen-by-backup"
        # What the backup sees: the clone's commit, the pins, and whether
        # compose up has run yet.
        cmd = (f"git rev-parse HEAD >> {seen}; grep '^MAILVEC_' .env >> {seen}; "
               f"grep -c 'up -d' {self.log_path} >> {seen} || true")
        result = self.run_update("--backup-cmd", cmd, backup=False)
        self.assertEqual(result.returncode, 0, result.stdout + result.stderr)
        self.assertEqual(seen.read_text().splitlines(), [
            self.commits["v0.14.3"],
            f"MAILVEC_IMAGE={self.old_app}",
            f"MAILVEC_MBSYNC_IMAGE={self.old_mbsync}",
            "0",
        ])

    def test_the_backup_command_is_not_logged(self):
        self.push_release("v0.14.4")
        result = self.run_update("--backup-cmd", f"echo s3cr3t-in-a-command > /dev/null", backup=False)
        self.assertEqual(result.returncode, 0, result.stdout + result.stderr)
        self.assertNotIn("s3cr3t-in-a-command", result.stdout + result.stderr)

    def test_the_token_reaches_gh_and_nothing_else(self):
        self.push_release("v0.14.4")
        creds = self.tmp / "creds"
        creds.mkdir()
        (creds / "gh-token").write_text("tok-from-credential")
        env = {k: v for k, v in self.env.items() if k != "GH_TOKEN"}
        env["CREDENTIALS_DIRECTORY"] = str(creds)
        seen = self.tmp / "backup-env"
        result = self.run_update("--backup-cmd", f"env > {seen}", backup=False, env=env)
        # gh refuses without a token, so exit 0 proves gh received it.
        self.assertEqual(result.returncode, 0, result.stdout + result.stderr)
        self.assertNotIn("tok-from-credential", seen.read_text())

    def test_a_backup_that_leaves_a_process_behind_does_not_hold_the_lock(self):
        self.push_release("v0.14.4")
        pid_file = self.tmp / "straggler.pid"
        result = self.run_update("--backup-cmd", f"sleep 30 </dev/null >/dev/null 2>&1 & echo $! > {pid_file}", backup=False)
        self.addCleanup(lambda: os.kill(int(pid_file.read_text()), 9) if pid_file.exists() else None)
        self.assertEqual(result.returncode, 0, result.stdout + result.stderr)
        again = self.run_update()
        self.assertEqual(again.returncode, 0, again.stdout + again.stderr)
        self.assertIn("nothing to do", again.stdout)

    def test_check_mode_reports_and_changes_nothing(self):
        self.push_release("v0.14.4")
        result = self.run_update(apply=False)
        self.assertEqual(result.returncode, 3, result.stdout + result.stderr)
        self.assertIn("would deploy", result.stdout)
        self.assert_unchanged(result)

    def test_the_newest_patch_wins(self):
        self.push_release("v0.14.4")
        self.push_release("v0.14.5")
        result = self.run_update()
        self.assertEqual(result.returncode, 0, result.stdout + result.stderr)
        self.assertEqual(git(self.stack, "rev-parse", "HEAD"), self.commits["v0.14.5"])

    def test_compose_profiles_reach_every_compose_call(self):
        self.push_release("v0.14.4")
        self.run_update()
        compose = [l for l in self.log_path.read_text().splitlines() if l.startswith("docker compose")]
        self.assertTrue(compose)
        for line in compose:
            self.assertTrue(line.startswith("docker compose --profile tunnel "), line)

    # --- what it leaves for a person -----------------------------------------

    def test_a_newer_minor_is_left_for_a_person(self):
        self.push_release("v0.15.0")
        result = self.run_update()
        self.assertEqual(result.returncode, 4, result.stdout + result.stderr)
        self.assertIn("v0.15.0", result.stderr)
        self.assert_unchanged(result)

    def test_a_patch_is_still_taken_when_a_minor_is_also_out(self):
        self.push_release("v0.14.4")
        self.push_release("v0.15.0")
        result = self.run_update()
        self.assertEqual(result.returncode, 0, result.stdout + result.stderr)
        self.assertEqual(git(self.stack, "rev-parse", "HEAD"), self.commits["v0.14.4"])
        self.assertIn("v0.15.0", result.stdout)

    def test_an_explicit_target_may_be_a_minor(self):
        self.push_release("v0.15.0")
        result = self.run_update("--to", "v0.15.0")
        self.assertEqual(result.returncode, 0, result.stdout + result.stderr)
        self.assertEqual(git(self.stack, "rev-parse", "HEAD"), self.commits["v0.15.0"])

    def test_a_schema_change_is_never_applied_whatever_the_flags(self):
        self.push_release("v0.14.4", schema_change=True)
        for extra in ((), ("--allow-minor",), ("--to", "v0.14.4")):
            with self.subTest(flags=extra):
                result = self.run_update(*extra)
                self.assertEqual(result.returncode, 4, result.stdout + result.stderr)
                self.assertIn("schema", result.stderr)
                self.assert_unchanged(result)

    def test_a_dirty_clone_is_left_for_a_person(self):
        self.push_release("v0.14.4")
        (self.stack / "compose.yml").write_text("services: {edited: {}}\n")
        result = self.run_update()
        self.assertEqual(result.returncode, 4, result.stdout + result.stderr)
        self.assertEqual(self.config.get("ups", 0), 0)

    def test_a_clone_not_at_the_running_release_is_left_for_a_person(self):
        self.push_release("v0.14.4")
        git(self.stack, "fetch", "-q", "origin", "refs/tags/v0.14.4:refs/tags/v0.14.4")
        git(self.stack, "-c", "advice.detachedHead=false", "checkout", "-q", "--detach", "refs/tags/v0.14.4")
        result = self.run_update()
        self.assertEqual(result.returncode, 4, result.stdout + result.stderr)
        self.assertEqual(self.config.get("ups", 0), 0)

    def test_pins_for_two_releases_are_left_for_a_person(self):
        env = self.stack / ".env"
        env.write_text(env.read_text().replace(self.old_mbsync, f"{MBSYNC}:v0.14.2"))
        result = self.run_update()
        self.assertEqual(result.returncode, 4, result.stdout + result.stderr)

    def test_a_doctor_that_cannot_run_beforehand_stops_the_update(self):
        self.push_release("v0.14.4")
        self.config["doctor_cannot_run"] = [self.old_app]
        result = self.run_update()
        self.assertEqual(result.returncode, 4, result.stdout + result.stderr)
        self.assertEqual(self.config.get("ups", 0), 0)
        self.assertFalse(self.backups.exists())

    def test_apply_without_a_backup_must_say_so(self):
        result = self.run_update(backup=False)
        self.assertEqual(result.returncode, 2)

    def test_allow_minor_takes_the_newest_minor_of_the_major(self):
        self.push_release("v0.15.0")
        self.push_release("v0.15.1")
        self.push_release("v1.0.0")
        result = self.run_update("--allow-minor")
        self.assertEqual(result.returncode, 0, result.stdout + result.stderr)
        self.assertEqual(git(self.stack, "rev-parse", "HEAD"), self.commits["v0.15.1"])
        self.assertIn("v1.0.0", result.stdout)

    def test_releases_compare_as_numbers(self):
        for tag in ("v0.14.9", "v0.14.10"):
            self.push_release(tag)
        result = self.run_update()
        self.assertEqual(result.returncode, 0, result.stdout + result.stderr)
        self.assertEqual(git(self.stack, "rev-parse", "HEAD"), self.commits["v0.14.10"])

    def test_a_downgrade_is_left_for_a_person(self):
        result = self.run_update("--to", "v0.14.2")
        self.assertEqual(result.returncode, 4, result.stdout + result.stderr)
        self.assert_unchanged(result)

    def test_a_pin_without_a_digest_still_updates(self):
        self.push_release("v0.14.4")
        env = self.stack / ".env"
        env.write_text(env.read_text().replace(self.old_app, f"{APP}:v0.14.3"))
        result = self.run_update()
        self.assertEqual(result.returncode, 0, result.stdout + result.stderr)
        self.assertEqual(self.pins()["MAILVEC_IMAGE"], self.pin(APP, "v0.14.4"))

    def test_a_symlinked_env_is_left_for_a_person(self):
        self.push_release("v0.14.4")
        real = self.tmp / "real.env"
        (self.stack / ".env").rename(real)
        (self.stack / ".env").symlink_to(real)
        result = self.run_update()
        self.assertEqual(result.returncode, 4, result.stdout + result.stderr)
        self.assertIn("symlink", result.stderr)
        self.assertTrue((self.stack / ".env").is_symlink())
        self.assertEqual(self.config.get("ups", 0), 0)

    def test_a_pin_compose_would_read_instead_is_left_for_a_person(self):
        self.push_release("v0.14.4")
        env = self.stack / ".env"
        original = env.read_text()
        for extra in (f"export MAILVEC_IMAGE={self.old_app}\n", f"  MAILVEC_IMAGE={self.old_app}\n"):
            with self.subTest(line=extra):
                env.write_text(original + extra)
                result = self.run_update()
                self.assertEqual(result.returncode, 4, result.stdout + result.stderr)
                self.assertEqual(self.config.get("ups", 0), 0)
        env.write_text(original)
        with self.subTest("set in the environment"):
            result = self.run_update(env=dict(self.env, MAILVEC_IMAGE=self.old_app))
            self.assertEqual(result.returncode, 4, result.stdout + result.stderr)
            self.assertIn("environment", result.stderr)

    def test_a_branch_named_like_a_release_does_not_shadow_the_tag(self):
        self.push_release("v0.14.4")
        git(self.stack, "fetch", "-q", "origin", "refs/tags/v0.14.4:refs/tags/v0.14.4")
        git(self.stack, "branch", "v0.14.4", self.commits["v0.14.3"])
        result = self.run_update()
        self.assertEqual(result.returncode, 0, result.stdout + result.stderr)
        self.assertEqual(git(self.stack, "rev-parse", "HEAD"), self.commits["v0.14.4"])

    # --- what it refuses to trust ------------------------------------------------

    def test_an_unattested_image_is_refused(self):
        self.push_release("v0.14.4")
        self.config["attested"].remove(f"{MBSYNC}@{digest('mailvec-mbsync', 'v0.14.4')}")
        result = self.run_update()
        self.assertEqual(result.returncode, 1, result.stdout + result.stderr)
        self.assertIn("attestation", result.stderr)
        self.assert_unchanged(result)

    def test_the_attestation_is_checked_with_the_exact_signer(self):
        self.push_release("v0.14.4")
        self.config["signer"] = SIGNER.replace("publish-images.yml", "publish-images.yml-evil.yml")
        result = self.run_update()
        self.assertEqual(result.returncode, 1, result.stdout + result.stderr)
        self.assert_unchanged(result)

    def test_an_image_built_from_another_commit_is_refused(self):
        self.push_release("v0.14.4")
        self.publish("v0.14.4", revision=self.commits["v0.14.3"])
        result = self.run_update()
        self.assertEqual(result.returncode, 1, result.stdout + result.stderr)
        self.assertIn("is not v0.14.4's", result.stderr)
        self.assert_unchanged(result)

    def test_the_sidecar_image_under_the_app_name_is_refused(self):
        self.push_release("v0.14.4")
        self.publish("v0.14.4", titles={"mailvec": "mailvec-mbsync"})
        result = self.run_update()
        self.assertEqual(result.returncode, 1, result.stdout + result.stderr)
        self.assert_unchanged(result)

    def test_an_image_without_the_name_label_is_refused(self):
        self.push_release("v0.14.4")
        self.publish("v0.14.4", titles={"mailvec": None})
        for platform in self.config["labels"][f"{APP}@{digest('mailvec', 'v0.14.4')}"].values():
            platform.get("config", {}).get("Labels", {}).pop("org.opencontainers.image.title", None)
        result = self.run_update()
        self.assertEqual(result.returncode, 1, result.stdout + result.stderr)
        self.assert_unchanged(result)

    def test_a_tag_off_main_is_refused(self):
        git(self.work, "checkout", "-q", "-b", "side")
        self.release(self.work, "v0.14.4")
        git(self.work, "push", "-q", "origin", "refs/tags/v0.14.4")
        git(self.work, "checkout", "-q", "main")
        self.publish("v0.14.4")
        result = self.run_update()
        self.assertEqual(result.returncode, 1, result.stdout + result.stderr)
        self.assertIn("not on origin's main", result.stderr)
        self.assert_unchanged(result)

    def test_a_release_deleted_at_origin_is_not_deployed(self):
        self.push_release("v0.14.4")
        self.assertEqual(self.run_update(apply=False).returncode, 3)  # the clone has now seen the tag
        git(self.work, "push", "-q", "origin", ":refs/tags/v0.14.4")
        result = self.run_update()
        self.assertEqual(result.returncode, 0, result.stdout + result.stderr)
        self.assertIn("nothing to do", result.stdout)
        self.assert_unchanged(result)

    def test_a_release_tag_that_moved_is_refused(self):
        self.push_release("v0.14.4")
        self.assertEqual(self.run_update(apply=False).returncode, 3)
        git(self.work, "tag", "-f", "-a", "v0.14.4", "-m", "moved", self.commits["v0.14.3"])
        git(self.work, "push", "-q", "-f", "origin", "refs/tags/v0.14.4")
        result = self.run_update()
        self.assertEqual(result.returncode, 1, result.stdout + result.stderr)
        self.assert_unchanged(result)

    def test_labels_wrong_on_one_platform_are_refused(self):
        self.push_release("v0.14.4")
        labels = self.config["labels"][f"{APP}@{digest('mailvec', 'v0.14.4')}"]
        labels["linux/arm64"] = {"config": {"Labels": {
            "org.opencontainers.image.revision": self.commits["v0.14.3"],
            "org.opencontainers.image.title": "mailvec"}}}
        result = self.run_update()
        self.assertEqual(result.returncode, 1, result.stdout + result.stderr)
        self.assert_unchanged(result)

    def test_each_tag_is_read_once_and_everything_after_uses_the_digest(self):
        self.push_release("v0.14.4")
        result = self.run_update()
        self.assertEqual(result.returncode, 0, result.stdout + result.stderr)
        log = self.log_path.read_text().splitlines()
        for image in (APP, MBSYNC):
            reads = [l for l in log if f"{image}:v0.14.4" in l and "compose" not in l]
            self.assertEqual(reads, [f"docker buildx imagetools inspect {image}:v0.14.4 --format {{{{json .Manifest.Digest}}}}"])
        for line in log:
            if line.startswith(("docker pull", "gh attestation")) or "{{json .Image}}" in line:
                self.assertIn("@sha256:", line)

    def test_a_tag_whose_version_disagrees_is_refused(self):
        self.push_release("v0.14.4")
        git(self.work, "tag", "-a", "v0.14.9", "-m", "x", self.commits["v0.14.4"])
        git(self.work, "push", "-q", "origin", "refs/tags/v0.14.9")
        result = self.run_update("--to", "v0.14.9")
        self.assertEqual(result.returncode, 1, result.stdout + result.stderr)
        self.assertIn("<Version>0.14.4</Version>", result.stderr)

    def test_a_failed_backup_changes_nothing(self):
        self.push_release("v0.14.4")
        self.config_path.write_text(json.dumps(self.config))
        argv = [str(SCRIPT), "--stack", str(self.stack), "--apply", "--backup-cmd", "exit 3"]
        result = subprocess.run(argv, env=self.env, capture_output=True, text=True, timeout=120)
        self.config = json.loads(self.config_path.read_text())
        self.assertEqual(result.returncode, 1, result.stdout + result.stderr)
        self.assertIn("backup", result.stderr)
        self.assertEqual(self.config.get("ups", 0), 0)
        self.assertEqual(git(self.stack, "rev-parse", "HEAD"), self.commits["v0.14.3"])

    # --- rolling back ------------------------------------------------------------

    def test_a_service_that_does_not_come_back_is_rolled_back(self):
        self.push_release("v0.14.4")
        self.config["broken_pins"] = [f"{APP}:v0.14.4@{digest('mailvec', 'v0.14.4')}"]
        result = self.run_update()
        self.assertEqual(result.returncode, 5, result.stdout + result.stderr)
        self.assertIn("mcp is not running", result.stderr)
        self.assertEqual(self.pins(), {"MAILVEC_IMAGE": self.old_app, "MAILVEC_MBSYNC_IMAGE": self.old_mbsync})
        self.assertEqual(git(self.stack, "rev-parse", "HEAD"), self.commits["v0.14.3"])
        self.assertEqual(self.config["running"]["MAILVEC_IMAGE"], self.old_app)

    def test_a_new_doctor_failure_is_rolled_back(self):
        self.push_release("v0.14.4")
        self.config["doctor_fail_for"] = {f"{APP}:v0.14.4@{digest('mailvec', 'v0.14.4')}": ["Schema"]}
        result = self.run_update()
        self.assertEqual(result.returncode, 5, result.stdout + result.stderr)
        self.assertIn("pipeline/Schema", result.stderr)
        self.assertEqual(self.config["running"]["MAILVEC_IMAGE"], self.old_app)

    def test_a_doctor_failure_that_was_already_there_does_not_count(self):
        self.push_release("v0.14.4")
        self.config["doctor_fail_always"] = ["Embedding provider"]
        result = self.run_update()
        self.assertEqual(result.returncode, 0, result.stdout + result.stderr)
        self.assertIn("already fails", result.stdout)

    def test_a_rollback_that_does_not_verify_says_so(self):
        self.push_release("v0.14.4")
        self.config["broken_pins"] = [f"{APP}:v0.14.4@{digest('mailvec', 'v0.14.4')}"]
        # The old release ran fine when the run started and fails once it is
        # recreated: the rollback is attempted and cannot be verified.
        self.config["broken_after_up"] = [self.old_app]
        result = self.run_update()
        self.assertEqual(result.returncode, 6, result.stdout + result.stderr)
        self.assertIn("ROLLBACK DID NOT VERIFY", result.stderr)
        self.assertEqual(self.pins(), {"MAILVEC_IMAGE": self.old_app, "MAILVEC_MBSYNC_IMAGE": self.old_mbsync})
        # The record stays, so the next run stops for a person.
        self.assertTrue((self.state_dir() / "in-progress" / "record").exists())
        again = self.run_update()
        self.assertEqual(again.returncode, 4, again.stdout + again.stderr)
        self.assertIn("--recover", again.stderr)

    def test_the_rollback_does_not_need_the_registry(self):
        self.push_release("v0.14.4")
        self.config["broken_pins"] = [self.pin(APP, "v0.14.4")]
        self.config["registry_down_after_up"] = True
        result = self.run_update()
        self.assertEqual(result.returncode, 5, result.stdout + result.stderr)
        self.assertIn("docker compose --profile tunnel up -d --pull never", self.log_path.read_text())
        self.assertEqual(self.config["running"]["MAILVEC_IMAGE"], self.old_app)

    def test_a_crash_looping_service_without_a_healthcheck_is_rolled_back(self):
        self.push_release("v0.14.4")
        self.config["crashloop_pins"] = [self.pin(APP, "v0.14.4")]
        result = self.run_update("--wait-seconds", "4", "--settle-seconds", "2")
        self.assertEqual(result.returncode, 5, result.stdout + result.stderr)
        self.assertIn("kept restarting", result.stderr)
        self.assertEqual(self.config["running"]["MAILVEC_IMAGE"], self.old_app)

    def test_a_container_left_on_the_old_image_is_rolled_back(self):
        self.push_release("v0.14.4")
        # mbsync keeps running the old image after up -d.
        self.config["stale_after_up"] = {"mbsync": self.old_mbsync}
        result = self.run_update()
        # The rollback's own check passes: the old image is what mbsync runs.
        self.assertEqual(result.returncode, 5, result.stdout + result.stderr)
        self.assertIn("mbsync runs", result.stderr)

    def test_empty_doctor_output_is_no_answer(self):
        self.push_release("v0.14.4")
        with self.subTest("before the update"):
            self.config["doctor_silent_for"] = [self.old_app]
            result = self.run_update()
            self.assertEqual(result.returncode, 4, result.stdout + result.stderr)
            self.assert_unchanged(result)
        with self.subTest("after the update"):
            self.config["doctor_silent_for"] = [self.pin(APP, "v0.14.4")]
            result = self.run_update()
            self.assertEqual(result.returncode, 5, result.stdout + result.stderr)
            self.assertIn("doctor did not run", result.stderr)

    def test_a_release_that_failed_here_is_not_retried_until_named(self):
        self.push_release("v0.14.4")
        self.config["broken_pins"] = [self.pin(APP, "v0.14.4")]
        self.assertEqual(self.run_update().returncode, 5)
        ups = self.config["ups"]
        again = self.run_update()
        self.assertEqual(again.returncode, 4, again.stdout + again.stderr)
        self.assertIn("--to v0.14.4", again.stderr)
        self.assertEqual(self.config["ups"], ups)
        with self.subTest("--to retries it"):
            self.config["broken_pins"] = []
            retry = self.run_update("--to", "v0.14.4")
            self.assertEqual(retry.returncode, 0, retry.stdout + retry.stderr)
            self.assertFalse((self.state_dir() / "failed" / "v0.14.4").exists())

    def test_a_newer_patch_is_taken_after_a_failed_one(self):
        self.push_release("v0.14.4")
        self.config["broken_pins"] = [self.pin(APP, "v0.14.4")]
        self.assertEqual(self.run_update().returncode, 5)
        self.push_release("v0.14.5")
        result = self.run_update()
        self.assertEqual(result.returncode, 0, result.stdout + result.stderr)
        self.assertEqual(git(self.stack, "rev-parse", "HEAD"), self.commits["v0.14.5"])

    # --- a run that does not finish --------------------------------------------------

    def test_sigterm_mid_update_rolls_back(self):
        self.push_release("v0.14.4")
        self.config["signal_on_first_up"] = "SIGTERM"
        result = self.run_update()
        self.assertEqual(result.returncode, 5, result.stdout + result.stderr)
        self.assertIn("interrupted", result.stderr)
        self.assertEqual(self.pins(), {"MAILVEC_IMAGE": self.old_app, "MAILVEC_MBSYNC_IMAGE": self.old_mbsync})
        self.assertEqual(self.config["running"]["MAILVEC_IMAGE"], self.old_app)
        self.assertFalse((self.state_dir() / "in-progress").exists())

    def test_a_killed_run_stops_the_next_one_and_recover_rolls_it_back(self):
        self.push_release("v0.14.4")
        self.config["signal_on_first_up"] = "SIGKILL"
        killed = self.run_update()
        self.assertEqual(killed.returncode, -9, killed.stdout + killed.stderr)
        # Half-applied: the new release is running and pinned, never verified.
        self.assertEqual(self.config["running"]["MAILVEC_IMAGE"], self.pin(APP, "v0.14.4"))
        self.config["signal_on_first_up"] = None
        with self.subTest("the next run stops for a person"):
            result = self.run_update()
            self.assertEqual(result.returncode, 4, result.stdout + result.stderr)
            self.assertIn("--recover", result.stderr)
            report = self.run_update(apply=False)
            self.assertEqual(report.returncode, 4, report.stdout + report.stderr)
        with self.subTest("--recover rolls it back"):
            result = self.run_update("--recover", apply=False)
            self.assertEqual(result.returncode, 5, result.stdout + result.stderr)
            self.assertEqual(self.pins(), {"MAILVEC_IMAGE": self.old_app, "MAILVEC_MBSYNC_IMAGE": self.old_mbsync})
            self.assertEqual(git(self.stack, "rev-parse", "HEAD"), self.commits["v0.14.3"])
            self.assertEqual(self.config["running"]["MAILVEC_IMAGE"], self.old_app)
            self.assertFalse((self.state_dir() / "in-progress").exists())

    def test_recover_with_nothing_to_recover_does_nothing(self):
        result = self.run_update("--recover", apply=False)
        self.assertEqual(result.returncode, 0, result.stdout + result.stderr)
        self.assert_unchanged(result)

    # --- one at a time -------------------------------------------------------------

    def test_a_second_run_waits_for_nobody(self):
        lock = self.stack / ".git" / "mailvec-update.lock"
        ready = self.tmp / "locked"
        holder = subprocess.Popen(["flock", str(lock), "sh", "-c", f"touch {ready}; sleep 30"])
        self.addCleanup(holder.wait)
        self.addCleanup(holder.kill)
        for _ in range(100):
            if ready.exists():
                break
            time.sleep(0.05)
        result = self.run_update()
        self.assertEqual(result.returncode, 1, result.stdout + result.stderr)
        self.assertIn("another mailvec-update.sh is running", result.stderr)


if __name__ == "__main__":
    unittest.main()
