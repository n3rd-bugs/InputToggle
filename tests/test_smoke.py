# -*- coding: utf-8 -*-
"""Local smoke tests for InputToggle (they need a real desktop session).

Everything is skipped unless INPUTTOGGLE_LOCAL_SMOKE=1, so CI never runs
them. They only do things that cannot change a device:

- --status and --selftest: read-only enumeration (plus a read-only query of
  the helper task)
- the F24 hotkey self-test, only with INPUTTOGGLE_ALLOW_F24=1 as well: it
  registers plain F24, injects ONE F24 press, waits for WM_HOTKEY and
  unregisters. The hotkey consumes F24, so no application sees it.
- Settings and the Controller built with a withdrawn Tk root (never mapped)
- the helper compiled into build\\smoke and run UNELEVATED in its test-only
  --validate-only mode (and in the refusal cases), against requests written
  under _testtmp; it never enables or disables anything
- the helper's site blocking, UNELEVATED with --test-root: a hosts file,
  settings and lists under _testtmp (never the real hosts file)
- a PowerShell parse of every .ps1 (nothing is executed)

Run:  set INPUTTOGGLE_LOCAL_SMOKE=1 && python -I tests\\test_smoke.py
"""
import importlib.util
import os
import shutil
import subprocess
import sys
import time
import unittest

sys.dont_write_bytecode = True     # keep the repository free of __pycache__

HERE = os.path.dirname(os.path.abspath(__file__))
ROOT = os.path.dirname(HERE)
PYW = os.path.join(ROOT, "src", "inputtoggle.pyw")
HELPER_SRC = os.path.join(ROOT, "helper", "InputToggleHelper.cs")
BUILD = os.path.join(ROOT, "build", "smoke")
PY = sys.executable
CSC = os.path.join(os.environ.get("WINDIR", r"C:\Windows"),
                   r"Microsoft.NET\Framework64\v4.0.30319\csc.exe")
CREATE_NO_WINDOW = 0x08000000
LOCAL = os.environ.get("INPUTTOGGLE_LOCAL_SMOKE") == "1"
SKIP_REASON = "local smoke test (set INPUTTOGGLE_LOCAL_SMOKE=1)"

DATADIR = os.path.join(ROOT, "_testtmp", "smoke")
os.environ["INPUTTOGGLE_DATADIR"] = DATADIR       # also for the in-process import


def _env():
    e = dict(os.environ)
    e["INPUTTOGGLE_DATADIR"] = DATADIR
    e.pop("INPUTTOGGLE_TEST", None)
    return e


def _load():
    spec = importlib.util.spec_from_file_location("inputtoggle_mod_smoke", PYW)
    m = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(m)
    return m


def _run_py(args, timeout=60):
    return subprocess.run([PY, PYW] + args, env=_env(), stdout=subprocess.PIPE,
                          stderr=subprocess.PIPE, text=True, timeout=timeout,
                          creationflags=CREATE_NO_WINDOW)


@unittest.skipUnless(LOCAL, SKIP_REASON)
class StatusTests(unittest.TestCase):
    def test_status_enumeration(self):
        p = _run_py(["--status"])
        out = p.stdout
        self.assertEqual(p.returncode, 0, p.stderr)
        self.assertIn("InputToggle device inventory (Mouse + Keyboard classes)", out)
        self.assertRegex(out, r"\d+ groups, \d+ present devnode\(s\)")
        # a desktop PC has at least one keyboard or mouse; each shows ON or OFF
        self.assertIn("GROUP:", out)
        self.assertRegex(out, r"\[(ON |OFF)\] (Mouse   |Keyboard) vid=")

    def test_readonly_selftest(self):
        p = _run_py(["--selftest"])
        self.assertEqual(p.returncode, 0, p.stdout + p.stderr)
        self.assertIn("RESULT: PASS", p.stdout)
        self.assertIn("from source", p.stdout)


@unittest.skipUnless(LOCAL, SKIP_REASON)
@unittest.skipUnless(os.environ.get("INPUTTOGGLE_ALLOW_F24") == "1",
                     "F24 injection not enabled (set INPUTTOGGLE_ALLOW_F24=1)")
class HotkeyTests(unittest.TestCase):
    def test_f24_roundtrip(self):
        p = _run_py(["--selftest-hotkey", "--attempts", "1"], timeout=30)
        self.assertEqual(p.returncode, 0, p.stdout + p.stderr)
        self.assertIn("PASS", p.stdout)
        self.assertIn("WM_HOTKEY", p.stdout)


