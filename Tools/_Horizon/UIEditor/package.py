#!/usr/bin/env python3
"""
Собирает отдельную программу SS14 UI Editor в zip.

    python package.py                 # zip без Python (нужен установленный Python 3.8+)
    python package.py --with-python   # + встроенный Python для Windows (не нужно ничего устанавливать)

Результат: dist/SS14-UI-Editor-<версия>[-win64].zip
"""
import argparse
import io
import os
import re
import shutil
import time
import urllib.request
import zipfile

HERE = os.path.dirname(os.path.abspath(__file__))
PY_VER = "3.12.8"
PY_URL = "https://www.python.org/ftp/python/%s/python-%s-embed-amd64.zip" % (PY_VER, PY_VER)
TOP = "SS14-UI-Editor"

START_BAT = r"""@echo off
chcp 65001 >nul
cd /d "%~dp0"
title SS14 UI Editor
if exist "python\python.exe" (
    set "PY=python\python.exe"
) else (
    where py >nul 2>nul && (set "PY=py -3") || (set "PY=python")
)
%PY% ui_editor.py %*
if errorlevel 1 (
    echo.
    echo Не удалось запустить. Нужен Python 3.8+ ^(https://www.python.org^) или версия архива с встроенным Python.
    pause
)
"""

START_SH = """#!/usr/bin/env sh
# SS14 UI Editor — запуск на Linux / macOS (нужен python3)
cd "$(dirname "$0")" && exec python3 ui_editor.py "$@"
"""


def version():
    with open(os.path.join(HERE, "ui_editor.py"), encoding="utf-8") as fh:
        return re.search(r'VERSION = "([^"]+)"', fh.read()).group(1)


def add_file(z, arc, data, mode=0o644):
    info = zipfile.ZipInfo(TOP + "/" + arc, date_time=time.localtime()[:6])
    info.external_attr = (0o100000 | mode) << 16
    info.compress_type = zipfile.ZIP_DEFLATED
    z.writestr(info, data)


def fetch_python(cache_dir):
    os.makedirs(cache_dir, exist_ok=True)
    path = os.path.join(cache_dir, os.path.basename(PY_URL))
    if not os.path.isfile(path):
        print("Скачиваю", PY_URL)
        with urllib.request.urlopen(PY_URL, timeout=120) as r, open(path, "wb") as fh:
            shutil.copyfileobj(r, fh)
    return path


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--with-python", action="store_true", help="встроить Python для Windows (x64)")
    ap.add_argument("--out", default=os.path.join(HERE, "dist"))
    ap.add_argument("--cache", default=os.path.join(HERE, "dist", ".cache"))
    args = ap.parse_args()

    ver = version()
    os.makedirs(args.out, exist_ok=True)
    name = "SS14-UI-Editor-%s%s.zip" % (ver, "-win64" if args.with_python else "")
    out = os.path.join(args.out, name)
    with zipfile.ZipFile(out, "w", zipfile.ZIP_DEFLATED) as z:
        with open(os.path.join(HERE, "ui_editor.py"), "rb") as fh:
            add_file(z, "ui_editor.py", fh.read(), 0o755)
        for root, _dirs, files in os.walk(os.path.join(HERE, "static")):
            for f in sorted(files):
                full = os.path.join(root, f)
                rel = os.path.relpath(full, HERE).replace(os.sep, "/")
                with open(full, "rb") as fh:
                    add_file(z, rel, fh.read())
        with open(os.path.join(HERE, "README.md"), "rb") as fh:
            add_file(z, "README.md", fh.read())
        add_file(z, "START.bat", START_BAT.replace("\n", "\r\n").encode("utf-8"))
        add_file(z, "start.sh", START_SH.encode("utf-8"), 0o755)
        if args.with_python:
            with zipfile.ZipFile(fetch_python(args.cache)) as pz:
                for item in pz.infolist():
                    add_file(z, "python/" + item.filename, pz.read(item))
    print("Готово:", out, "(%.1f МБ)" % (os.path.getsize(out) / 1e6))


if __name__ == "__main__":
    main()
