#!/usr/bin/env python3
"""Convert OpenMix's Windows app.ico (PNG-compressed frames) into a macOS AppIcon.icns.

usage: ico2icns.py <app.ico> <out.icns>

Uses only tools that ship with macOS: sips (scale) and iconutil (build the .icns).
"""
import os
import shutil
import struct
import subprocess
import sys
import tempfile


def read_ico_pngs(path):
    data = open(path, "rb").read()
    reserved, kind, count = struct.unpack_from("<HHH", data, 0)
    if reserved != 0 or kind != 1:
        raise SystemExit(f"{path}: not a Windows .ico file")
    pngs = {}
    for i in range(count):
        w, h, colors, _, planes, bits, size, off = struct.unpack_from("<BBBBHHII", data, 6 + 16 * i)
        w = w or 256
        h = h or 256
        blob = data[off:off + size]
        if blob[:8] == b"\x89PNG\r\n\x1a\n":
            pngs[(w, h)] = blob
    return pngs


def main():
    if len(sys.argv) != 3:
        raise SystemExit(__doc__)
    ico, out = sys.argv[1], sys.argv[2]
    pngs = read_ico_pngs(ico)
    if not pngs:
        raise SystemExit(f"{ico}: no PNG-compressed frames found")
    largest = max(pngs, key=lambda s: s[0])
    tmp = tempfile.mkdtemp(prefix="openmix-icon-")
    try:
        iconset = os.path.join(tmp, "AppIcon.iconset")
        os.makedirs(iconset)

        def put(px, name):
            dst = os.path.join(iconset, name)
            if (px, px) in pngs:
                open(dst, "wb").write(pngs[(px, px)])
            else:
                # scale up from the largest available frame
                src = os.path.join(tmp, f"src{largest[0]}.png")
                if not os.path.exists(src):
                    open(src, "wb").write(pngs[largest])
                subprocess.run(["sips", "-z", str(px), str(px), src, "--out", dst],
                               check=True, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)

        # The names iconutil expects. @2x files are the next size up.
        for points in (16, 32, 128, 256, 512):
            put(points, f"icon_{points}x{points}.png")
            put(points * 2, f"icon_{points}x{points}@2x.png")

        subprocess.run(["iconutil", "-c", "icns", iconset, "-o", out], check=True)
    finally:
        shutil.rmtree(tmp, ignore_errors=True)


if __name__ == "__main__":
    main()
