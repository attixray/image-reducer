#pragma once

#include <atomic>
#include <cstdint>
#include <filesystem>
#include <iosfwd>
#include <optional>
#include <span>
#include <stdexcept>
#include <string>
#include <vector>

namespace ir {
using Byte = std::uint8_t;
using Bytes = std::vector<Byte>;
using ByteView = std::span<const Byte>;
using Path = std::filesystem::path;

struct Canceled : std::runtime_error { Canceled() : std::runtime_error("Canceled") {} };
struct Stop {
    const std::atomic_bool& flag;
    unsigned codecThreads = 1;
    void check() const { if (flag.load(std::memory_order_relaxed)) throw Canceled(); }
};
struct Dimensions {
    unsigned width = 0;
    unsigned height = 0;
    friend bool operator==(Dimensions, Dimensions) = default;
};
struct PixelDensity { std::uint32_t x, y; };
struct Metadata {
    Bytes exif, xmp, iptc, icc;
    std::optional<PixelDensity> pixelsPerMetre;
    std::vector<std::string> warnings;
    bool vendor = false, maker = false, thumbnail = false, gps = false;
    bool uncertain = false, secondary = false, independentSecondary = false, motion = false, reconstructable = false;
    bool hasDescriptive() const {
        return !exif.empty() || !xmp.empty() || !iptc.empty() || pixelsPerMetre.has_value() || vendor || uncertain || motion || secondary;
    }
};
struct Info {
    std::string format;
    Dimensions size;
    unsigned orientation = 1, bits = 8, colorChannels = 3;
    bool animated = false, alpha = false, cmyk = false, invertedInk = false, hdr = false, floating = false, headerLimited = false;
    bool pngIndexed = false, sourceOnly = false, containerThumbnail = false;
    std::size_t jpegDqtPadding = 0;
    bool isHeif() const { return format == "heif" || format == "avif"; }
    Metadata metadata;
    bool pngLosslessOnly() const { return format == "png" && (pngIndexed || alpha || bits == 16); }
    Dimensions display() const {
        return orientation >= 5 && orientation <= 8 ? Dimensions{size.height, size.width} : size;
    }
};
struct Image {
    Dimensions size;
    unsigned bits = 8, channels = 4;
    // Straight-alpha RGBA unless the source requires a CMYK transform. Samples span 0–65535.
    std::vector<std::uint16_t> samples;
    Bytes icc;
    bool srgbPixels = false;
    bool transparent() const;
};
struct Encoding {
    int jpegQuality = 90, webpQuality = 90, jxlQuality = 90, effort = 7;
    bool progressive = false, optimize = true, subsample = false;
};

inline constexpr std::size_t headerByteLimit = 1024 * 1024;
inline constexpr std::uint64_t pixelLimit = 160'000'000;
inline constexpr std::uint64_t fileLimit = 768ull * 1024 * 1024;
inline std::size_t pixelCount(Dimensions size) {
    auto count = std::uint64_t(size.width) * size.height;
    if (!count || count > pixelLimit) throw std::runtime_error("Image exceeds the worker pixel budget");
    return static_cast<std::size_t>(count);
}
inline void require(bool ok, const char* reason) { if (!ok) throw std::runtime_error(reason); }

Info inspect(ByteView data, std::uint64_t totalBytes = 0);
Info inspectPng(ByteView data, std::uint64_t totalBytes);
bool isHeif(ByteView header);
Info inspectHeif(ByteView data);
Info inspectHeifFile(std::ifstream& stream, ByteView head, std::uint64_t size, const Stop& stop);
Image decodeHeif(ByteView data, Info& info, const Stop& stop);
Image decode(ByteView data, const Info& info, const Stop& stop);
Image decodePng(ByteView data, const Info& info, const Stop& stop);
Bytes encode(const Image& image, const std::string& format, const Encoding& settings,
             bool pixelLossless, const Metadata& metadata, const Stop& stop);
Bytes reversibleJxl(ByteView source, int effort, bool grayscale, const Stop& stop);
Bytes stripJpegMarkers(ByteView source, const Stop& stop);
Bytes reconstructJpeg(ByteView source, const Stop& stop, std::size_t expectedBytes = 0);
Bytes previewPng(const Image& image, const Stop& stop);
float jxlDistance(int quality);

Metadata readMetadata(ByteView data, const std::string& format, std::uint64_t totalBytes = 0,
                      std::size_t* loneDqtPadding = nullptr);
void inspectMetadata(Metadata& metadata);
unsigned exifOrientation(ByteView exif);
bool preserveExifDensity(Bytes& exif, PixelDensity density, bool swapAxes);
bool adjustMetadata(Metadata& metadata, Dimensions size, bool preserveThumbnail, ByteView thumbnail);

Dimensions limitedDimensions(Dimensions source, unsigned width, unsigned height, double megapixels);
Image orient(Image source, unsigned orientation, const Stop& stop);
Image resize(const Image& source, Dimensions target, const std::string& filter, const Stop& stop);
Image toSrgb(Image source, const Stop& stop);
Image cmykToSrgb(Image source, bool inverted, const Stop& stop);
void verifyIcc(ByteView profile, unsigned channels);
Bytes srgbProfile();
}
