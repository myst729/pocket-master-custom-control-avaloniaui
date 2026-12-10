#!/usr/bin/env sh
# 编译 Pocket Master Custom Control 桌面应用。
#
# 用法：
#   sh _build.sh                  发布自包含单文件 exe（默认，目标机无需装 .NET）
#   sh _build.sh --framework-dependent  发布框架依赖单文件 exe（需目标机装 .NET 10，体积更小）
#   sh _build.sh --debug          仅调试构建，输出到 bin/Debug/net10.0/
#
# 产物目录：bin/Release/net10.0/win-x64/publish/

set -e

cd "$(dirname "$0")"

# SDK 由官方脚本装在 ~/.dotnet，不在系统默认 PATH
export PATH="$HOME/.dotnet:$PATH"

if ! command -v dotnet >/dev/null 2>&1; then
    echo "错误：找不到 dotnet，请确认 \$HOME/.dotnet 下已安装 SDK" >&2
    exit 1
fi

mode="${1:-release}"
out="bin/Release/net10.0/win-x64/publish"

case "$mode" in
    --debug)
        echo "==> 调试构建"
        dotnet build --nologo
        echo "完成：bin/Debug/net10.0/Pocket Master Custom Control.exe"
        exit 0
        ;;
    --framework-dependent)
        self=false
        ;;
    ""|release|--release|--self-contained)
        self=true
        ;;
    *)
        echo "用法：sh _build.sh [--framework-dependent|--debug]" >&2
        exit 1
        ;;
esac

# 发布形态的公共属性（PublishSingleFile / IncludeNativeLibrariesForSelfExtract /
# DebugType / 默认 SelfContained）统一在 Directory.Build.props 中定义，CI 共用同一份。
echo "==> 发布单文件 exe（self-contained=$self）"
dotnet publish -c Release -r win-x64 \
    --self-contained "$self" \
    --nologo

# 第三方 NuGet 包会把 pdb 带进产物目录，对最终用户无用
rm -f "$out"/*.pdb

echo "==> 产物："
ls -lh "$out"
