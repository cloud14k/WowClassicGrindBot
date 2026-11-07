"""Measure one visible ForeverBarProbe bar from a saved screenshot; no game access."""
import argparse
from PIL import Image

parser = argparse.ArgumentParser(description=__doc__)
parser.add_argument('image', help='Screenshot file')
parser.add_argument('--rect', type=int, nargs=4, required=True, metavar=('X', 'Y', 'WIDTH', 'HEIGHT'),
                    help='Full interior of one bar in physical screenshot pixels')
parser.add_argument('--bar', required=True, choices=('health', 'power', 'target'))
args = parser.parse_args()
x, y, width, height = args.rect
image = Image.open(args.image).convert('RGB')
if width < 2 or height < 1 or x < 0 or y < 0 or x + width > image.width or y + height > image.height:
    parser.error('rectangle must be inside the image and at least 2 pixels wide')

def matches(rgb):
    r, g, b = rgb
    if args.bar == 'health':
        return g > 120 and g > r * 1.5 and g > b * 1.4
    if args.bar == 'power':
        return b > 130 and b > r * 1.5 and b > g * 1.3
    return r > 130 and r > g * 1.7 and r > b * 1.7

columns = []
background = []
for px in range(x, x + width):
    matches_count = sum(matches(image.getpixel((px, py))) for py in range(y, y + height))
    columns.append(matches_count * 2 >= height)
    # The probe's unfilled bar is a neutral dark gray, distinct from the
    # near-black panel. Refuse occluded or incorrectly selected rectangles.
    def is_background(rgb):
        r, g, b = rgb
        return 20 <= r <= 55 and max(rgb) - min(rgb) <= 5
    background_count = sum(is_background(image.getpixel((px, py))) for py in range(y, y + height))
    background.append(background_count * 2 >= height)
filled = sum(columns)
transitions = sum(a != b for a, b in zip(columns, columns[1:]))
invalid = sum(not color and not bg for color, bg in zip(columns, background))
if transitions > 1 or (filled and not columns[0]) or invalid > max(2, width // 100):
    raise SystemExit('Unreliable bar: check rectangle, visibility, color, and occlusion')
print(f'{args.bar}: {filled}/{width} pixels, estimated {filled * 100 / width:.1f}%')
print('Check unit identity and freshness; screenshot measurements are estimates.')
