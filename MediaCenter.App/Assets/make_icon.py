"""Erzeugt Assets/app.ico und Assets/logo.png aus dem Yunamii-Logo (das Y, design/brand/yunamii-logo.png).

Aufruf im Ordner Assets:  python make_icon.py
"""
import os

from PIL import Image

HERE = os.path.dirname(os.path.abspath(__file__))
SOURCE = os.path.join(HERE, "..", "..", "..", "design", "brand", "yunamii-logo.png")
SIZES = (16, 24, 32, 48, 64, 128, 256)


def square(img: Image.Image, alpha_threshold: int) -> Image.Image:
    """Auf das Y zuschneiden (der weiche Schatten zählt nur ab `alpha_threshold` mit) und quadratisch mittig setzen."""
    box = img.getchannel("A").point(lambda v: 255 if v > alpha_threshold else 0).getbbox()
    img = img.crop(box)
    side = max(img.size)
    out = Image.new("RGBA", (side, side), (0, 0, 0, 0))
    out.paste(img, ((side - img.width) // 2, (side - img.height) // 2))
    return out


def main() -> None:
    logo = Image.open(SOURCE).convert("RGBA")
    # Navigation: mit Schatten. Symbol: knapper geschnitten, damit das Y auch bei 16 px die Fläche füllt.
    square(logo, 24).resize((512, 512), Image.LANCZOS).save(os.path.join(HERE, "logo.png"))
    icon = square(logo, 120)
    icon.resize((256, 256), Image.LANCZOS).save(os.path.join(HERE, "app.ico"), sizes=[(s, s) for s in SIZES])


if __name__ == "__main__":
    main()
