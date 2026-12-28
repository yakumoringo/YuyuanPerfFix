# -*- coding: utf-8 -*-
# 用途：生成创意工坊上传用 VDF —— 载荷 + 对应语言的 BBCode 简介（description 字段）。
# 输入：本文件内的常量 + docs/workshop/创意工坊简介_{中文,English}_BBCode.txt。
# 输出：tools/upload_{zh,en}.vdf；显式传入 --stage-dir 时再向该目录写一份副本。
# 用法：python tools/make_upload_vdf.py [--stage-dir <目录>] [--check] [--no-desc]
#
# 为什么现在写 description（0.1.7 起改）：作者要求「把 BBCode 打包进对应语言的 vdf」。
# 要点（上一版栽过的地方，别再踩）：
#   1. description 里必须是**真实换行**，不能写 \n 这两个字符 —— 上次正文写 \n，
#      Steam 原样显示成反斜杠加 n，就是「简介换行炸了」的根因。
#   2. 文本字段禁止 ASCII 双引号与反斜杠，不靠反斜杠转义；路径用 /，引号改弯引号。
#      源文一旦含这两个字符，生成器直接报位置并停止；本文件末尾的 parse 回读仍会逐字比对。
#   3. BBCode 标记（[h1] [b] [list] [code] [url=...] 等）原样写入，不做任何转换。
#   4. 想退回「纯载荷、简介手写」：加 --no-desc，生成的文件不带 description，
#      上传时该字段不被覆盖。
#
# Steam 编辑页（手改简介用）：
#   https://steamcommunity.com/sharedfiles/edititem/767689/
#   （或：条目页 → 编辑标题与描述）

import argparse
import io
import os
from pathlib import Path
from xml.etree import ElementTree

HERE = os.path.dirname(os.path.abspath(__file__))
ROOT = os.path.dirname(HERE)
DESC_DIR = os.path.join(ROOT, 'docs', 'workshop')
DESC_ZH = os.path.join(DESC_DIR, '创意工坊简介_中文_BBCode.txt')
DESC_EN = os.path.join(DESC_DIR, '创意工坊简介_English_BBCode.txt')

PUBLISHED_ID = '3844738571'
APPID = '4348910'
MOD_ID = 'yuyuan.yuyuan_perf'
ASSEMBLY = 'YuyuanPerfFix.dll'
PAYLOAD = os.path.join(ROOT, 'artifacts', 'current')
PREVIEW = os.path.join(ROOT, 'assets', 'preview.png')

TITLE_ZH = '芋圆性能修复补丁'
TITLE_EN = "Yuyuan's Performance Fix"
CHANGENOTE_ZH = '0.13.50：全部诊断探针迁出到本地自用模组「芋圆自用探针」（local.yuyuan_selfprobe），本模组不再含探针、探针开关或探针日志；性能优化与其余开关不变。'
CHANGENOTE_EN = '0.13.50: Moved all diagnostic probes out to the separate local-only Yuyuan Self Probe mod (local.yuyuan_selfprobe). This mod no longer contains probes, probe switches or probe logs; performance fixes are unchanged.'


def _where(value, needle):
    pos = value.index(needle)
    before = value[:pos]
    return before.count('\n') + 1, len(before.rsplit('\n', 1)[-1]) + 1


def validate_text(name, value, multiline=False):
    """遵守总体规则：文本不允许 ASCII 双引号、反斜杠或 CR；单行字段不允许换行。"""
    if not isinstance(value, str) or not value.strip():
        raise SystemExit('%s 不能为空。' % name)
    if '\r' in value:
        line, col = _where(value, '\r')
        raise SystemExit('%s 含 CR（第 %d 行第 %d 列）；请统一成 LF 后重试。' % (name, line, col))
    if not multiline and '\n' in value:
        line, col = _where(value, '\n')
        raise SystemExit('%s 必须是单行文本（第 %d 行后出现换行）。' % (name, line))
    if '"' in value:
        line, col = _where(value, '"')
        raise SystemExit('%s 含 ASCII 双引号（第 %d 行第 %d 列）；请改源文为弯引号，不要转义。' % (name, line, col))
    if '\\' in value:
        line, col = _where(value, '\\')
        raise SystemExit('%s 含反斜杠（第 %d 行第 %d 列）；路径请用 /，不要转义。' % (name, line, col))


def validate_path(name, value, kind):
    value = value.replace('\\', '/')
    validate_text(name, value, multiline=False)
    if not os.path.isabs(value):
        raise SystemExit('%s 不是绝对路径: %s' % (name, value))
    check = os.path.isdir if kind == 'dir' else os.path.isfile
    if not check(value):
        raise SystemExit('%s 不存在或类型不符: %s' % (name, value))
    return value


