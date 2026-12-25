#!/usr/bin/env python3
"""Draws the (dark mode) background of the installer disk image (a note at the bottom centre, the version at the bottom right).

Usage: make_dmg_background.py <version> <out-1x.png> <out-2x.png>
Needs Pillow. The window is 660 x 400 points; the second file is the same picture at twice the size for Retina screens.
"""
import sys

from PIL import Image, ImageDraw, ImageFont

W, H, S = 660, 400, 2

REGULAR = ["/System/Library/Fonts/Helvetica.ttc", "/System/Library/Fonts/HelveticaNeue.ttc",
           "/Library/Fonts/Arial.ttf", "/usr/share/fonts/truetype/dejavu/DejaVuSans.ttf"]
BOLD = ["/System/Library/Fonts/Helvetica.ttc", "/System/Library/Fonts/HelveticaNeue.ttc",
        "/Library/Fonts/Arial Bold.ttf", "/usr/share/fonts/truetype/dejavu/DejaVuSans-Bold.ttf"]


def font(candidates, size, index=0):
    for path in candidates:
        try:
            if path.endswith(".ttc"):
                return ImageFont.truetype(path, size, index=index)
            return ImageFont.truetype(path, size)
        except (OSError, IOError):
            continue
    return ImageFont.load_default(size)


def main(version, out1, out2):
    im = Image.new("RGB", (W * S, H * S), (36, 37, 41))
    d = ImageDraw.Draw(im)
    for y in range(H * S):                       # soft vertical gradient
        c = int(42 - 14 * y / (H * S))            # dark mode: charcoal, a little lighter at the top
        d.line([(0, y), (W * S, y)], fill=(c, c + 1, c + 5))

    def centered(text, y, f, fill):
        w = d.textlength(text, font=f)
        d.text(((W * S - w) / 2, y * S), text, font=f, fill=fill)

    centered("Drag ChopUnpack to Applications", 42, font(BOLD, 20 * S, 1), (236, 238, 242))

    y = 215 * S                                  # arrow between the two icons
    x0, x1 = 255 * S, 405 * S
    col = (118, 124, 138)
    d.line([(x0, y), (x1 - 18 * S, y)], fill=col, width=7 * S)
    d.polygon([(x1, y), (x1 - 30 * S, y - 20 * S), (x1 - 30 * S, y + 20 * S)], fill=col)

    centered("Universal App - Native on Apple Silicon and Intel", 352, font(REGULAR, 14 * S), (150, 154, 166))

    small = font(REGULAR, 12 * S)               # version, bottom right
    label = "ver. v%s" % version
    d.text((W * S - 20 * S - d.textlength(label, font=small), 354 * S), label, font=small, fill=(150, 154, 166))

    im.save(out2)
    im.resize((W, H), Image.LANCZOS).save(out1)


if __name__ == "__main__":
    if len(sys.argv) != 4:
        sys.exit(__doc__)
    main(*sys.argv[1:])
