
import math, os
from PIL import Image, ImageDraw

S = 1024
ORANGE_TOP = (224, 138, 107)
ORANGE_BOT = (201, 101, 67)
WHITE = (255, 255, 255)

img = Image.new("RGBA", (S, S), (0, 0, 0, 0))
d = ImageDraw.Draw(img)

r = int(S * 0.22)
mask = Image.new("L", (S, S), 0)
ImageDraw.Draw(mask).rounded_rectangle([0, 0, S - 1, S - 1], radius=r, fill=255)
grad = Image.new("RGB", (1, S))
for y in range(S):
    t = y / (S - 1)
    grad.putpixel((0, y), tuple(int(ORANGE_TOP[i] + (ORANGE_BOT[i] - ORANGE_TOP[i]) * t) for i in range(3)))
img.paste(grad.resize((S, S)), (0, 0), mask)

cx, cy = S * 0.5, S * 0.5

# 细胞：环 + 核
ring_r = S * 0.205
ring_w = int(S * 0.070)
d.ellipse([cx-ring_r, cy-ring_r, cx+ring_r, cy+ring_r], outline=WHITE, width=ring_w)
nuc = S * 0.085
d.ellipse([cx-nuc, cy-nuc, cx+nuc, cy+nuc], fill=WHITE)

# 自动化循环箭头：绕细胞一圈的弧（留缺口），箭头接在弧端
arc_r = S * 0.315
arc_w = int(S * 0.058)
d.arc([cx-arc_r, cy-arc_r, cx+arc_r, cy+arc_r], start=300, end=210, fill=WHITE, width=arc_w)

# 箭头：接在 210° 端，沿切线方向
ang = math.radians(210)
tipx, tipy = cx + arc_r*math.cos(ang), cy + arc_r*math.sin(ang)
# 切线方向（逆时针画弧，端点切向为 ang+90°）
tang = ang + math.pi/2
head = S * 0.085
p_tip   = (tipx + head*1.5*math.cos(tang), tipy + head*1.5*math.sin(tang))
p_left  = (tipx + head*math.cos(tang+2.1),   tipy + head*math.sin(tang+2.1))
p_right = (tipx + head*math.cos(tang-2.1),   tipy + head*math.sin(tang-2.1))
d.polygon([p_tip, p_left, p_right], fill=WHITE)

outdir = r"E:\dsh文件\CTS-Studio\CtsStudio\Assets"
os.makedirs(outdir, exist_ok=True)
png = os.path.join(outdir, "app-icon.png")
img.resize((1024,1024), Image.LANCZOS).save(png)
img.save(os.path.join(outdir, "app.ico"), sizes=[(256,256),(128,128),(64,64),(48,48),(32,32),(16,16)])
print("ok")
