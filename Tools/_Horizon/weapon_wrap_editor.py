#!/usr/bin/env python3
"""
_Horizon: визуальный веб-редактор обёрток (скинов) оружия одним HTML-файлом.

Всё вшито в страницу: игровой шейдер weapon_wrap.swsl (в WebGL2), спрайты оружия и все обёртки из wraps.yml.
Исходники страницы — Tools/_Horizon/wraps_site/ (editor.html, editor.js, wrap-gl.js, site.css);
весь сайт с каталогом и библиотекой собирает weapon_wrap_site.py.

Использование:
    python3 Tools/_Horizon/weapon_wrap_editor.py [выход.html]
"""
import sys
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent))
import weapon_wrap_site  # noqa: E402

if __name__ == "__main__":
    weapon_wrap_site.build_editor_single(Path(sys.argv[1]) if len(sys.argv) > 1 else Path("weapon_wraps_editor.html"))