@unittest.skipUnless(LOCAL, SKIP_REASON)
class SettingsTests(unittest.TestCase):
    def test_settings_withdrawn_and_fits(self):
        p = _run_py(["--selftest-settings"])
        self.assertEqual(p.returncode, 0, p.stdout + p.stderr)
        self.assertIn("PASS", p.stdout)
        self.assertIn("Settings built withdrawn", p.stdout)
        self.assertIn("layout fits", p.stdout)


@unittest.skipUnless(LOCAL, SKIP_REASON)
class ControllerWiringTests(unittest.TestCase):
    def test_controller_builds_withdrawn(self):
        # fresh data dir, so the first-run plan really runs
        d = os.path.join(ROOT, "_testtmp", "controller_%d" % os.getpid())
        shutil.rmtree(d, ignore_errors=True)
        e = _env()
        e["INPUTTOGGLE_DATADIR"] = d
        try:
            p = subprocess.run([PY, PYW, "--selftest-controller"], env=e,
                               stdout=subprocess.PIPE, stderr=subprocess.PIPE, text=True,
                               timeout=60, creationflags=CREATE_NO_WINDOW)
        finally:
            shutil.rmtree(d, ignore_errors=True)
        self.assertEqual(p.returncode, 0, p.stdout + p.stderr)
        self.assertIn("PASS controller built withdrawn", p.stdout)
        # a fresh install pre-selects nothing and opens Settings once
        self.assertIn("0 device(s) selected", p.stdout)
        self.assertIn("open_settings=True", p.stdout)
        self.assertIn("state=nothing", p.stdout)


_COMPILED = {}


def _compile_helper():
    """Compile the helper once per run, with the switches build.ps1 uses.
    Returns (exe, rc, output)."""
    if not _COMPILED:
        os.makedirs(BUILD, exist_ok=True)
        exe = os.path.join(BUILD, "InputToggleHelper.exe")
        c = subprocess.run([CSC, "/nologo", "/target:winexe", "/optimize+", "/langversion:5",
                            "/platform:anycpu", "/warnaserror+", "/out:" + exe, HELPER_SRC],
                           stdout=subprocess.PIPE, stderr=subprocess.PIPE,
                           text=True, timeout=120, creationflags=CREATE_NO_WINDOW)
        _COMPILED.update(exe=exe, rc=c.returncode, out=c.stdout + c.stderr)
    return _COMPILED["exe"], _COMPILED["rc"], _COMPILED["out"]