def verify_payload():
    """校验本次要上传的载荷、封面与清单版本，返回清单版本号。"""
    content = Path(PAYLOAD)
    if not content.is_dir() or {p.name for p in content.iterdir()} != {'manifest.xml', ASSEMBLY}:
        raise SystemExit('载荷目录只能包含 manifest.xml 和 ' + ASSEMBLY)
    for item in (content / 'manifest.xml', content / ASSEMBLY):
        if item.is_symlink() or not item.is_file() or item.stat().st_size == 0:
            raise SystemExit('载荷文件缺失、为空或是符号链接：' + str(item))
    if content.joinpath('manifest.xml').read_bytes() != Path(ROOT, 'manifest.xml').read_bytes():
        raise SystemExit('载荷 manifest.xml 与模组根清单不一致')
    manifest = ElementTree.parse(content / 'manifest.xml')
    if manifest.findtext('ID') != MOD_ID or manifest.findtext('Assemblies/Assembly') != ASSEMBLY:
        raise SystemExit('清单不是 ' + MOD_ID + ' / ' + ASSEMBLY)
    version = manifest.findtext('ModVersion')
    if not version:
        raise SystemExit('清单缺少版本号')
    preview = Path(PREVIEW)
    if preview.is_symlink() or not preview.is_file() or not preview.read_bytes().startswith(b'\x89PNG\r\n\x1a\n'):
        raise SystemExit('缺少有效的 PNG 封面：' + PREVIEW)
    return version


def load_desc(path):
    """读 BBCode 源文：统一成 LF、去掉首尾空白行，正文一字不改。"""
    if not os.path.isfile(path):
        raise SystemExit('缺少简介源文: %s' % path)
    txt = io.open(path, encoding='utf-8').read().replace('\r\n', '\n').replace('\r', '\n')
    txt = txt.strip('\n')
    validate_text('description', txt, multiline=True)
    return txt


def build(title, changenote, content, preview, published_id, desc):
    if not str(published_id).isdigit() or int(published_id) <= 0:
        raise SystemExit('publishedfileid 必须是正整数: %r' % (published_id,))
    validate_text('title', title)
    validate_text('changenote', changenote)
    content = validate_path('contentfolder', content, 'dir')
    preview = validate_path('previewfile', preview, 'file')
    if desc:
        validate_text('description', desc, multiline=True)
    txt = ('"workshopitem"\n'
           '{\n'
           '\t"appid"\t\t\t"%s"\n'
           '\t"publishedfileid"\t\t"%s"\n'
           '\t"contentfolder"\t\t"%s"\n'
           '\t"previewfile"\t\t"%s"\n'
           '\t"title"\t\t\t"%s"\n'
           '\t"changenote"\t\t"%s"\n') % (APPID, published_id, content, preview,
                                          title, changenote)
    if desc:
        # 值从引号开始后紧跟正文，正文里的换行原样保留；续行不加缩进，否则会变成正文的一部分。
        txt += '\t"description"\t\t"%s"\n' % desc
    txt += '}\n'
    return txt


def parse(txt):
    """最小 KeyValues 解析器：只为回读自检，支持 \" \\ \\n \\t 转义与多行字符串。"""
    i = 0
    n = len(txt)

    def skip_ws():
        nonlocal i
        while i < n:
            c = txt[i]
            if c in ' \t\r\n':
                i += 1
            elif txt.startswith('//', i):
                while i < n and txt[i] != '\n':
                    i += 1
            else:
                return

    def read_string():
        nonlocal i
        skip_ws()
        if i >= n or txt[i] != '"':
            raise ValueError('expected quoted token at %d' % i)
        i += 1
        out = []
        while i < n:
            c = txt[i]
            if c == '\\':
                nxt = txt[i + 1:i + 2]
                out.append({'n': '\n', 't': '\t', '\\': '\\', '"': '"'}.get(nxt, '\\' + nxt))
                i += 2
            elif c == '"':
                i += 1
                return ''.join(out)
            else:
                out.append(c)
                i += 1
        raise ValueError('unterminated string')

    def read_block():
        nonlocal i
        d = {}
        skip_ws()
        if i >= n or txt[i] != '{':
            raise ValueError('expected { at %d' % i)
        i += 1
        while True:
            skip_ws()
            if i >= n:
                raise ValueError('unexpected eof in block')
            if txt[i] == '}':
                i += 1
                return d
            key = read_string()
            skip_ws()
            d[key] = read_block() if txt[i] == '{' else read_string()

    key = read_string()
    return key, read_block()


