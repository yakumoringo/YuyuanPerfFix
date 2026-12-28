# -*- coding: utf-8 -*-
"""Generate Steam-workshop-ready BBCode descriptions from the source markdown.

Steam Workshop descriptions do NOT accept HTML. They accept a subset of
BBCode ([h1] [b] [i] [u] [list] [*] [url] [code] [hr] ...). HTML tags are
shown as literal text, which is exactly why the raw markdown looked broken.

Output:
  创意工坊简介_中文_BBCode.txt
  创意工坊简介_English_BBCode.txt
  创意工坊简介_预览.html     (local preview only, NOT for Steam)
"""
import io
import os
import re

HERE = os.path.dirname(os.path.abspath(__file__))
ROOT = os.path.dirname(HERE)
SRC = os.path.join(ROOT, 'docs', 'workshop', '创意工坊简介.md')
OUT_DIR = os.path.join(ROOT, 'docs', 'workshop')
MANIFEST = os.path.join(ROOT, 'manifest.xml')

src = io.open(SRC, encoding='utf-8').read()

_m = re.search(r'<ModVersion>\s*([^<]+?)\s*</ModVersion>',
               io.open(MANIFEST, encoding='utf-8').read())
if not _m:
    raise SystemExit('manifest.xml 里找不到 ModVersion: %s' % MANIFEST)
VERSION = _m.group(1)


def block(header):
    m = re.search(header + r'.*?```\n(.*?)\n```', src, re.S)
    return m.group(1)


def is_url(s):
    return s.startswith('http://') or s.startswith('https://')


MD_LINK = re.compile(r'\[([^\]\n]+)\]\((https?://[^)\s]+)\)')


def inline_links(s):
    """[label](https://x) -> [url=https://x]label[/url]  (Markdown -> BBCode)"""
    s = MD_LINK.sub(lambda m: '[url=%s]%s[/url]' % (m.group(2), m.group(1)), s)
    return re.sub(r'\*\*([^*\n]+)\*\*', r'[b]\1[/b]', s)


def to_bbcode(text, code_lines=()):
    lines = text.split('\n')
    out = []
    i = 0
    n = len(lines)
    while i < n:
        raw = lines[i]
        s = raw.strip()
        i += 1

        if not s:
            if out and out[-1] != '':
                out.append('')
            continue

        # Section heading: "■ 具体功能"
        if s.startswith('■'):
            title = s.lstrip('■').strip()
            if out and out[-1] != '':
                out.append('')
            out.append('[h1]%s[/h1]' % title)
            continue

        # Numbered item: "1. Better Merchants（更好的商人）"
        m = re.match(r'^(\d+)\.\s+(.+)$', s)
        if m:
            if out and out[-1] != '':
                out.append('')
            out.append('[b]%s. %s[/b]' % (m.group(1), inline_links(m.group(2))))
            continue

        # A bare URL directly after a label line -> [url=u]label[/url]
        if is_url(s):
            if out and out[-1] and '[' not in out[-1]:
                label = out.pop()
                while out and out[-1] == '':
                    out.pop()
                out.append('[url=%s]%s[/url]' % (s, label))
            else:
                out.append('[url]%s[/url]' % s)
            continue

        # Lines that are paths / commands -> [code]
        if any(k in s for k in code_lines):
            out.append('[code]%s[/code]' % s)
            continue

        out.append(inline_links(s))

    while out and out[-1] == '':
        out.pop()
    return '\n'.join(out)


zh = block('## 二、中文简介')
en = block('## 三、English Description')

zh_bb = to_bbcode(zh, code_lines=('%USERPROFILE%',))
en_bb = to_bbcode(en, code_lines=('%USERPROFILE%',))

zh_bb = '[h1]芋圆性能修复补丁 v%s[/h1]\n\n' % VERSION + zh_bb
en_bb = "[h1]Yuyuan's Performance Fix v%s[/h1]\n\n" % VERSION + en_bb

for name, body in (('创意工坊简介_中文_BBCode.txt', zh_bb),
                   ('创意工坊简介_English_BBCode.txt', en_bb)):
    p = os.path.join(OUT_DIR, name)
    io.open(p, 'w', encoding='utf-8', newline='\r\n').write(body)
    print('%-42s %5d chars  %3d lines' % (name, len(body), body.count('\n') + 1))


# ---------- local HTML preview (never uploaded) ----------
def bb_to_html(t):
    h = t
    h = re.sub(r'\[h1\](.*?)\[/h1\]', r'<h2>\1</h2>', h, flags=re.S)
    h = re.sub(r'\[b\](.*?)\[/b\]', r'<b>\1</b>', h, flags=re.S)
    h = re.sub(r'\[i\](.*?)\[/i\]', r'<i>\1</i>', h, flags=re.S)
    h = re.sub(r'\[url=([^\]]+)\](.*?)\[/url\]',
               r'<a href="\1">\2</a>', h, flags=re.S)
    h = re.sub(r'\[url\](.*?)\[/url\]', r'<a href="\1">\1</a>', h, flags=re.S)
    h = re.sub(r'\[code\](.*?)\[/code\]', r'<code>\1</code>', h, flags=re.S)
    paras = [p for p in h.split('\n\n')]
    return '\n'.join('<p>%s</p>' % p.replace('\n', '<br>') for p in paras if p.strip())


css = ('body{background:#1b2838;color:#c6d4df;font:14px/1.7 "Segoe UI",'
       '"Microsoft YaHei",sans-serif;max-width:820px;margin:24px auto;padding:0 18px}'
       'h1{color:#fff;font-size:20px;margin:0 0 4px}'
       'h2{color:#66c0f4;font-size:16px;margin:22px 0 6px;'
       'border-bottom:1px solid #2a475e;padding-bottom:4px}'
       'a{color:#66c0f4}code{background:#16202d;padding:2px 6px;'
       'border-radius:3px;font-size:13px;color:#a4d007}'
       'b{color:#fff}i{color:#8f98a0}')

html = ('<!doctype html><html lang="zh"><meta charset="utf-8">'
        '<title>芋圆性能修复补丁 · 简介预览</title><style>%s</style>'
        '<body>%s<hr><p style="color:#626e79">英文版：</p>%s</body></html>'
        % (css, bb_to_html(zh_bb), bb_to_html(en_bb)))
p = os.path.join(OUT_DIR, '创意工坊简介_预览.html')
io.open(p, 'w', encoding='utf-8').write(html)
print('%-42s %5d chars' % ('创意工坊简介_预览.html', len(html)))
