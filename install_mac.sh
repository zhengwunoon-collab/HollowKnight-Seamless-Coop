#!/usr/bin/env bash
set -euo pipefail

usage() {
    printf 'Usage: %s [--build-only]\nSet HK_MANAGED_DIR for a non-default Steam library.\n' "$0"
}

build_only=false
case "${1:-}" in
    '') ;;
    --build-only) build_only=true ;;
    -h|--help) usage; exit 0 ;;
    *) usage >&2; exit 2 ;;
esac
if (( $# > 1 )); then usage >&2; exit 2; fi

if [[ $(uname -s) != Darwin ]]; then
    printf 'Run this script on macOS.\n' >&2
    exit 1
fi
if ! command -v dotnet >/dev/null; then
    printf 'Install an ARM64 .NET SDK (8.0.428 or newer).\n' >&2
    exit 1
fi

cd -- "$(dirname -- "${BASH_SOURCE[0]}")"
managed="${HK_MANAGED_DIR:-$HOME/Library/Application Support/Steam/steamapps/common/Hollow Knight/hollow_knight.app/Contents/Resources/Data/Managed}"
if [[ ! -f "$managed/Assembly-CSharp.dll" ]]; then
    printf 'Could not find Hollow Knight Managed assemblies in %s.\n' "$managed" >&2
    exit 1
fi
managed="$(cd -- "$managed" && pwd -P)"
if [[ ! -f "$managed/MMHOOK_TeamCherry.TK2D.dll" || ! -f "$managed/MonoMod.Core.dll" ]]; then
    printf '%s\n' 'Install the macOS Modding API for Hollow Knight 1.5.12620 before building.' \
        'https://github.com/hk-modding/api/releases/tag/1.5.12620-78' >&2
    exit 1
fi

if ! "$build_only" && pgrep -x 'Hollow Knight' >/dev/null 2>&1; then
    printf 'Quit Hollow Knight before installing the mod.\n' >&2
    exit 1
fi

dotnet build SeamlessCoop/SeamlessCoop.csproj -c Release "-p:References=$managed" -p:RestoreLockedMode=true
output="$PWD/SeamlessCoop/bin/Release/net472"
if "$build_only"; then
    printf 'Built %s\n' "$output/HKMP.dll"
    exit 0
fi

mods="$managed/Mods"
destination="$mods/SeamlessCoop"
mkdir -p -- "$mods"
if [[ -L "$destination" || ( -e "$destination" && ! -d "$destination" ) ]]; then
    printf 'Expected a regular directory at %s.\n' "$destination" >&2
    exit 1
fi

work="$(mktemp -d "$mods/.seamless-install.XXXXXXXX")"
cleanup() {
    if [[ -d "$work/previous" && ! -e "$destination" ]]; then
        mv -- "$work/previous" "$destination" || return
    fi
    rm -rf -- "$work"
}
trap cleanup EXIT
trap 'exit 130' INT
trap 'exit 143' TERM

mkdir -- "$work/new"
if [[ -d "$destination" ]]; then
    cp -Rp -- "$destination/." "$work/new/"
fi
for dll in HKMP.dll BouncyCastle.Cryptography.dll; do
    rm -f -- "$work/new/$dll"
    install -m 644 -- "$output/$dll" "$work/new/$dll"
done

if [[ -d "$destination" ]]; then
    mv -- "$destination" "$work/previous"
fi
mv -- "$work/new" "$destination"
printf 'Installed HKMP.dll and BouncyCastle.Cryptography.dll in %s\n' "$destination"