@unittest.skipUnless(LOCAL, SKIP_REASON)
class HelperTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        if not os.path.exists(CSC):
            raise unittest.SkipTest("csc.exe not found: %s" % CSC)
        cls.exe, cls.compile_rc, cls.compile_out = _compile_helper()
        cls.mod = _load()
        cls.tmp = os.path.join(ROOT, "_testtmp", "helper_%d" % os.getpid())
        os.makedirs(cls.tmp, exist_ok=True)
        cls.junctions = []

    @classmethod
    def tearDownClass(cls):
        for j in cls.junctions:                       # remove links before the tree
            try:
                os.rmdir(j)
            except OSError:
                pass
        shutil.rmtree(cls.tmp, ignore_errors=True)

    def setUp(self):
        self.assertEqual(self.compile_rc, 0, self.compile_out)

    def _write(self, name, text):
        path = os.path.join(self.tmp, name)
        os.makedirs(os.path.dirname(path), exist_ok=True)
        with open(path, "w", encoding="utf-8", newline="\n") as fh:
            fh.write(text)
        return path

    def _helper(self, args, test_env=True):
        e = _env()
        if test_env:
            e["INPUTTOGGLE_TEST"] = "1"
        return subprocess.run([self.exe] + args, env=e, stdout=subprocess.PIPE,
                              stderr=subprocess.PIPE, timeout=30).returncode

    def _validate(self, req, name):
        out = os.path.join(self.tmp, name + ".out.txt")
        if os.path.exists(out):
            os.remove(out)
        rc = self._helper(["--validate-only", "--request", req, "--out", out])
        summary = ""
        if os.path.exists(out):
            with open(out, "r", encoding="utf-8") as fh:
                summary = fh.read().strip()
        return rc, summary, out

    def test_compile_and_validate_live_devices(self):
        self.assertTrue(os.path.exists(self.exe))
        # A request built from the LIVE present Mouse-class devnodes, validated
        # only (no device change), plus one id of the wrong class.
        groups = self.mod.enumerate_devices(False)
        mice = [d["id"] for d in self.mod.flatten(groups)
                if d.get("present") and d.get("class_name") == "Mouse"
                and not d.get("virtual")][:8]
        if not mice:
            self.skipTest("no present Mouse-class devnode on this PC")
        composite = [d.get("group_key") for d in self.mod.flatten(groups)
                     if d.get("present") and d.get("group_key")
                     and self.mod.is_composite_parent_id(d.get("group_key"))]
        wrong_class = composite[0] if composite else "USB\\VID_1234&PID_5678\\NOTACLASS"
        ids = mice + [wrong_class]
        req = self._write(os.path.join("local", "InputToggle", "request.txt"),
                          self.mod.format_request("disable", ids))
        rc, summary, _out = self._validate(req, "live")
        self.assertEqual(rc, 0, "helper exit %s (%s)" % (rc, summary))
        self.assertIn("VALIDATE action=disable", summary)
        # every present mouse node validates; the wrong-class node is skipped
        self.assertIn("ok=%d" % len(mice), summary)
        self.assertIn("skipped=1", summary)

    def test_test_switches_refused_without_env(self):
        req = self._write("noenv\\request.txt", self.mod.format_request("disable", ["HID\\X\\1"]))
        out = os.path.join(self.tmp, "noenv.out.txt")
        rc = self._helper(["--validate-only", "--request", req, "--out", out], test_env=False)
        self.assertEqual(rc, 4)
        self.assertFalse(os.path.exists(out), "--out must not be written when refused")

    def test_unknown_argument_refused(self):
        missing = os.path.join(self.tmp, "does-not-exist.txt")
        rc = self._helper(["--validate-only", "--request", missing, "--bogus"])
        self.assertEqual(rc, 4)

    def test_stale_future_and_undated_requests_refused(self):
        now = int(time.time())
        cases = [("stale", self.mod.format_request("enable", ["HID\\X\\1"], issued=now - 3600),
                  "ERROR stale-request"),
                 ("future", self.mod.format_request("enable", ["HID\\X\\1"], issued=now + 3600),
                  "ERROR stale-request"),
                 ("undated", "action=enable\ndevice=HID\\X\\1\n", "ERROR missing-issued"),
                 ("badaction", "action=nuke\nissued=%d\n" % now, "ERROR bad-action")]
        for name, text, expect in cases:
            req = self._write(name + "\\request.txt", text)
            rc, summary, _out = self._validate(req, name)
            self.assertEqual(rc, 2, name)
            self.assertEqual(summary, expect, name)

    def test_oversize_request_refused(self):
        text = self.mod.format_request("enable", ["HID\\X\\1"]) + ("#" * 100 + "\n") * 200
        req = self._write("big\\request.txt", text)
        rc, summary, _out = self._validate(req, "big")
        self.assertEqual(rc, 2)
        self.assertEqual(summary, "ERROR request-too-large")

    def _junction(self, target, link):
        import _winapi
        os.makedirs(target, exist_ok=True)
        _winapi.CreateJunction(target, link)
        self.junctions.append(link)

    def test_junction_paths_refused(self):
        text = self.mod.format_request("enable", ["HID\\X\\1"])
        # the request's own folder is a junction
        tgt = os.path.join(self.tmp, "jtarget")
        self._write("jtarget\\request.txt", text)
        link = os.path.join(self.tmp, "jlink")
        self._junction(tgt, link)
        rc, summary, _out = self._validate(os.path.join(link, "request.txt"), "jdir")
        self.assertEqual(rc, 2)
        self.assertEqual(summary, "ERROR request-dir-is-reparse-point")
        # a junction further up: caught by the final-path check of the handle
        tgt2 = os.path.join(self.tmp, "jtarget2")
        self._write("jtarget2\\sub\\request.txt", text)
        link2 = os.path.join(self.tmp, "jlink2")
        self._junction(tgt2, link2)
        rc, summary, _out = self._validate(os.path.join(link2, "sub", "request.txt"), "jup")
        self.assertEqual(rc, 2)
        self.assertEqual(summary, "ERROR request-path-mismatch")
        # the same file through its real path is accepted
        rc, summary, _out = self._validate(os.path.join(tgt2, "sub", "request.txt"), "jreal")
        self.assertEqual(rc, 0, summary)
        self.assertTrue(summary.startswith("VALIDATE action=enable"), summary)


