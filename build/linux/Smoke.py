"""Launch a package on Xvfb and exercise its worker with the offline workflow fixture."""

import base64
import ctypes
import json
import os
from pathlib import Path
import re
import signal
import struct
import subprocess
import sys
import time


worker = Path(sys.argv[1])
fixture = Path(sys.argv[2])
package = {
    "Id": "org.example.demo",
    "Assembly": fixture.name,
    "Files": {fixture.name: base64.b64encode(fixture.read_bytes()).decode()},
    "Services": [],
}
load = json.dumps({"Method": "load", "Value": package}).encode()
result = subprocess.run([worker], input=struct.pack("<I", len(load)) + load,
                        stdout=subprocess.PIPE, timeout=15, check=True)
reply = json.loads(result.stdout[4:])
if reply["Method"] != "ok" or reply["Value"]["Id"] != package["Id"]:
    sys.exit("PluginHost could not load the offline fixture")


def window(title):
    tree = subprocess.check_output(["xwininfo", "-root", "-tree"], timeout=5)
    match = re.search(rb'(0x[0-9a-f]+) "' + re.escape(title.encode()) + rb'":', tree)
    if match:
        state = subprocess.run(["xwininfo", "-id", match[1]], capture_output=True, timeout=5)
        if b"Map State: IsViewable" in state.stdout:
            return int(match[1], 16)


def check_desktop(main):
    x11 = ctypes.CDLL("libX11.so.6")
    xtest = ctypes.CDLL("libXtst.so.6")
    x11.XOpenDisplay.restype = ctypes.c_void_p
    display = ctypes.c_void_p(x11.XOpenDisplay(None))
    if not display:
        sys.exit("Could not connect to Xvfb")

    def press(*keys):
        codes = [x11.XKeysymToKeycode(display, x11.XStringToKeysym(key.encode())) for key in keys]
        for code in codes:
            xtest.XTestFakeKeyEvent(display, code, True, 0)
        for code in reversed(codes):
            xtest.XTestFakeKeyEvent(display, code, False, 0)
        x11.XSync(display, False)
        time.sleep(0.15)

    x11.XSetInputFocus(display, main, 2, 0)
    # Focus the downloads filter and tab backwards past Add links to Open torrent.
    press("Control_L", "f")
    press("Shift_L", "Tab")
    press("Shift_L", "Tab")
    press("Return")
    for _ in range(70):
        picker = window("Open a torrent file")
        if picker:
            break
        time.sleep(0.1)
    else:
        sys.exit("Could not open the file picker")
    x11.XSetInputFocus(display, picker, 2, 0)
    press("Escape")
    for _ in range(50):
        if not window("Open a torrent file"):
            break
        time.sleep(0.1)
    else:
        sys.exit("Could not dismiss the file picker")

    # Xvfb has no window manager. Deliver the same close request as a title bar button.
    class ClientMessage(ctypes.Structure):
        _fields_ = [("type", ctypes.c_int), ("serial", ctypes.c_ulong), ("send_event", ctypes.c_int),
                    ("display", ctypes.c_void_p), ("window", ctypes.c_ulong), ("message_type", ctypes.c_ulong),
                    ("format", ctypes.c_int), ("data", ctypes.c_long * 5)]

    message = ClientMessage(type=33, display=display, window=main, format=32,
                            message_type=x11.XInternAtom(display, b"WM_PROTOCOLS", False))
    message.data[0] = x11.XInternAtom(display, b"WM_DELETE_WINDOW", False)
    x11.XSendEvent(display, main, False, 0, ctypes.byref(message))
    x11.XCloseDisplay(display)


database = Path.home() / ".local/share/Daunloader/state.db"
database.parent.mkdir(parents=True)
database.with_name("settings.json").write_text(json.dumps({
    "Tray": True, "CloseToTray": True, "MinimizeToTray": True,
    "Theme": "Light" if "--appimage-extract-and-run" in sys.argv else "Dark",
}))
with subprocess.Popen(sys.argv[3:], start_new_session=True) as app:
    try:
        for _ in range(200):
            if app.poll() is not None:
                sys.exit(f"Desktop exited during startup ({app.returncode})")
            if database.is_file() and database.stat().st_size:
                if main := window("Daunloader"):
                    time.sleep(1)
                    check_desktop(main)
                    if app.wait(timeout=15) != 0:
                        sys.exit("Desktop did not exit cleanly")
                    print("Opened and cancelled the file picker. Closed without a tray host.")
                    break
            time.sleep(0.1)
        else:
            sys.exit("Desktop did not open a window and create a database")
    finally:
        # In extract-and-run mode the AppImage runtime waits on a child process.
        if app.poll() is None:
            os.killpg(app.pid, signal.SIGTERM)
        try:
            app.wait(timeout=5)
        except subprocess.TimeoutExpired:
            os.killpg(app.pid, signal.SIGKILL)
