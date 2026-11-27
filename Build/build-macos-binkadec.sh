#!/bin/bash
set -euo pipefail

sdk_root="$1"
output="$2"
wrapper="$(dirname "$0")/BinkAudio/binkadec.cpp"

mkdir -p "$(dirname "$output")"
build_dir="$(mktemp -d "$(dirname "$output")/binkadec.XXXXXX")"
trap 'rm -rf "$build_dir"' EXIT

common=(-mmacosx-version-min=14.0 -O2 -DNDEBUG -I"$sdk_root/Include")
if [[ -f "$sdk_root/Lib/libbinka_ue_decode_osx_static.a" ]]; then
    xcrun clang++ -std=c++17 -arch arm64 -arch x86_64 "${common[@]}" "$wrapper" \
        "$sdk_root/Lib/libbinka_ue_decode_osx_static.a" -o "$build_dir/binkadec"
else
    src="$sdk_root/Src"
    # The decoder half of the SDK's HowToBuild.txt; x86_cpu.c only builds anything on x86.
    sources=("$src/binkacd.cpp" "$src/binka_ue_decode.cpp" "$src/radfft.cpp" "$src/x86_cpu.c")
    if [[ ! -f "${sources[0]}" ]]; then
        echo "Bink Audio SDK is missing its decoder sources or its macOS static library." >&2
        exit 1
    fi

    for arch in arm64 x86_64; do
        # Mirrors BuildDecoderMac.command: SSE switches for the Intel slice only.
        arch_flags=()
        if [[ "$arch" == x86_64 ]]; then
            arch_flags=(-msse -msse2 -msse3 -mssse3)
        fi
        objects=()
        for source in "${sources[@]}"; do
            object="$build_dir/${source##*/}.$arch.o"
            flags=()
            case "$source" in *.cpp) flags+=(-std=c++14 -fno-exceptions -fno-rtti) ;; esac
            xcrun clang -arch "$arch" ${arch_flags[@]+"${arch_flags[@]}"} ${flags[@]+"${flags[@]}"} \
                "${common[@]}" -I"$src" -D__GCC__ -D__MACHO__ -D__RADINSTATICLIB__ -DWRAP_PUBLICS=UEBA \
                -ffp-contract=off -fno-strict-aliasing -fno-vectorize -fno-unroll-loops -fvisibility=hidden \
                -c "$source" -o "$object"
            objects+=("$object")
        done
        xcrun clang++ -std=c++17 -arch "$arch" "${common[@]}" "$wrapper" "${objects[@]}" -o "$build_dir/binkadec-$arch"
    done
    lipo -create "$build_dir/binkadec-arm64" "$build_dir/binkadec-x86_64" -output "$build_dir/binkadec"
fi

codesign --force --sign - "$build_dir/binkadec"
mv -f "$build_dir/binkadec" "$output"
