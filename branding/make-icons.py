#!/usr/bin/env python3
"""Builds HIDE's app icons from branding/hide_logo.svg, in the same tile design as HENGINE's and HIMAGINE's.
Needs rsvg-convert and magick."""
import pathlib, struct, subprocess, tempfile
import xml.etree.ElementTree as ET

here = pathlib.Path(__file__).resolve().parent
root = here.parent
ns = "{http://www.w3.org/2000/svg}"


def shapes(colour):
    """The logo's shapes of one colour: the H is gold, the code mark is green."""
    out = []
    for e in ET.parse(here / "hide_logo.svg").getroot().iter():
        if e.get("fill", "").lower() != colour:
            continue
        rule = f' fill-rule="{e.get("fill-rule")}"' if e.get("fill-rule") else ""
        tag = e.tag.replace(ns, "")
        if tag == "path":
            out.append(f'<path{rule} d="{e.get("d")}"/>')
        elif tag == "polygon":
            out.append(f'<polygon{rule} points="{e.get("points")}"/>')
    return "".join(out)


GOLD = shapes("#10F178")
GREEN = shapes("#3CE78B")
# Flat style: solid colours only. No glow, gradients or edge line.
TILE = "#0B1B12"


def place(scale, centre=(128, 128)):
    return f'transform="translate(128 128) scale({scale}) translate({-centre[0]} {-centre[1]})"'


def glyph(scale, centre=(128, 128)):
    return (f'<g transform="translate(128 128) scale({scale}) translate({-centre[0]} {-centre[1]})"><g fill="#10F178">{GOLD}</g>'
            f'<g fill="#3CE78B">{GREEN}</g></g>')


def svg(body):
    return f'<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 256 256">{body}</svg>\n'


def backdrop(shape, inside=""):
    return f'<g fill="{TILE}">{shape}</g>{inside}'


def render(source, size):
    with tempfile.NamedTemporaryFile("w", suffix=".svg") as f:
        f.write(source)
        f.flush()
        return subprocess.run(["rsvg-convert", "-w", str(size), "-h", str(size), f.name], capture_output=True, check=True).stdout


def webp(source, size, target):
    subprocess.run(["magick", "png:-", "-define", "webp:lossless=true", str(target)], input=render(source, size), check=True)


def ico(source, target):
    sizes = [16, 24, 32, 48, 64, 128, 256]
    frames = [render(source, n) for n in sizes]
    offset = 6 + 16 * len(sizes)
    head = struct.pack("<HHH", 0, 1, len(sizes))
    for n, frame in zip(sizes, frames):
        head += struct.pack("<BBBBHHII", n % 256, n % 256, 0, 0, 1, 32, len(frame), offset)
        offset += len(frame)
    target.write_bytes(head + b"".join(frames))


ROUNDED = '<rect x="8" y="8" width="240" height="240" rx="58"/>'
tile = svg(backdrop(ROUNDED, glyph(0.92)))
round_tile = svg(backdrop('<circle cx="128" cy="128" r="120"/>', glyph(0.82)))
# Android's adaptive icon: the launcher cuts the shape out of the middle two thirds, so the logo is centred on its own
# outline and kept well inside the safe circle.
ADAPTIVE, MIDDLE = 0.52, (135, 130)
background = svg(backdrop('<rect width="256" height="256"/>'))
foreground = svg(glyph(ADAPTIVE, MIDDLE))
monochrome = svg(f'<g {place(ADAPTIVE, MIDDLE)} fill="#FFFFFF">{GOLD}{GREEN}</g>')

(here / "hide_app_icon.svg").write_text(tile)
for target in ("Desktop/Assets/HIDE.ico", "Installer/Assets/logo.ico", "Uninstaller/Assets/logo.ico"):
    ico(tile, root / target)
for density, factor in {"mdpi": 1, "hdpi": 1.5, "xhdpi": 2, "xxhdpi": 3, "xxxhdpi": 4}.items():
    folder = root / f"Android/app/src/main/res/mipmap-{density}"
    webp(tile, int(48 * factor), folder / "ic_launcher.webp")
    webp(round_tile, int(48 * factor), folder / "ic_launcher_round.webp")
    webp(background, int(108 * factor), folder / "ic_launcher_bg.webp")
    webp(foreground, int(108 * factor), folder / "ic_launcher_foreground.webp")
    webp(monochrome, int(108 * factor), folder / "ic_launcher_monochrome.webp")
print("icons written")
