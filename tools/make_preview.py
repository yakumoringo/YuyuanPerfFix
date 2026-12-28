# -*- coding: utf-8 -*-
"""生成创意工坊封面 preview.png

以 assets/1.png（游戏内的像素标签贴图）为背景，全程最近邻放大 + 硬边文字，
保持游戏本体的像素质感，不做矢量渐变/发光。
"""
from PIL import Image, ImageDraw, ImageFont
import os

HERE = os.path.dirname(os.path.abspath(__file__))
ROOT = os.path.dirname(HERE)
SRC = os.path.join(ROOT, "assets", "1.png")

BW, BH = 640, 360          # 工作分辨率
SCALE = 2                  # 最后放大到 1280x720
W, H = BW * SCALE, BH * SCALE

# 取色自 1.png 自身调色板
RUST = (148, 71, 59)
SLATE = (62, 83, 88)
STONE = (120, 114, 108)
PLUM = (152, 107, 162)
CREAM = (176, 136, 96)
PAPER = (240, 226, 199)
BAD = (208, 92, 74)
GOOD = (126, 198, 118)

def _font_path(filename):
    windir = os.environ.get("WINDIR")
    if not windir:
        raise SystemExit("缺少字体依赖 Microsoft YaHei（微软雅黑）：未设置 WINDIR 环境变量。")
    path = os.path.join(windir, "Fonts", filename)
    if not os.path.isfile(path):
        raise SystemExit(
            "缺少字体依赖 Microsoft YaHei（微软雅黑）：找不到 %s。请安装该字体或设置正确的 WINDIR。"
            % path
        )
    return path


FT = _font_path("msyhbd.ttc")
FR = _font_path("msyh.ttc")

f_title = ImageFont.truetype(FT, 44)
f_sub = ImageFont.truetype(FR, 14)
f_num = ImageFont.truetype(FT, 78)
f_unit = ImageFont.truetype(FT, 26)
f_item = ImageFont.truetype(FR, 16)
f_tag = ImageFont.truetype(FR, 12)

# ---------- 背景：整张贴图 cover 铺满（保留贴图边缘的石墙质感） ----------
src = Image.open(SRC).convert("RGB")
sw, sh = src.size
ratio = max(BW / sw, BH / sh)
nw, nh = max(BW, int(sw * ratio + 0.5)), max(BH, int(sh * ratio + 0.5))
bg = src.resize((nw, nh), Image.NEAREST)
left = (nw - BW) // 2
top = (nh - BH) // 2
bg = bg.crop((left, top, left + BW, top + BH))

# 压暗
bg = Image.blend(bg, Image.new("RGB", (BW, BH), (0, 0, 0)), 0.60)

# 左侧更暗（文字区），硬边分块
shade = Image.new("L", (BW, BH), 0)
sd = ImageDraw.Draw(shade)
for i in range(0, BW, 8):
    a = int(160 * max(0.0, 1.0 - i / 420.0))
    sd.rectangle([i, 0, i + 7, BH], fill=a)
bg = Image.composite(Image.new("RGB", (BW, BH), (13, 11, 13)), bg, shade)

# 顶部与底部再各压一条，保证标题/清单可读；顶部那条盖掉贴图自带的手写体
img = bg
d = ImageDraw.Draw(img, "RGBA")
d.rectangle([0, 0, BW, 44], fill=(10, 9, 11, 245))
d.rectangle([0, 44, BW, 150], fill=(10, 9, 11, 165))
d.rectangle([0, 288, BW, BH], fill=(10, 9, 11, 185))

# ---------- 硬边文字 ----------
def hard_text(dst, xy, text, font, fill, shadow=(0, 2), shadow_alpha=200, thr=100):
    bbox = font.getbbox(text)
    w = bbox[2] - bbox[0] + 8
    h = bbox[3] - bbox[1] + 8
    if w <= 0 or h <= 0:
        return 0
    m = Image.new("L", (w, h), 0)
    ImageDraw.Draw(m).text((4 - bbox[0], 4 - bbox[1]), text, font=font, fill=255)
    m = m.point(lambda a: 255 if a > thr else 0)
    if shadow is not None:
        sm = Image.new("L", (w, h), 0)
        sm.paste(m, shadow)
        dst.paste((0, 0, 0), (int(xy[0]) - 4, int(xy[1]) - 4),
                  sm.point(lambda a: int(a * shadow_alpha / 255)))
    dst.paste(fill, (int(xy[0]) - 4, int(xy[1]) - 4), m)
    return w


