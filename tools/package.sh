#!/usr/bin/env bash
# 在 macOS 上交叉发布 Windows x64 商业化部署包（deployment + 升级包 + 可视化管理端 EXE）。
# 用法：tools/package.sh [--skip-tests] [--force]
#   --skip-tests 跳过本地测试（macOS 缺 libgdiplus 时 ImagePrep 用例会失败，权威测试在 Windows 上跑）
#   --force      覆盖**同一版本号**已存在的产物（重打同版本修复包时用；跨版本仍会被拦下）
set -euo pipefail
cd "$(dirname "$0")/.."
ROOT="$(pwd)"; DEPLOY="$(cd ../.. && pwd)"
# Node 走 PATH 里的 node（可用 NODE_BIN 覆盖）；不写死某台机器的 nvm 路径。
NODE_BIN_DIR="$(dirname "$(command -v node 2>/dev/null || echo .)")"
export DOTNET_ROOT="$DEPLOY/Dependence/Share/dotnet" PATH="$DEPLOY/Dependence/Share/dotnet:$NODE_BIN_DIR:$PATH" DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1
VERSION="$(sed -n 's:.*<Version>\(.*\)</Version>.*:\1:p' Directory.Build.props | head -1)"
OUT="$DEPLOY/Publish/YGServer"; STAGE="$OUT/_stage"; LOGS="$OUT/_tmp-logs"
ZIP="$OUT/YGServer-$VERSION-win-x64.zip"; UPD="$OUT/YGServer-update-$VERSION-win-x64.zip"; EXE="$OUT/YGServer-$VERSION.exe"
SKIP_TESTS=0; FORCE=0
for a in "$@"; do
  case "$a" in
    --skip-tests) SKIP_TESTS=1 ;;
    --force) FORCE=1 ;;
    *) echo "未知参数：$a"; exit 2 ;;
  esac
done
if [ -e "$ZIP" ] || [ -e "$UPD" ] || [ -e "$EXE" ]; then
  if [ $FORCE -eq 0 ]; then echo "✘ $VERSION 发布产物已存在，版本冲突，请先升级版本号或确认后手动处理"; exit 2; fi
  echo "⚠ --force：覆盖同版本已有产物（${VERSION}）"
fi
rm -rf "$STAGE" "$LOGS"; mkdir -p "$STAGE" "$LOGS"

if [ $SKIP_TESTS -eq 0 ]; then echo "[1/7] 单元与集成测试"; dotnet test tests/YGServer.Tests --disable-build-servers >"$LOGS/test.log" 2>&1 || { tail -30 "$LOGS/test.log"; echo "✘ 测试失败，日志保留在 $LOGS"; exit 1; }; fi

echo "[2/7] 前端构建"; ( cd web && YG_WEB_OUT="$STAGE/web" npx vite build >"$LOGS/web.log" 2>&1 ) || { tail -20 "$LOGS/web.log"; exit 1; }
# **版本号只有一个来源**（Directory.Build.props）——此前从 web/package.json 取，
# 于是前端版本自 1.0.14 起就停在 1.0.13（页脚显示的 /version.json 一直是旧版本）。
printf '{"version":"%s","builtAt":"%s"}\n' "$VERSION" "$(date -u +%FT%TZ)" > "$STAGE/web/version.json"

echo "[3/7] 发布服务（win-x64，自包含，多文件）"
dotnet publish src/YGServer.Host -c Release -r win-x64 --self-contained true --disable-build-servers -t:Rebuild -p:PublishSingleFile=false -p:DebugType=none -p:DebugSymbols=false -o "$STAGE/app" >"$LOGS/host.log" 2>&1 || { tail -20 "$LOGS/host.log"; exit 1; }
rm -f "$STAGE/app/appsettings.Development.json"

echo "[4/7] 发布可视化管理端 YGServer.exe（原生 WinForms GUI + CLI 双模）"
dotnet publish src/YGServer.Launcher -f net10.0-windows -c Release -r win-x64 --self-contained true --disable-build-servers -t:Rebuild -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:DebugType=none -o "$LOGS/launcher" >"$LOGS/launcher.log" 2>&1 || { tail -20 "$LOGS/launcher.log"; exit 1; }
cp "$LOGS/launcher/YGServer.exe" "$STAGE/YGServer.exe"
cp "$LOGS/launcher/YGServer.exe" "$EXE"

echo "[5/7] 组装商业化部署包目录结构"
cp -R resources "$STAGE/resources"; mkdir -p "$STAGE/addons" "$STAGE/update" "$STAGE/config"
cat > "$STAGE/addons/README.txt" <<'R'
可选增强包目录：
- PDF 渲染：系统已装 Edge/Chrome 时直接可用；也可在 YGServer.exe「升级·备份·自检」页一键安装随包 Chromium Headless Shell。
- 中文 OCR：在 YGServer.exe 中一键安装 RapidOCR 扩展包（addons\ocr-rapidocr\）。
R
cat > "$STAGE/README.txt" <<'R'
YGServer 商业版部署说明
======================
1. 双击运行 YGServer.exe 打开可视化管理中心，点击顶部「▶ 一键启动服务」即可直接运行（免安装便携启动，也可在「服务与数据目录」页一键注册为开机自启 Windows 系统服务）。
2. 部署包与数据完全分离：可在 YGServer.exe 或网页管理端「系统 → 存储与数据目录」中自由选择或无损迁移数据文件夹（数据库、用户资料、日志与备份均保存在数据文件夹内，升级程序不会改动任何数据）。
3. YGServer.exe 内置完整管理控制台（模型池、Agent、规范库、技能库、性格库、组合库、账号、团队名册、运行监控与系统参数），同时兼容全部命令行运维指令（执行 YGServer.exe --help 查看）。
R

echo "[6/7] 生成完整性校验清单"
GEN() { dotnet run --no-launch-profile -f net10.0 -c Release --disable-build-servers --project src/YGServer.Launcher -- make-manifest "$@" >>"$LOGS/manifest.log" 2>&1; }
GEN "$STAGE/app" "$VERSION" "$STAGE/app/app.manifest.json" --abi 1 --schema 1
GEN "$STAGE/resources" "$VERSION" "$STAGE/resources/resources.manifest.json"

echo "[7/7] 打包发布产物"
python3 "$ROOT/tools/mkzip.py" "$ZIP" "$STAGE"
python3 "$ROOT/tools/mkzip.py" "$UPD" "$STAGE" app web resources
( cd "$OUT" && shasum -a 256 "$(basename "$ZIP")" "$(basename "$UPD")" "$(basename "$EXE")" > "YGServer-$VERSION.sha256" )
rm -rf "$STAGE" "$LOGS"
ls -lh "$OUT"/*"$VERSION"*; echo "✔ $VERSION 打包完成"
