#!/bin/sh
# GitHub release bootstrap. Safe to pipe to sh, including on an interactive SSH terminal.
set -eu
install_veldisk() (
    umask 077
    version=0.22.0
    base=https://github.com/1atex/Space/releases/download/v$version
    [ "$(uname -s)" = Linux ] || { echo "A Linux Docker host is required." >&2; exit 1; }
    case "$(uname -m)" in
        amd64|x86_64) arch=amd64 ;;
        aarch64|arm64) arch=arm64 ;;
        *) echo "Use a 64-bit AMD or ARM host." >&2; exit 1 ;;
    esac
    for cmd in docker curl sha256sum awk mktemp; do
        command -v "$cmd" >/dev/null || { echo "Missing command: $cmd" >&2; exit 1; }
    done
    docker info >/dev/null
    docker compose version >/dev/null
    action=install
    case "${1:-}" in
        install|restore|update) action=$1; shift ;;
    esac
    dir=$(mktemp -d)
    trap 'rm -rf -- "$dir"' EXIT
    trap 'exit 1' HUP INT TERM
    fetch() {
        curl -q --proto '=https' --proto-redir '=https' -fsSL --retry 3 --connect-timeout 20 -o "$dir/$1" "$base/$1"
    }
    get_asset() {
        sum=$(awk -v file="$1" '$2 == file { print $1 }' "$dir/SHA256SUMS.txt")
        [ "${#sum}" = 64 ] || { echo "No unique checksum for $1" >&2; exit 1; }
        fetch "$1"
        (cd "$dir" && printf '%s  %s\n' "$sum" "$1" | sha256sum -c -)
    }
    cli=veldisk-linux-$arch
    images=Veldisk-images-linux-$arch.tar.gz
    bundle=Veldisk-server-$version.tar.gz
    echo "Veldisk $version · linux/$arch"
    fetch SHA256SUMS.txt
    get_asset "$cli"
    plan=no
    for option in "$@"; do
        case "$option" in --plan|--plan=true) plan=yes ;; esac
    done
    if [ "$plan" = no ]; then get_asset "$images"; fi
    get_asset "$bundle"
    chmod 700 "$dir/$cli"
    if [ "$plan" = no ]; then docker load -i "$dir/$images"; fi
    set -- "$action" "$@" --bundle "$dir/$bundle" --sha256 "$sum"
    case " $* " in
        *" --non-interactive "*|*" --domain "*|*" --domain="*|*' update '*) "$dir/$cli" "$@" </dev/null ;;
        *) "$dir/$cli" "$@" </dev/tty ;;
    esac
)
install_veldisk "$@"
