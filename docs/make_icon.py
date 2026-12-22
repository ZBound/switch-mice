"""Renders the MouseLens app icon: Assets/AppIcon.png (128) + Assets/AppIcon.ico (16–256).

    python docs/make_icon.py
"""
from pathlib import Path
from PIL import Image, ImageDraw, ImageFilter, ImageChops

S = 1024  # master canvas
ROOT = Path(__file__).resolve().parent.parent
OUT = ROOT / "src" / "MouseLens.App" / "Assets"


def lerp(a, b, t):
    return tuple(round(a[i] + (b[i] - a[i]) * t) for i in range(len(a)))


def gradient(size, top, bottom, diagonal=False):
    w, h = size
    g = Image.new("RGBA", size)
    px = g.load()
    for y in range(h):
        for x in range(w):
            t = ((x + y) / (w + h - 2)) if diagonal else y / (h - 1)
            px[x, y] = lerp(top, bottom, t)
    return g


def rounded_mask(size, box, radius):
    m = Image.new("L", size, 0)
    ImageDraw.Draw(m).rounded_rectangle(box, radius=radius, fill=255)
    return m


def render():
    small = 256  # build gradients small, then upscale (fast and smooth)
    img = Image.new("RGBA", (S, S), (0, 0, 0, 0))

    # ── Tile: dark squircle with a faint cool tint ─────────────────────────────
    pad = 56
    tile_box = (pad, pad, S - pad, S - pad)
    tile = gradient((small, small), (30, 41, 56, 255), (11, 13, 18, 255), diagonal=True).resize((S, S), Image.BICUBIC)
    img.paste(tile, (0, 0), rounded_mask((S, S), tile_box, 220))

    # Inner hairline for definition on dark taskbars.
    edge = Image.new("RGBA", (S, S), (0, 0, 0, 0))
    ImageDraw.Draw(edge).rounded_rectangle(tile_box, radius=220, outline=(255, 255, 255, 30), width=6)
    img.alpha_composite(edge)

    # ── Mouse body ────────────────────────────────────────────────────────────
    bw, bh = 400, 600
    bx0, by0 = (S - bw) // 2, (S - bh) // 2 + 20
    body_box = (bx0, by0, bx0 + bw, by0 + bh)
    body_mask = rounded_mask((S, S), body_box, bw // 2)

    # Glow behind the body.
    glow = Image.new("RGBA", (S, S), (56, 189, 248, 0))
    glow.putalpha(body_mask.filter(ImageFilter.GaussianBlur(70)).point(lambda v: v * 0.55))
    img.alpha_composite(glow)

    body = gradient((small, small), (186, 230, 253, 255), (14, 165, 233, 255)).resize((S, S), Image.BICUBIC)
    layer = Image.new("RGBA", (S, S), (0, 0, 0, 0))
    layer.paste(body, (0, 0), body_mask)
    img.alpha_composite(layer)

    # Button split + wheel, drawn on their own layer and clipped to the body outline.
    cx = S // 2
    split_y = by0 + 250
    dark = (11, 13, 18, 255)
    detail = Image.new("RGBA", (S, S), (0, 0, 0, 0))
    d = ImageDraw.Draw(detail)
    d.line([(cx, by0 - 10), (cx, split_y)], fill=dark, width=20)
    d.line([(bx0 - 10, split_y), (bx0 + bw + 10, split_y)], fill=dark, width=16)
    ww, wh = 64, 132
    wheel = (cx - ww // 2, by0 + 92, cx + ww // 2, by0 + 92 + wh)
    d.rounded_rectangle(wheel, radius=ww // 2, fill=dark)
    d.rounded_rectangle((wheel[0] + 18, wheel[1] + 20, wheel[2] - 18, wheel[1] + 66), radius=14,
                        fill=(125, 211, 252, 255))
    clipped = Image.new("RGBA", (S, S), (0, 0, 0, 0))
    clipped.paste(detail, (0, 0), ImageChops.multiply(detail.getchannel("A"), body_mask))
    img.alpha_composite(clipped)

    # Specular highlight on the left shoulder.
    hl = Image.new("L", (S, S), 0)
    ImageDraw.Draw(hl).ellipse((bx0 + 50, split_y + 50, bx0 + 150, by0 + bh - 120), fill=110)
    hl = ImageChops.multiply(hl.filter(ImageFilter.GaussianBlur(28)), body_mask)
    white = Image.new("RGBA", (S, S), (255, 255, 255, 0))
    white.putalpha(hl)
    img.alpha_composite(white)

    # ── Lens over the lower-right of the body ───────────────────────────────────
    lr = 150                       # outer radius
    lx, ly = bx0 + bw - 40, by0 + bh - 150
    lens = Image.new("RGBA", (S, S), (0, 0, 0, 0))
    ld = ImageDraw.Draw(lens)
    # Handle first, so the ring sits on top of it.
    import math
    a = math.radians(45)
    hx0, hy0 = lx + (lr - 10) * math.cos(a), ly + (lr - 10) * math.sin(a)
    hx1, hy1 = lx + (lr + 120) * math.cos(a), ly + (lr + 120) * math.sin(a)
    ld.line([(hx0, hy0), (hx1, hy1)], fill=(244, 244, 245, 255), width=58)
    ld.ellipse((hx1 - 29, hy1 - 29, hx1 + 29, hy1 + 29), fill=(244, 244, 245, 255))
    # Dark cut-out so the ring separates cleanly from the body behind it.
    ld.ellipse((lx - lr - 22, ly - lr - 22, lx + lr + 22, ly + lr + 22), fill=(0, 0, 0, 0))
    lens_cut = Image.new("L", (S, S), 0)
    ImageDraw.Draw(lens_cut).ellipse((lx - lr - 22, ly - lr - 22, lx + lr + 22, ly + lr + 22), fill=255)
    halo = Image.new("RGBA", (S, S), (11, 13, 18, 255))
    halo.putalpha(lens_cut)
    img.alpha_composite(halo)
    # Glass: tinted, slightly brighter than the tile.
    glass = Image.new("RGBA", (S, S), (56, 189, 248, 70))
    gm = Image.new("L", (S, S), 0)
    ImageDraw.Draw(gm).ellipse((lx - lr, ly - lr, lx + lr, ly + lr), fill=255)
    glass.putalpha(gm.point(lambda v: v * 70 // 255))
    img.alpha_composite(glass)
    ld.ellipse((lx - lr, ly - lr, lx + lr, ly + lr), outline=(244, 244, 245, 255), width=44)
    # Glint on the glass.
    ld.arc((lx - lr + 62, ly - lr + 62, lx + lr - 62, ly + lr - 62), start=200, end=255,
           fill=(255, 255, 255, 200), width=20)
    img.alpha_composite(lens)

    return img


def main():
    OUT.mkdir(parents=True, exist_ok=True)
    master = render()
    # In-app copy (title bar 22 px, About 56 px): 128 px covers 200% DPI and keeps the EXE small.
    master.resize((128, 128), Image.LANCZOS).save(OUT / "AppIcon.png", optimize=True)
    master.resize((512, 512), Image.LANCZOS).save(ROOT / "docs" / "icon.png")
    sizes = [16, 20, 24, 32, 48, 64, 256]
    master.resize((256, 256), Image.LANCZOS).save(OUT / "AppIcon.ico", sizes=[(s, s) for s in sizes])
    print("wrote", OUT / "AppIcon.png", OUT / "AppIcon.ico")


if __name__ == "__main__":
    main()
