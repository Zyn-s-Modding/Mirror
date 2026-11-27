#include <algorithm>
#include <array>
#include <cerrno>
#include <cmath>
#include <cstdio>
#include <cstdlib>
#include <cstring>
#include <filesystem>
#include <fstream>
#include <limits>
#include <memory>
#include <stdexcept>
#include <string>
#include <string_view>
#include <vector>
#include <sys/stat.h>
#include <unistd.h>

#include "rada_decode.h"

namespace {
constexpr size_t BlockFrames = RadADecodeBlock_MaxOutputFrames;

std::vector<uint8_t> ReadInput(const char* path)
{
    std::ifstream input(path, std::ios::binary | std::ios::ate);
    if (!input)
        throw std::runtime_error(std::string("Could not open input file: ") + std::strerror(errno));
    const auto length = input.tellg();
    if (length < static_cast<std::streamoff>(sizeof(RadAFileHeader)))
        throw std::runtime_error("Could not read a complete RADA header");

    std::vector<uint8_t> bytes(static_cast<size_t>(length));
    input.seekg(0);
    if (!input.read(reinterpret_cast<char*>(bytes.data()), length))
        throw std::runtime_error("Could not read the RADA input");
    return bytes;
}

void WriteWaveHeader(FILE* output, uint16_t channels, uint32_t rate, uint32_t dataBytes)
{
    const bool extensible = channels > 2;
    const uint32_t formatBytes = extensible ? 40 : 16;
    const uint16_t frameBytes = channels * sizeof(int16_t);
    std::array<uint8_t, 68> header{};
    size_t offset = 0;
    const auto tag = [&](const char* value) {
        std::memcpy(header.data() + offset, value, 4);
        offset += 4;
    };
    const auto number = [&](uint32_t value, int width) {
        for (int byte = 0; byte < width; ++byte)
            header[offset++] = static_cast<uint8_t>(value >> (8 * byte));
    };

    tag("RIFF");
    number(20 + formatBytes + dataBytes, 4);
    tag("WAVE");
    tag("fmt ");
    number(formatBytes, 4);
    number(extensible ? 0xfffe : 1, 2);
    number(channels, 2);
    number(rate, 4);
    number(rate * frameBytes, 4);
    number(frameBytes, 2);
    number(16, 2);
    if (extensible) {
        number(22, 2);
        number(16, 2);
        number(0, 4); // The RADA container does not carry a speaker mask.
        constexpr uint8_t pcmSubtype[] = {1, 0, 0, 0, 0, 0, 0x10, 0, 0x80, 0, 0, 0xaa, 0, 0x38, 0x9b, 0x71};
        std::memcpy(header.data() + offset, pcmSubtype, sizeof(pcmSubtype));
        offset += sizeof(pcmSubtype);
    }
    tag("data");
    number(dataBytes, 4);
    if (std::fwrite(header.data(), 1, offset, output) != offset)
        throw std::runtime_error("Could not write the WAV header");
}

size_t GetBlockSize(const RadAContainer* decoder, const uint8_t* bytes, size_t available)
{
    // Probe the block header first. Checking past the current block would ask the
    // SDK to validate the next sync byte, which can be across a cooked chunk boundary.
    size_t probeBytes = std::min<size_t>(available, 9);
    while (true) {
        uint32_t needed = 0;
        const auto result = RadAExamineBlock(decoder, bytes, probeBytes, &needed);
        if (result == RadAExamineBlockResult::Valid)
            return needed <= probeBytes ? needed : 0;
        if (result != RadAExamineBlockResult::Incomplete || needed <= probeBytes || needed > available)
            return 0;
        probeBytes = needed;
    }
}

uint32_t ReadSeekDeltas(const std::vector<uint8_t>& input, size_t& offset)
{
    uint32_t count = 0;
    if (input.size() - offset < sizeof(count))
        throw std::runtime_error("Truncated streamed audio seek table");
    std::memcpy(&count, input.data() + offset, sizeof(count));
    offset += sizeof(count);
    if (count == 0 || count > (input.size() - offset) / sizeof(uint16_t))
        throw std::runtime_error("Invalid streamed audio seek table length");
    offset += count * sizeof(uint16_t);
    return count;
}

void SkipChunkSeekTable(const std::vector<uint8_t>& input, size_t& offset)
{
    if (input.size() - offset < 4 || std::memcmp(input.data() + offset, "SEEK", 4) != 0)
        return;
    offset += 4;
    if (offset == input.size())
        throw std::runtime_error("Truncated streamed audio seek table");

    const auto mode = input[offset++];
    if (mode == 0) {
        // Constant-rate tables store a uint16 frame interval and uint32 start frame.
        if (input.size() - offset < 6)
            throw std::runtime_error("Truncated streamed audio seek table");
        offset += 6;
        ReadSeekDeltas(input, offset);
    } else if (mode == 1) {
        // Variable-rate tables store offset deltas, a start frame, then frame deltas.
        const auto offsets = ReadSeekDeltas(input, offset);
        if (input.size() - offset < 4)
            throw std::runtime_error("Truncated streamed audio seek table");
        offset += 4;
        if (ReadSeekDeltas(input, offset) != offsets)
            throw std::runtime_error("Mismatched streamed audio seek table entries");
    } else {
        throw std::runtime_error("Unknown streamed audio seek table mode");
    }
}

void Decode(const std::vector<uint8_t>& input, FILE* output)
{
    const auto* header = RadAGetFileHeader(input.data(), input.size());
    if (!header || header->channels == 0 || header->frame_count == 0)
        throw std::runtime_error("Invalid or unsupported RADA header");

    const auto channels = header->channels;
    const auto rate = RadASampleRateFromEnum(header->sample_rate);
    const auto frameBytes = channels * sizeof(int16_t);
    const auto maxWaveData = std::numeric_limits<uint32_t>::max() - 60;
    if (rate == 0 || header->frame_count > maxWaveData / frameBytes)
        throw std::runtime_error("RADA audio does not fit in a PCM WAV file");

    size_t offset = RadAGetBytesToOpen(header);
    uint32_t decoderBytes = 0;
    if (offset >= input.size() || RadAGetMemoryNeededToOpen(input.data(), offset, &decoderBytes) != 0)
        throw std::runtime_error("Invalid or incomplete RADA stream header");

    const std::unique_ptr<RadAContainer, decltype(&std::free)> decoder(
        static_cast<RadAContainer*>(std::calloc(1, decoderBytes)), &std::free);
    if (!decoder || !RadAOpenDecoder(input.data(), offset, decoder.get(), decoderBytes))
        throw std::runtime_error("Could not open the RADA stream");

    WriteWaveHeader(output, channels, rate, static_cast<uint32_t>(header->frame_count * frameBytes));

    // The codec groups channels in pairs, including the final mono stream.
    std::vector<float> planar(BlockFrames * ((channels + 1) & ~1));
    std::vector<int16_t> interleaved(BlockFrames * channels);
    uint64_t framesLeft = header->frame_count;
    while (framesLeft > 0) {
        // Unreal's streamed SoundWave chunks add their own seek tables around RADA blocks.
        SkipChunkSeekTable(input, offset);
        if (offset == input.size() || input[offset] != RADA_SYNC_BYTE)
            throw std::runtime_error("Missing RADA block at byte " + std::to_string(offset));
        const auto blockSize = GetBlockSize(decoder.get(), input.data() + offset, input.size() - offset);
        if (blockSize == 0)
            throw std::runtime_error("Invalid RADA block at byte " + std::to_string(offset));

        size_t consumed = 0;
        const auto decoded = RadADecodeBlock(decoder.get(), input.data() + offset, blockSize,
                                             planar.data(), BlockFrames, &consumed);
        if (decoded < 0 || decoded > static_cast<int>(BlockFrames) || consumed != blockSize)
            throw std::runtime_error("Could not decode RADA block at byte " + std::to_string(offset));
        offset += consumed;

        const auto frames = static_cast<size_t>(std::min<uint64_t>(decoded, framesLeft));
        for (size_t frame = 0; frame < frames; ++frame) {
            for (size_t channel = 0; channel < channels; ++channel) {
                const auto sample = planar[channel * BlockFrames + frame];
                if (!std::isfinite(sample))
                    throw std::runtime_error("Invalid PCM sample in RADA stream");
                interleaved[frame * channels + channel] = static_cast<int16_t>(
                    std::clamp(sample * 32768.0f, -32768.0f, 32767.0f));
            }
        }
        // Both macOS target architectures use little-endian PCM.
        if (std::fwrite(interleaved.data(), frameBytes, frames, output) != frames)
            throw std::runtime_error("Could not write WAV samples");
        framesLeft -= frames;
    }
}

void Convert(const char* inputPath, const char* outputPath)
{
    if (std::filesystem::exists(outputPath) && std::filesystem::equivalent(inputPath, outputPath))
        throw std::runtime_error("The input and output paths must be different");

    const auto input = ReadInput(inputPath);
    auto temporary = (std::filesystem::path(outputPath).parent_path() / ".radadec.XXXXXX").string();
    const int descriptor = mkstemp(temporary.data());
    if (descriptor == -1)
        throw std::runtime_error("Could not create WAV output beside the requested path");

    // mkstemp creates the file owner-only, and the rename keeps that; give it a new file's usual mode.
    const mode_t mask = umask(0);
    umask(mask);
    if (fchmod(descriptor, 0666 & ~mask) != 0) {
        close(descriptor);
        std::remove(temporary.c_str());
        throw std::runtime_error("Could not set WAV output permissions");
    }

    try {
        const std::unique_ptr<FILE, decltype(&std::fclose)> output(fdopen(descriptor, "wb"), &std::fclose);
        if (!output) {
            close(descriptor);
            throw std::runtime_error("Could not open WAV output");
        }
        Decode(input, output.get());
        if (std::fflush(output.get()) != 0 || std::rename(temporary.c_str(), outputPath) != 0)
            throw std::runtime_error("Could not save WAV output");
    } catch (...) {
        std::remove(temporary.c_str());
        throw;
    }
}
}

int main(int argc, char** argv)
{
    if (argc == 2 && std::string_view(argv[1]) == "--help") {
        std::puts("Usage: radadec -i input.rada -o output.wav");
        return 0;
    }
    if (argc != 5 || std::string_view(argv[1]) != "-i" || std::string_view(argv[3]) != "-o") {
        std::fputs("Usage: radadec -i input.rada -o output.wav\n", stderr);
        return 2;
    }

    try {
        Convert(argv[2], argv[4]);
        return 0;
    } catch (const std::exception& error) {
        std::fprintf(stderr, "radadec: %s\n", error.what());
        return 1;
    }
}
