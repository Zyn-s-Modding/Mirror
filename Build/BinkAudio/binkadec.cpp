#include <algorithm>
#include <array>
#include <cerrno>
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

#include "binka_ue_decode.h"
#include "binka_ue_file_header.h"

namespace {
// Each Bink Audio stream carries at most two channels; wider sounds are several streams per block.
constexpr uint32_t MaxStreamChannels = 2;
constexpr uint32_t MaxChannels = 16;
constexpr size_t StreamOutputBytes = BinkAudioDecodeOutputMaxSize();
constexpr size_t StreamOutputFrames = StreamOutputBytes / (MaxStreamChannels * sizeof(int16_t));

struct FreeAligned {
    void operator()(void* memory) const { std::free(memory); }
};

// Holds the file with zeroed slack after it, since the decoder can read a little past the end
// of a block, and further on corrupt data. Size is the file's own length.
struct Input {
    std::vector<uint8_t> bytes;
    size_t size = 0;
    const uint8_t* data() const { return bytes.data(); }
};

Input ReadInput(const char* path)
{
    std::ifstream file(path, std::ios::binary | std::ios::ate);
    if (!file)
        throw std::runtime_error(std::string("Could not open input file: ") + std::strerror(errno));
    const auto length = file.tellg();
    if (length < static_cast<std::streamoff>(sizeof(BinkAudioFileHeader)))
        throw std::runtime_error("Could not read a complete BINKA header");

    Input input;
    input.size = static_cast<size_t>(length);
    input.bytes.resize(input.size + BINK_UE_DECODER_EXTRA_INPUT_SPACE);
    file.seekg(0);
    if (!file.read(reinterpret_cast<char*>(input.bytes.data()), length))
        throw std::runtime_error("Could not read the BINKA input");
    return input;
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
        number(0, 4); // The BINKA container does not carry a speaker mask.
        constexpr uint8_t pcmSubtype[] = {1, 0, 0, 0, 0, 0, 0x10, 0, 0x80, 0, 0, 0xaa, 0, 0x38, 0x9b, 0x71};
        std::memcpy(header.data() + offset, pcmSubtype, sizeof(pcmSubtype));
        offset += sizeof(pcmSubtype);
    }
    tag("data");
    number(dataBytes, 4);
    if (std::fwrite(header.data(), 1, offset, output) != offset)
        throw std::runtime_error("Could not write the WAV header");
}

uint32_t ReadSeekDeltas(const Input& input, size_t& offset)
{
    uint32_t count = 0;
    if (input.size - offset < sizeof(count))
        throw std::runtime_error("Truncated streamed audio seek table");
    std::memcpy(&count, input.data() + offset, sizeof(count));
    offset += sizeof(count);
    if (count == 0 || count > (input.size - offset) / sizeof(uint16_t))
        throw std::runtime_error("Invalid streamed audio seek table length");
    offset += count * sizeof(uint16_t);
    return count;
}

// Same layout radadec skips: Unreal writes it at the start of each streamed SoundWave chunk.
void SkipChunkSeekTable(const Input& input, size_t& offset)
{
    if (input.size - offset < 4 || std::memcmp(input.data() + offset, "SEEK", 4) != 0)
        return;
    offset += 4;
    if (offset == input.size)
        throw std::runtime_error("Truncated streamed audio seek table");

    const auto mode = input.bytes[offset++];
    if (mode == 0) {
        // Constant-rate tables store a uint16 frame interval and uint32 start frame.
        if (input.size - offset < 6)
            throw std::runtime_error("Truncated streamed audio seek table");
        offset += 6;
        ReadSeekDeltas(input, offset);
    } else if (mode == 1) {
        // Variable-rate tables store offset deltas, a start frame, then frame deltas.
        const auto offsets = ReadSeekDeltas(input, offset);
        if (input.size - offset < 4)
            throw std::runtime_error("Truncated streamed audio seek table");
        offset += 4;
        if (ReadSeekDeltas(input, offset) != offsets)
            throw std::runtime_error("Mismatched streamed audio seek table entries");
    } else {
        throw std::runtime_error("Unknown streamed audio seek table mode");
    }
}

