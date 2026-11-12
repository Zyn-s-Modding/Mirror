#!/bin/bash
set -euo pipefail
native_root="$1"
native_output="$2"
case "$3" in
    Arm64|arm64) architecture_flags=(-arch arm64) ;;
    X64|x86_64) architecture_flags=(-arch x86_64) ;;
    universal) architecture_flags=(-arch arm64 -arch x86_64) ;;
    *) echo "Unsupported macOS architecture: $3" >&2; exit 1 ;;
esac
if [[ ! -f "$native_root/ACL/external/acl/includes/acl/core/compressed_tracks.h" ]]; then
    echo "ACL sources are missing. Run git submodule update --init --recursive." >&2
    exit 1
fi
mkdir -p "$(dirname "$native_output")"
flags=(-O2)
if [[ "$4" == Debug ]]; then flags=(-O0 -g); fi
xcrun clang++ -std=c++14 -dynamiclib "${architecture_flags[@]}" -mmacosx-version-min=11.0 \
    "${flags[@]}" -Wno-missing-template-arg-list-after-template-kw -DWITH_ACL=1 \
    -I"$native_root/common" \
    -I"$native_root/ACL/external/acl/includes" \
    -I"$native_root/ACL/external/acl/external/rtm/includes" \
    "$native_root/ACL/ACL.cpp" "$native_root/Features.cpp" \
    -Wl,-install_name,@rpath/CUE4Parse-Natives.dylib -o "$native_output"