@unittest.skipUnless(LOCAL, SKIP_REASON)
class SiteBlockHelperTests(unittest.TestCase):
    """The helper's site blocking against a private hosts file (--test-root)."""
    ORIGINAL = b"# Copyright (c) 1993-2009 Microsoft Corp.\r\n#\r\n127.0.0.1 localhost\r\n"

    @classmethod
    def setUpClass(cls):
        if not os.path.exists(CSC):
            raise unittest.SkipTest("csc.exe not found: %s" % CSC)
        cls.exe, cls.compile_rc, cls.compile_out = _compile_helper()
        cls.mod = _load()
        cls.base = os.path.join(ROOT, "_testtmp", "siteblock_%d" % os.getpid())

    @classmethod
    def tearDownClass(cls):
        shutil.rmtree(cls.base, ignore_errors=True)

    def setUp(self):
        self.assertEqual(self.compile_rc, 0, self.compile_out)
        self.root = os.path.join(self.base, self.id().rsplit(".", 1)[-1])
        shutil.rmtree(self.root, ignore_errors=True)
        os.makedirs(os.path.join(self.root, "lists"))
        shutil.copy(os.path.join(ROOT, "lists", "ai-chatbots.txt"),
                    os.path.join(self.root, "lists"))
        self.set_hosts(self.ORIGINAL)
        self.n = 0

    # -- helpers -------------------------------------------------------------
    def set_hosts(self, data):
        with open(os.path.join(self.root, "hosts"), "wb") as fh:
            fh.write(data)

    def hosts(self):
        with open(os.path.join(self.root, "hosts"), "rb") as fh:
            return fh.read()

    def kv(self, name):
        path = os.path.join(self.root, "siteblock", name)
        with open(path, "r", encoding="utf-8") as fh:
            return {k: v[0] for k, v in self.mod.parse_kv(fh.read()).items()}

    def run_helper(self, args):
        out = os.path.join(self.root, "out.txt")
        if os.path.exists(out):
            os.remove(out)
        e = _env()
        e["INPUTTOGGLE_TEST"] = "1"
        rc = subprocess.run([self.exe, "--test-root", self.root, "--out", out] + args, env=e,
                            stdout=subprocess.PIPE, stderr=subprocess.PIPE, timeout=60).returncode
        text = ""
        if os.path.exists(out):
            with open(out, "r", encoding="utf-8") as fh:
                text = fh.read().strip()
        return rc, text

    def request(self, action, fields, req_id=None, issued=None):
        self.n += 1
        req_id = req_id or "%016x" % (0x5b000 + self.n)
        path = os.path.join(self.root, "request%d.txt" % self.n)
        with open(path, "w", encoding="utf-8", newline="\n") as fh:
            fh.write(self.mod.format_siteblock_request(action, fields, req_id, issued=issued))
        rc, out = self.run_helper(["--request", path])
        res = {}
        if os.path.exists(os.path.join(self.root, "siteblock", "result.txt")):
            res = self.kv("result.txt")
        return rc, out, (res if res.get("id") == req_id else {})

    def set_pin(self, pin="1234"):
        rc, out, res = self.request("siteblock-pin", [("new_pin", pin)])
        self.assertEqual((rc, res.get("result")), (0, "ok"), out)

    def config(self, mode, sites=(), lists=(), days=None, pin="1234"):
        cfg = {"mode": mode, "days": days or {}, "lists": list(lists), "sites": list(sites)}
        return self.request("siteblock-config",
                            [("pin", pin)] + self.mod.config_request_fields(cfg))

    @staticmethod
    def window(start_min, end_min):
        f = lambda m: "%02d:%02d" % divmod(m % 1440, 60)      # noqa: E731
        return "%s-%s" % (f(start_min), f(end_min))

    def today(self):
        t = time.localtime()
        return self.mod.SITEBLOCK_DAYS[t.tm_wday], t.tm_hour * 60 + t.tm_min

    # -- tests -----------------------------------------------------------------
    def test_nothing_set_up_changes_nothing(self):
        rc, out = self.run_helper(["--siteblock-enforce"])
        self.assertEqual(rc, 0, out)
        self.assertIn("blocking=0 reason=off", out)
        self.assertEqual(self.hosts(), self.ORIGINAL)

    def test_block_and_unblock_restores_the_file_exactly(self):
        self.set_pin()
        rc, out, res = self.config("always", sites=["example.com"], lists=["ai-chatbots"])
        self.assertEqual((rc, res.get("result")), (0, "ok"), out)
        data = self.hosts()
        self.assertTrue(data.startswith(self.ORIGINAL))
        text = data.decode("ascii")
        self.mod_marker = "# >>> InputToggle site blocking"
        self.assertIn(self.mod_marker, text)
        for line in ("0.0.0.0 example.com", ":: example.com", "0.0.0.0 www.example.com",
                     ":: www.example.com", "0.0.0.0 chatgpt.com", "0.0.0.0 www.chatgpt.com",
                     "0.0.0.0 gemini.google.com"):
            self.assertIn("\r\n" + line + "\r\n", text)
        self.assertNotIn("www.gemini.google.com", text)
        st = self.kv("status.txt")
        self.assertEqual((st["blocking"], st["reason"], st["hosts"]), ("1", "always", "ok"))
        before = self.hosts()
        rc, out = self.run_helper(["--siteblock-enforce"])
        self.assertIn("changed=0", out)                      # nothing rewritten
        self.assertEqual(self.hosts(), before)
        rc, out, res = self.config("off", sites=["example.com"])
        self.assertEqual(res.get("result"), "ok", out)
        self.assertEqual(self.hosts(), self.ORIGINAL)

    def test_empty_site_list_blocks_nothing(self):
        self.set_pin()
        self.config("always", sites=["example.com"])
        self.assertNotEqual(self.hosts(), self.ORIGINAL)
        rc, out, res = self.config("always")                  # every site removed
        self.assertEqual((rc, res.get("result")), (0, "ok"), out)
        self.assertEqual(self.hosts(), self.ORIGINAL)
        st = self.kv("status.txt")
        self.assertEqual((st["mode"], st["blocking"], st["reason"]), ("always", "0", "no-sites"))

    def test_file_without_final_newline_and_with_lf_lines(self):
        self.set_pin()
        original = b"127.0.0.1 localhost\n10.0.0.5 nas.local"
        self.set_hosts(original)
        self.config("always", sites=["example.com"])
        self.assertIn(b"10.0.0.5 nas.local\r\n# >>> InputToggle", self.hosts())
        self.config("off")
        self.assertEqual(self.hosts(), original + b"\r\n")

    def test_only_its_own_lines_are_removed(self):
        self.set_pin()
        self.config("always", sites=["example.com"])
        data = self.hosts().replace(b"0.0.0.0 www.example.com\r\n",
                                    b"0.0.0.0 www.example.com\r\n192.168.1.9 printer.lan\r\n")
        self.set_hosts(data)
        self.config("off")
        out = self.hosts()
        self.assertEqual(out, self.ORIGINAL + b"192.168.1.9 printer.lan\r\n")
        # a block that lost its end marker ends at its first line that is not an entry
        self.set_hosts(self.ORIGINAL + b"# >>> InputToggle site blocking (managed by InputToggle,"
                       b" do not edit) >>>\r\n0.0.0.0 example.com\r\n:: example.com\r\n"
                       b"10.1.1.1 keep.lan\r\n0.0.0.0 mine.example\r\n")
        rc, out = self.run_helper(["--siteblock-enforce"])
        self.assertEqual(rc, 0, out)
        self.assertEqual(self.hosts(), self.ORIGINAL + b"10.1.1.1 keep.lan\r\n"
                         b"0.0.0.0 mine.example\r\n")

    def test_hosts_file_with_a_byte_order_mark(self):
        bom = b"\xef\xbb\xbf"
        self.set_pin()
        for original in (bom + b"127.0.0.1 localhost\r\n", bom):
            self.set_hosts(original)
            self.config("always", sites=["example.com"])
            data = self.hosts()
            self.assertTrue(data.startswith(original), data[:40])
            self.assertEqual(data.count(b"# >>> InputToggle"), 1)
            self.config("always", sites=["example.com", "example.org"])
            self.assertEqual(self.hosts().count(b"# >>> InputToggle"), 1)
            self.config("off")
            self.assertEqual(self.hosts(), original)
        # a block right after the mark (the file had nothing else)
        self.set_hosts(bom + b"# >>> InputToggle site blocking (managed by InputToggle, do not"
                       b" edit) >>>\r\n0.0.0.0 example.com\r\n# <<< InputToggle site blocking"
                       b" <<<\r\n")
        rc, out = self.run_helper(["--siteblock-enforce"])
        self.assertEqual((rc, self.hosts()), (0, bom), out)

    def test_read_only_hosts_stays_read_only(self):
        import stat
        self.set_pin()
        path = os.path.join(self.root, "hosts")
        os.chmod(path, stat.S_IREAD)
        try:
            rc, out, res = self.config("always", sites=["example.com"])
            self.assertEqual(res.get("result"), "ok", out)
            self.assertIn(b"0.0.0.0 example.com", self.hosts())
            self.assertFalse(os.stat(path).st_mode & stat.S_IWRITE)
        finally:
            os.chmod(path, stat.S_IREAD | stat.S_IWRITE)

    def test_pin_rules(self):
        rc, out, res = self.config("always", sites=["example.com"])
        self.assertEqual(res.get("result"), "no-pin", out)
        self.set_pin("2468")
        rc, out, res = self.request("siteblock-pin", [("new_pin", "1111")])
        self.assertEqual((res.get("result"), res.get("detail")), ("invalid", "pin-already-set"))
        rc, out, res = self.request("siteblock-pin", [("pin", "2468"), ("new_pin", "1357")])
        self.assertEqual(res.get("result"), "ok", out)
        rc, out, res = self.config("always", sites=["example.com"], pin="2468")
        self.assertEqual((rc, res.get("result"), res.get("tries_left")), (2, "wrong-pin", "4"))
        self.assertEqual(self.hosts(), self.ORIGINAL)
        rc, out, res = self.config("always", sites=["example.com"], pin="1357")
        self.assertEqual(res.get("result"), "ok", out)
        with open(os.path.join(self.root, "siteblock", "private", "pin.txt"), "r") as fh:
            stored = fh.read()
        self.assertNotIn("1357", stored)
        self.assertIn("iter=100000", stored)

    def test_damaged_pin_file_still_counts_as_a_pin(self):
        self.set_pin("1234")
        self.config("always", sites=["example.com"])
        blocked = self.hosts()
        pin_txt = os.path.join(self.root, "siteblock", "private", "pin.txt")
        for damaged in (b"", b"v=1\r\nsalt=zz\r\n", b"v=1\r\niter=100000\r\nsalt=00\r\n"):
            with open(pin_txt, "wb") as fh:
                fh.write(damaged)
            rc, out, res = self.request("siteblock-pin", [("new_pin", "9999")])
            self.assertEqual((res.get("result"), res.get("detail")), ("invalid", "pin-already-set"))
            rc, out, res = self.request("siteblock-pin", [("pin", "1234"), ("new_pin", "9999")])
            self.assertEqual(res.get("result"), "pin-damaged", out)
            rc, out, res = self.config("off", pin="1234")
            self.assertEqual(res.get("result"), "pin-damaged", out)
            rc, out, res = self.request("siteblock-allow", [("pin", "1234"), ("minutes", "30")])
            self.assertEqual(res.get("result"), "pin-damaged", out)
            self.assertEqual(self.hosts(), blocked)
        rc, out = self.run_helper(["--siteblock-enforce"])
        self.assertEqual(self.kv("status.txt")["pin"], "set")
        # the forgotten-PIN steps: delete the private folder
        shutil.rmtree(os.path.join(self.root, "siteblock", "private"))
        self.set_pin("4321")
        rc, out, res = self.config("off", pin="4321")
        self.assertEqual(res.get("result"), "ok", out)
        self.assertEqual(self.hosts(), self.ORIGINAL)

    def test_lockout_after_five_wrong_pins(self):
        self.set_pin("1234")
        for i in range(4):
            rc, out, res = self.request("siteblock-allow", [("pin", "000%d" % i), ("minutes", "30")])
            self.assertEqual((res.get("result"), res.get("tries_left")), ("wrong-pin", str(4 - i)))
        rc, out, res = self.request("siteblock-allow", [("pin", "0009"), ("minutes", "30")])
        self.assertEqual(res.get("result"), "wrong-pin")
        self.assertGreater(int(res.get("locked_until")), time.time() + 800)
        rc, out, res = self.request("siteblock-allow", [("pin", "1234"), ("minutes", "30")])
        self.assertEqual(res.get("result"), "locked", "the right PIN must wait out the lock")

    def test_allow_for_a_while_then_resume(self):
        self.set_pin()
        self.config("always", sites=["example.com"])
        rc, out, res = self.request("siteblock-allow", [("pin", "1234"), ("minutes", "60")])
        self.assertEqual(res.get("result"), "ok", out)
        self.assertEqual(self.hosts(), self.ORIGINAL)
        st = self.kv("status.txt")
        self.assertEqual((st["blocking"], st["reason"]), ("0", "allowed"))
        until = int(st["allow_until"])
        self.assertTrue(time.time() + 3540 <= until <= time.time() + 3660, until)
        self.assertEqual(until % 60, 0)
        self.assertEqual(int(st["until"]), until)
        rc, out, res = self.request("siteblock-resume", [])           # no PIN needed
        self.assertEqual(res.get("result"), "ok", out)
        self.assertIn(b"0.0.0.0 example.com", self.hosts())
        for minutes in ("0", "1441", "x"):
            rc, out, res = self.request("siteblock-allow", [("pin", "1234"), ("minutes", minutes)])
            self.assertEqual((res.get("result"), res.get("detail")), ("invalid", "bad-minutes"))

    def test_schedule(self):
        self.set_pin()
        day, now = self.today()
        if now % 1440 > 1435 or now < 3:
            self.skipTest("too close to midnight")
        rc, out, res = self.config("schedule", sites=["example.com"],
                                   days={day: self.window(now - 2, now + 120)})
        self.assertEqual(res.get("result"), "ok", out)
        st = self.kv("status.txt")
        self.assertEqual((st["blocking"], st["reason"]), ("1", "schedule"))
        self.assertGreater(int(st["until"]), time.time())
        self.assertIn(b"0.0.0.0 example.com", self.hosts())
        rc, out, res = self.config("schedule", sites=["example.com"],
                                   days={day: self.window(now + 60, now + 120)})
        st = self.kv("status.txt")
        self.assertEqual((st["blocking"], st["reason"]), ("0", "outside-schedule"))
        self.assertEqual(self.hosts(), self.ORIGINAL)
        with open(os.path.join(self.root, "siteblock", "config.txt"), "r") as fh:
            self.assertIn("mode=schedule", fh.read())

    def test_bad_requests_are_refused(self):
        self.set_pin()
        cases = [
            ("siteblock-config", [("pin", "1234"), ("mode", "always"), ("site", "copilot.microsoft.com")],
             "protected-site"),
            ("siteblock-config", [("pin", "1234"), ("mode", "always"), ("site", "not a site")],
             "bad-site"),
            ("siteblock-config", [("pin", "1234"), ("mode", "nuke")], "bad-mode"),
            ("siteblock-config", [("pin", "1234"), ("mode", "schedule"), ("mon", "25:00-26:00")],
             "bad-time-mon"),
            ("siteblock-config", [("pin", "1234"), ("site", "example.com")], "missing-mode"),
            ("siteblock-config", [("pin", "1234"), ("mode", "always"), ("list", "everything")],
             "unknown-list"),
            ("siteblock-resume", [("pin", "1234")], "key-not-allowed-pin"),
            ("siteblock-allow", [("pin", "1234"), ("minutes", "5"), ("minutes", "6")],
             "duplicate-minutes"),
        ]
        for action, fields, detail in cases:
            rc, out, res = self.request(action, fields)
            self.assertEqual((rc, res.get("result"), res.get("detail")), (2, "invalid", detail),
                             (action, fields, out))
        many = [("site", "s%d.example.com" % i) for i in range(101)]
        rc, out, res = self.request("siteblock-config", [("pin", "1234"), ("mode", "always")] + many)
        self.assertEqual(res.get("detail"), "too-many-sites", out)
        self.assertEqual(self.hosts(), self.ORIGINAL)

    def test_replayed_and_stale_requests_are_refused(self):
        self.set_pin()
        rc, out, res = self.request("siteblock-resume", [], req_id="00000000feedbeef")
        self.assertEqual(res.get("result"), "ok", out)
        rc, out, res = self.request("siteblock-resume", [], req_id="00000000feedbeef")
        self.assertEqual((res.get("result"), res.get("detail")), ("invalid", "replayed-request"))
        rc, out, res = self.request("siteblock-resume", [], issued=int(time.time()) - 3600)
        self.assertEqual((rc, out), (2, "ERROR stale-request"))
        # a device line has no place in a site-blocking request
        path = os.path.join(self.root, "mixed.txt")
        with open(path, "w", newline="\n") as fh:
            fh.write("action=siteblock-resume\nissued=%d\nid=0123456789abcdef\n"
                     "device=HID\\X\\1\n" % int(time.time()))
        rc, out = self.run_helper(["--request", path])
        self.assertEqual((rc, out), (2, "ERROR bad-siteblock-request"))

    def test_uninstall_cleans_up(self):
        self.set_pin()
        self.config("always", sites=["example.com"], lists=["ai-chatbots"])
        self.assertNotEqual(self.hosts(), self.ORIGINAL)
        rc, out = self.run_helper(["--siteblock-uninstall"])
        self.assertEqual(rc, 0, out)
        self.assertEqual(self.hosts(), self.ORIGINAL)
        self.assertFalse(os.path.exists(os.path.join(self.root, "siteblock")))

    def test_failed_uninstall_keeps_the_settings_for_another_try(self):
        import ctypes
        from ctypes import wintypes as wt
        k32 = ctypes.WinDLL("kernel32", use_last_error=True)
        k32.CreateFileW.argtypes = [wt.LPCWSTR, wt.DWORD, wt.DWORD, ctypes.c_void_p, wt.DWORD,
                                    wt.DWORD, wt.HANDLE]
        k32.CreateFileW.restype = wt.HANDLE
        self.set_pin()
        self.config("always", sites=["example.com"])
        blocked = self.hosts()
        # hold the hosts file open, shared with nobody, so the helper cannot read it
        h = k32.CreateFileW(os.path.join(self.root, "hosts"), 0x80000000, 0, None, 3, 0, None)
        self.assertNotEqual(h, wt.HANDLE(-1).value)
        try:
            rc, out = self.run_helper(["--siteblock-uninstall"])
        finally:
            k32.CloseHandle(h)
        self.assertNotEqual(rc, 0, out)
        self.assertIn("folder=kept", out)
        self.assertEqual(self.hosts(), blocked)
        self.assertTrue(os.path.exists(os.path.join(self.root, "siteblock", "private", "pin.txt")))
        rc, out = self.run_helper(["--siteblock-uninstall"])
        self.assertEqual(rc, 0, out)
        self.assertEqual(self.hosts(), self.ORIGINAL)
        self.assertFalse(os.path.exists(os.path.join(self.root, "siteblock")))

    def test_enforce_and_uninstall_need_the_test_env_to_redirect(self):
        e = _env()                                   # no INPUTTOGGLE_TEST
        for args in (["--siteblock-enforce", "--test-root", self.root],
                     ["--siteblock-uninstall", "--test-root", self.root],
                     ["--siteblock-enforce", "--siteblock-uninstall"],
                     ["--siteblock-enforce", "--validate-only"]):
            rc = subprocess.run([self.exe] + args, env=e, timeout=30).returncode
            self.assertEqual(rc, 4, args)
        self.assertEqual(self.hosts(), self.ORIGINAL)


