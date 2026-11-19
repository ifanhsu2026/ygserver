#!/usr/bin/env python3
# mkzip.py —— 打 zip（UTF-8 文件名正确）。
#
# 为什么不用系统 zip：macOS 自带的 Info-ZIP 3.0 在写非 ASCII 路径时**不设置 UTF-8 标志位**
# （general purpose bit 11 / 0x800），Windows 端用 Expand-Archive / .NET ZipFile 解出来
# 会按本地代码页把名字解成乱码。规范（F-06 / F-07 / D-02）里写死的中文模板路径
# （assets/templates/单页投资摘要固定格式/…）必须原样落盘，所以这里改用 Python 的 zipfile：
# 遇到非 ASCII 名字自动置上 0x800 标志，Windows 解出来就是对的。
#
# 用法：python3 tools/mkzip.py <输出 zip> <根目录> [顶层子目录...]
#        不给子目录 = 把根目录下所有内容打进去（顶层名作为包内路径前缀）。
import os, sys, zipfile

EXCLUDE_NAMES = {'.DS_Store'}
EXCLUDE_PREFIX = '._'          # macOS AppleDouble 伴生文件


def main(argv):
    if len(argv) < 3:
        print(__doc__)
        return 2
    out, root = argv[1], os.path.abspath(argv[2])
    tops = argv[3:]

    if os.path.exists(out):
        os.remove(out)

    with zipfile.ZipFile(out, 'w', zipfile.ZIP_DEFLATED, compresslevel=6) as z:
        def add_dir(d, arc):
            # 先写目录条目（保留空目录），再写文件
            if arc:
                zi = zipfile.ZipInfo(arc.rstrip('/') + '/')
                zi.external_attr = (0o755 << 16) | 0x10
                zi.create_system = 3
                z.writestr(zi, b'')
            for name in sorted(os.listdir(d)):
                p = os.path.join(d, name)
                if name in EXCLUDE_NAMES or name.startswith(EXCLUDE_PREFIX):
                    continue
                a = name if not arc else arc + '/' + name
                if os.path.isdir(p):
                    add_dir(p, a)
                else:
                    z.write(p, a)

        if tops:
            for t in tops:
                p = os.path.join(root, t)
                if not os.path.isdir(p):
                    print('跳过不存在的目录：' + t, file=sys.stderr)
                    continue
                add_dir(p, t)
        else:
            add_dir(root, '')

    size = os.path.getsize(out)
    with zipfile.ZipFile(out) as z:
        n = len(z.namelist())
        bad = [x for x in z.namelist() if not x.isascii() and not (z.getinfo(x).flag_bits & 0x800)]
    print('已生成 %s（%d 项，%.1f MB）' % (out, n, size / 1048576))
    if bad:
        print('✘ 有 %d 个非 ASCII 条目未设 UTF-8 标志' % len(bad), file=sys.stderr)
        return 1
    return 0


if __name__ == '__main__':
    sys.exit(main(sys.argv))
