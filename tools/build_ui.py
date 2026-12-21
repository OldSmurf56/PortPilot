"""Assemble src/PortPilot/ui/index.html from ui/template.html + the helper and ESPHome bridge sources.

The same page runs inside PortPilot.exe (WebView2) and as a Claude desktop artifact.
Usage: python tools/build_ui.py [output-path]
"""
import pathlib
import sys

root = pathlib.Path(__file__).resolve().parent.parent
template = (root / "ui" / "template.html").read_text(encoding="utf-8")
helper = (root / "src" / "PortPilot" / "Helper.cs").read_text(encoding="utf-8")
api = (root / "ui" / "cpb_api.py").read_text(encoding="utf-8")
for name, text in (("Helper.cs", helper), ("cpb_api.py", api)):
    if "</script" in text.lower():
        sys.exit(f"{name} must not contain '</script'")
html = template.replace("/*HELPER_SRC*/", helper).replace("/*API_SRC*/", api)
out = pathlib.Path(sys.argv[1]) if len(sys.argv) > 1 else root / "src" / "PortPilot" / "ui" / "index.html"
out.parent.mkdir(parents=True, exist_ok=True)
out.write_text(html, encoding="utf-8", newline="\n")
print(f"wrote {out} ({len(html):,} bytes)")
