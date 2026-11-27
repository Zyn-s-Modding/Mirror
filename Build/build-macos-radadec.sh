#!/bin/bash
set -euo pipefail

sdk_root="$1"
output="$2"
wrapper="$(dirname "$0")/RadAudio/radadec.cpp"

mkdir -p "$(dirname "$output")"
build_dir="$(mktemp -d "$(dirname "$output")/radadec.XXXXXX")"
trap 'rm -rf "$build_dir"' EXIT

common=(-mmacosx-version-min=14.0 -O2 -DNDEBUG -DRADA_WRAP=UERA -I"$sdk_root/Include")
if [[ -f "$sdk_root/Lib/librada_decode_osx.a" && -f "$sdk_root/Lib/libradaudio_decoder_osx.a" ]]; then
    xcrun clang++ -std=c++17 -arch arm64 -arch x86_64 "${common[@]}" "$wrapper" \
        "$sdk_root/Lib/librada_decode_osx.a" "$sdk_root/Lib/libradaudio_decoder_osx.a" -o "$build_dir/radadec"
else
    codec="$sdk_root/Src/RadAudio"
    sources=(
        "$sdk_root/Src/RadA/rada_decode.cpp"
        "$codec/radaudio_decoder.c"
        "$codec/radaudio_mdct.cpp"
        "$codec/radaudio_mdct_neon.cpp"
        "$codec/radaudio_mdct_sse2.cpp"
        "$codec/cpux86.cpp"
        "$codec/radaudio_decoder_sse2.c"
        "$codec/radaudio_decoder_sse4.c"
        "$codec/radaudio_decoder_neon.c"
    )
    if [[ ! -f "${sources[0]}" ]]; then
        echo "RAD Audio SDK is missing its decoder sources or its two macOS static libraries." >&2
        exit 1
    fi

    for arch in arm64 x86_64; do
        arch_sources=("${sources[@]}")
        arch_flags=()
        if [[ "$arch" == x86_64 ]]; then
            arch_flags=(-mssse3)
            arch_sources+=("$codec/radaudio_decoder_avx2.c" "$codec/radaudio_mdct_avx2.cpp")
        fi
        objects=()
        for source in "${arch_sources[@]}"; do
            object="$build_dir/${source##*/}.$arch.o"
            flags=()
            case "$source" in *.cpp) flags+=(-std=c++14 -fno-exceptions -fno-rtti) ;; esac
            # Match the SDK's per-file machine switches instead of relying on the compiler's default CPU.
            case "$arch:$source" in x86_64:*_sse4.*) flags+=(-msse4.1) ;; x86_64:*_avx2.*) flags+=(-mavx2) ;; esac
            xcrun clang -arch "$arch" ${arch_flags[@]+"${arch_flags[@]}"} ${flags[@]+"${flags[@]}"} \
                "${common[@]}" -I"$codec" -DUSING_EGT -D__RADINSTATICLIB__ -DRADAUDIO_WRAP=UERA \
                -ffp-contract=off -fno-strict-aliasing -fno-vectorize -fno-unroll-loops \
                -c "$source" -o "$object"
            objects+=("$object")
        done
        xcrun clang++ -std=c++17 -arch "$arch" "${common[@]}" "$wrapper" "${objects[@]}" -o "$build_dir/radadec-$arch"
    done
    lipo -create "$build_dir/radadec-arm64" "$build_dir/radadec-x86_64" -output "$build_dir/radadec"
fi

codesign --force --sign - "$build_dir/radadec"
mv -f "$build_dir/radadec" "$output"
