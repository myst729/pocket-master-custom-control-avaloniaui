#!/usr/bin/env sh
# 本地开发启动：dotnet run（调试构建，热改源码后重新运行即可）。
#
# 用法：
#   sh _dev.sh                      启动应用（默认）
#   sh _dev.sh --no-restore         跳过 NuGet 还原，加快启动
#
# 说明：SDK 由官方脚本装在 ~/.dotnet，不在系统默认 PATH；
#       这里和 _build.sh 一样先把 ~/.dotnet 加进 PATH，避免
#       “No .NET SDKs were found” 的报错。

set -e

cd "$(dirname "$0")"

export PATH="$HOME/.dotnet:$PATH"

if ! command -v dotnet >/dev/null 2>&1; then
    echo "错误：找不到 dotnet，请确认 \$HOME/.dotnet 下已安装 SDK" >&2
    exit 1
fi

case "${1:-}" in
    ""|--no-restore)
        echo "==> dotnet run $1"
        dotnet run "$@" --nologo
        ;;
    *)
        echo "用法：sh _dev.sh [--no-restore]" >&2
        exit 1
        ;;
esac
