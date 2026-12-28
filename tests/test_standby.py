"""Keep a second desktop transport responsive without allocating a second WPF UI."""
import ctypes
from ctypes import wintypes
import json
import os
from pathlib import Path
import subprocess
import tempfile
import threading
import unittest

EXE = Path(__file__).resolve().parents[1] / "plugins/parallel-mode/ParallelMode.exe"


def profile(home):
    # Same Windows session mutex as the composer. Use only this ASCII temp profile.
    key = 0
    for char in str(home).upper():
        key = (key * 31 + ord(char)) & 0xffffffff
    return rf"Local\CodexParallelMode.Composer.{key:08X}.Mutex"


@unittest.skipUnless(os.name == "nt", "Windows only")
class SecondaryTransport(unittest.TestCase):
    def test_standby_serves_stdio_without_loading_the_presentation_engine(self):
        api = ctypes.WinDLL("kernel32", use_last_error=True)
        api.CreateMutexW.argtypes = (wintypes.LPVOID, wintypes.BOOL, wintypes.LPCWSTR)
        api.CreateMutexW.restype = wintypes.HANDLE
        api.ReleaseMutex.argtypes = api.CloseHandle.argtypes = (wintypes.HANDLE,)
        with tempfile.TemporaryDirectory(prefix="parallel-standby-") as temp:
            owner = api.CreateMutexW(None, True, profile(Path(temp).resolve()))
            self.assertTrue(owner and ctypes.get_last_error() != 183, "test mutex unavailable")
            # Do not let this transport take ownership or show anything on the desktop.
            env = dict(os.environ, CODEX_HOME=str(Path(temp).resolve()))
            env.pop("CODEX_PARALLEL_HEADLESS", None)
            try:
                with subprocess.Popen([EXE, "--mcp"], stdin=subprocess.PIPE,
                                      stdout=subprocess.PIPE, text=True, env=env,
                                      encoding="utf-8", cwd=temp) as proc:
                    watchdog = threading.Timer(15, proc.kill)
                    watchdog.start()
                    try:
                        def ping(i):
                            proc.stdin.write(json.dumps(dict(jsonrpc="2.0", id=i, method="ping")) + "\n")
                            proc.stdin.flush()
                            self.assertEqual(json.loads(proc.stdout.readline())["id"], i)
                        ping(1)
                        libs = subprocess.check_output(
                            ["pwsh.exe", "-NoProfile", "-NonInteractive", "-Command",
                             f"(Get-Process -Id {proc.pid} -ErrorAction Stop).Modules.ModuleName"],
                            timeout=8, text=True, encoding="utf-8", creationflags=subprocess.CREATE_NO_WINDOW)
                        ping(2)
                        self.assertIn("clr.dll", libs.lower())
                        self.assertNotIn("wpfgfx_v0400.dll", libs.lower().splitlines(),
                                         "standby connections must not load the WPF rendering engine")
                    finally:
                        proc.stdin.close()
                        try:
                            proc.wait(5)
                        finally:
                            watchdog.cancel()
                            if proc.poll() is None:
                                proc.kill()
                                proc.wait(5)
                    self.assertEqual(proc.returncode, 0)
            finally:
                api.ReleaseMutex(owner)
                api.CloseHandle(owner)
