"""Exercise the packaged Windows Setup guard without changing an installed application."""

import argparse
import ctypes as ct
import ctypes.wintypes as wt
import json
from pathlib import Path
import shutil
import subprocess
import time
import uuid


user32 = ct.WinDLL("user32", use_last_error=True)
window_callback = ct.WINFUNCTYPE(wt.BOOL, wt.HWND, wt.LPARAM)
user32.EnumWindows.argtypes = (window_callback, wt.LPARAM)
user32.GetWindowThreadProcessId.argtypes = (wt.HWND, ct.POINTER(wt.DWORD))
user32.GetWindowTextW.argtypes = (wt.HWND, wt.LPWSTR, ct.c_int)
user32.GetDlgItem.argtypes = (wt.HWND, ct.c_int)
user32.GetDlgItem.restype = wt.HWND
user32.PostMessageW.argtypes = (wt.HWND, wt.UINT, wt.WPARAM, wt.LPARAM)


def wait_for_setup_dialog(process):
    windows = []

    @window_callback
    def collect(window, _):
        pid = wt.DWORD()
        user32.GetWindowThreadProcessId(window, ct.byref(pid))
        if pid.value == process.pid:
            text = ct.create_unicode_buffer(128)
            user32.GetWindowTextW(window, text, len(text))
            if text.value == "Image Reducer Setup":
                windows.append(window)
        return True

    for _ in range(150):
        user32.EnumWindows(collect, 0)
        if windows:
            return windows[0]
        if process.poll() is not None:
            break
        time.sleep(0.1)
    raise AssertionError(f"Setup did not open its running-app confirmation, exit={process.poll()}")


def hello(worker):
    worker.stdin.write('{"v":1,"id":"check","op":"hello"}\n')
    worker.stdin.flush()
    assert json.loads(worker.stdout.readline())["ok"]


def run(setup, worker, scratch):
    root = scratch / f"guard-{uuid.uuid4().hex}" / "Fake Image Reducer"
    current = root / "current"
    current.mkdir(parents=True)
    for image in ("ImageReducer.Worker.exe", "ImageReducer.exe"):
        test_exe = current / image
        shutil.copyfile(worker, test_exe)
        with subprocess.Popen([test_exe], stdin=subprocess.PIPE, stdout=subprocess.PIPE, text=True) as busy:
            try:
                hello(busy)
                # Exercise a separate -t value and --installto= syntax with spaces.
                result = subprocess.run([setup, "--silent", "-t", root], timeout=15)
                assert result.returncode == 1618, result.returncode
                hello(busy)
                dialog = subprocess.Popen([setup, f"--installto={root}"])
                try:
                    window = wait_for_setup_dialog(dialog)
                    assert user32.GetDlgItem(window, 4) and user32.GetDlgItem(window, 2), "Setup must offer Retry and Cancel"
                    hello(busy)
                    assert user32.PostMessageW(window, 0x0111, 2, 0)  # WM_COMMAND / IDCANCEL
                    assert dialog.wait(timeout=15) == 1223
                    hello(busy)
                    assert list(root.iterdir()) == [current]
                finally:
                    if dialog.poll() is None:
                        dialog.terminate()
                        dialog.wait(timeout=15)
            finally:
                busy.stdin.close()
                busy.wait(timeout=15)
        test_exe.unlink()
    print("Setup refused silent updates and waited for confirmation with an app or worker running. Cancel preserved both processes.")


if __name__ == "__main__":
    parser = argparse.ArgumentParser()
    parser.add_argument("setup", type=Path)
    parser.add_argument("worker", type=Path)
    parser.add_argument("scratch", type=Path)
    args = parser.parse_args()
    run(args.setup.resolve(), args.worker.resolve(), args.scratch.resolve())