def hline(dr, x0, y, x1, color, thick=2, dash=5, gap=4):
    x = x0
    while x < x1:
        dr.rectangle([x, y, min(x + dash, x1), y + thick - 1], fill=color)
        x += dash + gap


# ---------- 四角像素框 ----------
m, L = 12, 22
for (cx, cy, dx, dy) in [(m, m, 1, 1), (BW - m, m, -1, 1), (m, BH - m, 1, -1), (BW - m, BH - m, -1, -1)]:
    d.rectangle([min(cx, cx + dx * L), cy, max(cx, cx + dx * L), cy + 1], fill=PAPER)
    d.rectangle([cx, min(cy, cy + dy * L), cx + 1, max(cy, cy + dy * L)], fill=PAPER)

# ---------- 左上角游戏标签 ----------
tag_text = "PROBABLY STOLEN"
tw = int(d.textlength(tag_text, font=f_tag)) + 16
d.rectangle([34, 30, 34 + tw, 52], fill=(20, 17, 19, 220))
d.rectangle([34, 30, 34 + tw, 52], outline=(96, 90, 86))
hard_text(img, (42, 34), tag_text, f_tag, CREAM, shadow=None)
hard_text(img, (34 + tw + 10, 34), "0.46D", f_tag, STONE, shadow=None)

# ---------- 标题 ----------
tw_title = int(d.textlength("芋圆性能修复补丁", font=f_title))
hard_text(img, (34, 70), "芋圆性能修复补丁", f_title, PAPER, shadow=(3, 3))
hard_text(img, (37, 120), "YUYUAN'S PERFORMANCE FIX", f_sub, CREAM, shadow=(2, 2))

# ---------- fps 对比一行 ----------
y_num = 152
def unit(x, y, num, suffix, color):
    """数字 + 小号单位，返回结束 x"""
    wn = int(d.textlength(num, font=f_num))
    hard_text(img, (x, y), num, f_num, color, shadow=(4, 4))
    xs = x + wn + 4
    hard_text(img, (xs, y + f_num.size - f_unit.size - 4), suffix, f_unit, color, shadow=(2, 2))
    return xs + int(d.textlength(suffix, font=f_unit))

x_end_left = unit(34, y_num, "10", "fps", BAD)

# 像素阶梯箭头
ax = x_end_left + 18
ay = y_num + 34
for i in range(6):
    d.rectangle([ax + i * 5, ay + i * 5, ax + i * 5 + 4, ay + i * 5 + 4], fill=STONE)
for i in range(6):
    d.rectangle([ax + 25 - i * 5, ay + i * 5, ax + 25 - i * 5 + 4, ay + i * 5 + 4], fill=STONE)
ax_end = ax + 30

unit(ax_end + 18, y_num, "100+", "fps", GOOD)

# ---------- 分隔 ----------
hline(d, 34, 274, BW - 34, (86, 80, 76))

# ---------- 四项 2x2 ----------
items = [
    "Better Merchants　读档省 40–137 秒",
    "黑手套补给箱　跳过 147.9 秒",
    "赃物热度显示　刷新节流",
    "物品名显示　徽章扫描节流",
]
y0 = 288
for i, t in enumerate(items):
    col = i % 2
    row = i // 2
    x = 34 + col * 300
    y = y0 + row * 24
    d.rectangle([x, y + 5, x + 6, y + 11], fill=RUST)
    hard_text(img, (x + 16, y), t, f_item, PAPER, shadow=(1, 1))

# ---------- 右下角注 ----------
foot = "全部功能可单独开关"
fw = int(d.textlength(foot, font=f_tag))
hard_text(img, (BW - 34 - fw, 336), foot, f_tag, CREAM, shadow=(1, 1))

# ---------- CRT 细扫描线 ----------
scan = Image.new("RGBA", (BW, BH), (0, 0, 0, 0))
sd2 = ImageDraw.Draw(scan)
for y in range(0, BH, 3):
    sd2.rectangle([0, y, BW, y], fill=(0, 0, 0, 24))
img = Image.alpha_composite(img.convert("RGBA"), scan).convert("RGB")

out_img = img.resize((W, H), Image.NEAREST)

out = os.path.join(ROOT, "assets", "preview.png")
out_img.save(out, "PNG", optimize=True)
print(out, out_img.size, os.path.getsize(out), "bytes")
