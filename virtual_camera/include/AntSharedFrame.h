#pragma once

#include <cstdint>

// ABI v1. All integer values are little-endian. Pixel bytes immediately follow
// the header in the named memory mapping "Local\\AntMobileCamera.Frame.v1".
// The writer increments sequence to an odd number before writing and to an even
// number after completing the frame. Readers retry if sequence changes.
#pragma pack(push, 8)
struct AntSharedFrameHeaderV1 final {
    std::uint32_t magic;          // 'ANTF' = 0x46544E41
    std::uint16_t version;        // 1
    std::uint16_t headerSize;
    std::uint32_t sequence;
    std::uint32_t width;
    std::uint32_t height;
    std::uint32_t stride;
    std::uint32_t pixelFormat;    // 1 = BGR24
    std::uint64_t timestamp100ns;
    std::uint32_t dataLength;
    std::uint32_t status;         // 0 = live, 1 = waiting, 2 = disconnected
};
#pragma pack(pop)

static_assert(sizeof(AntSharedFrameHeaderV1) == 48, "Shared frame ABI must remain stable");