void Decode(const Input& input, FILE* output)
{
    BinkAudioFileHeader header{};
    std::memcpy(&header, input.data(), sizeof(header));
    if (std::memcmp(&header.tag, "ABEU", 4) != 0 || header.version != 1)
        throw std::runtime_error("Invalid or unsupported BINKA header");
    if (header.channels == 0 || header.channels > MaxChannels || header.rate == 0 || header.sample_count == 0
        || header.max_comp_space_needed == 0)
        throw std::runtime_error("Invalid or unsupported BINKA header");

    const uint32_t channels = header.channels;
    const uint32_t frameBytes = channels * sizeof(int16_t);
    const auto maxWaveData = std::numeric_limits<uint32_t>::max() - 60;
    if (header.sample_count > maxWaveData / frameBytes)
        throw std::runtime_error("BINKA audio does not fit in a PCM WAV file");

    // The header's own seek table follows it; streamed chunks carry theirs inline.
    size_t offset = sizeof(header) + size_t(header.seek_table_entry_count) * sizeof(uint16_t);
    if (offset > input.size)
        throw std::runtime_error("Truncated BINKA seek table");

    auto* binka = UnrealBinkAudioDecodeInterface();
    const uint32_t streams = (channels + 1) / MaxStreamChannels;
    std::vector<std::unique_ptr<void, FreeAligned>> decoders;
    std::vector<uint32_t> streamChannels;
    for (uint32_t stream = 0; stream < streams; ++stream) {
        const uint32_t streamChans = std::min(MaxStreamChannels, channels - stream * MaxStreamChannels);
        const uint32_t bytes = binka->MemoryFn(header.rate, streamChans);
        void* memory = nullptr;
        if (bytes == 0 || posix_memalign(&memory, 64, (bytes + 63) & ~size_t(63)) != 0)
            throw std::runtime_error("Could not allocate the BINKA decoder");
        decoders.emplace_back(memory);
        // Unreal always cooks Bink Audio 2 and opens it interleaved, whatever the header's flags say.
        if (binka->OpenFn(memory, header.rate, streamChans, true, true) == 0)
            throw std::runtime_error("Could not open the BINKA stream");
        streamChannels.push_back(streamChans);
    }

    WriteWaveHeader(output, static_cast<uint16_t>(channels), header.rate, header.sample_count * frameBytes);

    std::vector<int16_t> streamOutput(StreamOutputFrames * MaxStreamChannels);
    std::vector<int16_t> interleaved(StreamOutputFrames * channels);
    uint64_t framesLeft = header.sample_count;
    while (framesLeft > 0) {
        SkipChunkSeekTable(input, offset);
        uint32_t blockSize = 0;
        if (offset == input.size
            || !BinkAudioBlockSize(header.max_comp_space_needed, input.data() + offset,
                                   static_cast<uint32_t>(std::min<size_t>(input.size - offset, std::numeric_limits<uint32_t>::max())), &blockSize)
            || blockSize > input.size - offset)
            throw std::runtime_error("Missing or invalid BINKA block at byte " + std::to_string(offset));

        // Only this block is validated: the bytes after it may be the next chunk's seek table.
        if (BinkAudioValidateBlock(header.max_comp_space_needed, input.data() + offset, blockSize) != BINK_AUDIO_BLOCK_VALID)
            throw std::runtime_error("Invalid BINKA block at byte " + std::to_string(offset));

        const uint8_t* blockStart = nullptr;
        const uint8_t* blockEnd = nullptr;
        uint32_t trimTo = ~0U;
        BinkAudioCrackBlock(input.data() + offset, &blockStart, &blockEnd, &trimTo);

        // ASSUMPTION: streams sit back to back inside a block, each holding channels 2n and 2n+1,
        // which is how Unreal's FBinkAudioInfo is understood to read them. Only mono and stereo
        // have been checked against real data.
        size_t blockFrames = 0;
        for (uint32_t stream = 0; stream < streams; ++stream) {
            const auto decodedBytes = binka->DecodeFn(decoders[stream].get(), reinterpret_cast<uint8_t*>(streamOutput.data()),
                                                      static_cast<uint32_t>(StreamOutputBytes), &blockStart, blockEnd);
            const auto streamFrameBytes = streamChannels[stream] * sizeof(int16_t);
            if (decodedBytes == 0 || decodedBytes % streamFrameBytes != 0 || blockStart > blockEnd)
                throw std::runtime_error("Could not decode BINKA block at byte " + std::to_string(offset));
            const size_t frames = decodedBytes / streamFrameBytes;
            if (stream == 0)
                blockFrames = frames;
            else if (frames != blockFrames)
                throw std::runtime_error("BINKA streams disagree on block length at byte " + std::to_string(offset));

            for (size_t frame = 0; frame < frames; ++frame)
                for (uint32_t channel = 0; channel < streamChannels[stream]; ++channel)
                    interleaved[frame * channels + stream * MaxStreamChannels + channel]
                        = streamOutput[frame * streamChannels[stream] + channel];
        }
        offset = static_cast<size_t>(blockEnd - input.data());

        // A trimmed block says how many of its frames are real; the header caps the whole sound.
        size_t frames = std::min<size_t>(blockFrames, trimTo);
        frames = static_cast<size_t>(std::min<uint64_t>(frames, framesLeft));
        // Both macOS target architectures use little-endian PCM.
        if (frames > 0 && std::fwrite(interleaved.data(), frameBytes, frames, output) != frames)
            throw std::runtime_error("Could not write WAV samples");
        framesLeft -= frames;
    }
}

void Convert(const char* inputPath, const char* outputPath)
{
    if (std::filesystem::exists(outputPath) && std::filesystem::equivalent(inputPath, outputPath))
        throw std::runtime_error("The input and output paths must be different");

    const auto input = ReadInput(inputPath);
    auto temporary = (std::filesystem::path(outputPath).parent_path() / ".binkadec.XXXXXX").string();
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
        std::puts("Usage: binkadec -i input.binka -o output.wav");
        return 0;
    }
    if (argc != 5 || std::string_view(argv[1]) != "-i" || std::string_view(argv[3]) != "-o") {
        std::fputs("Usage: binkadec -i input.binka -o output.wav\n", stderr);
        return 2;
    }

    try {
        Convert(argv[2], argv[4]);
        return 0;
    } catch (const std::exception& error) {
        std::fprintf(stderr, "binkadec: %s\n", error.what());
        return 1;
    }
}