@unittest.skipUnless(LOCAL, SKIP_REASON)
class PowerShellParseTests(unittest.TestCase):
    def test_all_ps1_parse(self):
        ps1 = [os.path.join(ROOT, "build.ps1")]
        inst = os.path.join(ROOT, "installer")
        ps1 += [os.path.join(inst, f) for f in os.listdir(inst) if f.lower().endswith(".ps1")]
        self.assertGreaterEqual(len(ps1), 3, ps1)
        for path in ps1:
            script = (
                "$errs=$null; $toks=$null;"
                "[System.Management.Automation.Language.Parser]::ParseFile("
                "'%s',[ref]$toks,[ref]$errs) | Out-Null;"
                "if($errs -and $errs.Count){ $errs | ForEach-Object { $_.Message };"
                "exit 1 } else { 'OK' }" % path.replace("'", "''")
            )
            p = subprocess.run(["powershell.exe", "-NoProfile", "-NonInteractive",
                               "-Command", script],
                              stdout=subprocess.PIPE, stderr=subprocess.PIPE,
                              text=True, timeout=60, creationflags=CREATE_NO_WINDOW)
            self.assertEqual(p.returncode, 0,
                             "parse errors in %s:\n%s" % (path, p.stdout + p.stderr))


if __name__ == "__main__":
    unittest.main(verbosity=2)