def write(path, title, changenote, content, preview, desc, published_id=PUBLISHED_ID, check_only=False):
    txt = build(title, changenote, content, preview, published_id, desc)
    raw = txt.encode('utf-8')
    assert not raw.startswith(b'\xef\xbb\xbf') and b'\r' not in raw
    assert '\\' not in txt, '生成结果不应含有反斜杠'

    key, node = parse(txt)
    assert key == 'workshopitem', 'root key must be workshopitem'
    expected = {'appid', 'publishedfileid', 'contentfolder', 'previewfile',
                'title', 'changenote'}
    if desc:
        expected.add('description')
        got = node.get('description')
        assert got == desc, 'description 回读与源文不一致（转义或多行写入有问题）'
        assert '\\n' not in txt, 'description 里出现了字面 \\n'
    else:
        assert 'description' not in node, 'no-desc 模式下不该有 description'
    assert set(node) == expected, '字段集合不符合预期: %s' % sorted(node)

    if check_only:
        try:
            target = io.open(path, 'rb')
            actual = target.read()
            target.close()
        except OSError as exc:
            raise SystemExit('无法读取 %s：%s' % (path, exc))
        if actual != raw:
            raise SystemExit('%s 与当前源文、版本或生成规则不一致，请重新生成。' % path)
        print('%-34s CHECK OK | %d bytes | 字段 %d | description %s' % (
            os.path.basename(path), len(raw), len(node),
            ('%d 字符 / %d 行' % (len(desc), desc.count('\n') + 1)) if desc else '不含（纯载荷）'))
        return

    io.open(path, 'w', encoding='utf-8', newline='\n').write(txt)
    roundtrip = io.open(path, 'rb').read()
    assert roundtrip == raw, '写入后字节不一致: %s' % path
    print('%-34s %6d bytes | 字段 %d | description %s' % (
        os.path.basename(path), len(raw), len(node),
        ('%d 字符 / %d 行' % (len(desc), desc.count('\n') + 1)) if desc else '不含（纯载荷）'))


def parse_args(argv=None):
    parser = argparse.ArgumentParser(description='从仓库根目录的素材生成工坊上传用 VDF。')
    parser.add_argument('--no-desc', action='store_true', help='不写入 description（纯载荷模式）')
    parser.add_argument('--check', action='store_true', help='只读校验现有 VDF，不生成、不修改文件')
    parser.add_argument('--stage-dir', metavar='DIR', help='额外把生成的 VDF 副本写到该目录；--check 时只校验该目录')
    parser.add_argument('--local-only', action='store_true', help='兼容旧参数；默认只写 tools/')
    return parser.parse_args(argv)


def main(argv=None):
    args = parse_args(argv)
    if args.local_only and args.stage_dir is not None:
        raise SystemExit('--local-only 不能与 --stage-dir 同时使用')
    if args.stage_dir is not None and not args.stage_dir.strip():
        raise SystemExit('--stage-dir 不能为空')
    with_desc = not args.no_desc
    check_only = args.check
    version = verify_payload()
    for label, note in (('changenote_zh', CHANGENOTE_ZH), ('changenote_en', CHANGENOTE_EN)):
        if not (note.startswith(version + '：') or note.startswith(version + ':')):
            raise SystemExit('%s 与清单版本 %s 不一致' % (label, version))
    desc_zh = load_desc(DESC_ZH) if with_desc else ''
    desc_en = load_desc(DESC_EN) if with_desc else ''
    if with_desc:
        for label, desc in (('description_zh', desc_zh), ('description_en', desc_en)):
            if ('v' + version) not in desc.split('\n', 1)[0]:
                raise SystemExit('%s 的 [h1] 标题与清单版本 v%s 不一致' % (label, version))

    # 先校验并构造两份 VDF，全部通过后才进入写盘循环；任一源文不合法时不留下半套 VDF。
    build(TITLE_ZH, CHANGENOTE_ZH, PAYLOAD, PREVIEW, PUBLISHED_ID, desc_zh)
    build(TITLE_EN, CHANGENOTE_EN, PAYLOAD, PREVIEW, PUBLISHED_ID, desc_en)

    bases = [Path(HERE)]
    if args.stage_dir is not None:
        bases.append(Path(args.stage_dir).expanduser().resolve())
    if not check_only:
        for base in bases[1:]:
            try:
                base.mkdir(parents=True, exist_ok=True)
            except OSError as exc:
                raise SystemExit('无法创建 --stage-dir %s：%s' % (base, exc))
    for base in bases:
        if not base.is_dir():
            raise SystemExit('VDF 目录不存在或不是目录: %s' % base)
        write(os.path.join(str(base), 'upload_zh.vdf'), TITLE_ZH, CHANGENOTE_ZH, PAYLOAD, PREVIEW, desc_zh,
              check_only=check_only)
        write(os.path.join(str(base), 'upload_en.vdf'), TITLE_EN, CHANGENOTE_EN, PAYLOAD, PREVIEW, desc_en,
              check_only=check_only)
        print('  -> payload dir:', PAYLOAD)
    if check_only:
        print('Read-only check: no VDF was rewritten.')
    print('description:', '写入（BBCode，真实换行）' if with_desc else '未写入（--no-desc）')


if __name__ == '__main__':
    main()
