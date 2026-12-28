"""Compile the Android networking/command functions against host-only stubs.

Run with a C11 compiler in CC. No NDK, Java VM, real sockets or client are used.
"""
import os
import re
import subprocess
import tempfile
import unittest
from pathlib import Path


HERE = Path(__file__).resolve().parent
ROOT = HERE.parents[1]
CPP = ROOT / "android/app/src/main/cpp"


def functions(path, names):
    """Keep production bodies intact, omitting the Android SDK headers and unrelated JNI code."""
    source = path.read_text(encoding="utf-8")
    for name in names:
        function = re.search(r"^[\w *]+\b" + name + r"\([^;{}]*\)\n\{\n.*?^\}",
                             source, re.MULTILINE | re.DOTALL)
        if not function:
            raise AssertionError(f"unable to isolate {name} in {path.name}")
        yield function.group()


class AndroidNativeTests(unittest.TestCase):
    def test_mock_transport(self):
        bodies = [
            *functions(CPP / "platform_android.c", (
                "na_android_bind_failed", "bind_source", "open_bound", "address_family",
                "na_pf_tcp_connect_from", "na_pf_udp_send",
            )),
            *functions(CPP / "netauth_jni.c", (
                "tick_deadline", "request_timeout", "post", "from_handle", "command", "startup_cleanup",
            )),
        ]
        with tempfile.TemporaryDirectory() as directory:
            out = Path(directory) / ("android-stub.exe" if os.name == "nt" else "android-stub")
            jni = (CPP / "netauth_jni.c").read_text(encoding="utf-8")
            limit = next(line for line in jni.splitlines() if line.startswith("#define DISCONNECT_LIMIT_MS "))
            (out.parent / "tested_functions.inc").write_text("\n".join([limit, *bodies]) + "\n", encoding="utf-8")
            subprocess.run([os.environ.get("CC", "cc"), "-std=c11", "-DNA_PLATFORM_ANDROID=1", "-Wall", "-Werror",
                            "-I", str(ROOT / "src/core"), "-I", directory, str(HERE / "native_stub.c"),
                            str(ROOT / "src/core/config/config.c"), str(ROOT / "src/core/config/json.c"),
                            str(ROOT / "src/core/protocol/protocol.c"),
                            "-o", str(out)], check=True, cwd=directory)
            subprocess.run([str(out)], check=True, cwd=directory, timeout=10)


if __name__ == "__main__":
    unittest.main()
