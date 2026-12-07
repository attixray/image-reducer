#include "image.hpp"
#include <algorithm>
#include <array>
#include <cstring>
#include <lcms2.h>
#include <memory>
#include <optional>
#include <png.h>
#include <string_view>
#include <zlib.h>

namespace ir {
namespace {
constexpr std::size_t metadataLimit = 16 * 1024 * 1024;

std::uint32_t be32(ByteView bytes, std::size_t i) {
    return (std::uint32_t(bytes[i]) << 24) | (std::uint32_t(bytes[i+1]) << 16) |
        (std::uint32_t(bytes[i+2]) << 8) | bytes[i+3];
}

std::optional<Bytes> inflateMetadata(ByteView compressed) {
    if (compressed.empty() || compressed.size() > metadataLimit) return {};
    z_stream stream{};
    if (inflateInit(&stream) != Z_OK) return {};
    struct End { z_stream& stream; ~End() { inflateEnd(&stream); } } end{stream};
    stream.next_in = const_cast<Byte*>(compressed.data());
    stream.avail_in = static_cast<uInt>(compressed.size());
    Bytes result;
    std::array<Byte,8192> block{};
    while (true) {
        stream.next_out = block.data();
        stream.avail_out = static_cast<uInt>(block.size());
        const auto status = inflate(&stream,Z_NO_FLUSH);
        const auto produced = block.size() - stream.avail_out;
        if (result.size() + produced > metadataLimit) return {};
        result.insert(result.end(),block.begin(),block.begin()+produced);
        if (status == Z_STREAM_END) return stream.avail_in == 0 ? std::optional(std::move(result)) : std::nullopt;
        if (status != Z_OK) return {};
    }
}

void readPngText(ByteView data, Metadata& metadata) {
    constexpr std::string_view xmpKey = "XML:com.adobe.xmp";
    if (data.size() <= xmpKey.size() || std::memcmp(data.data(),xmpKey.data(),xmpKey.size()) != 0 || data[xmpKey.size()] != 0) {
        metadata.uncertain = true;
        return;
    }
    auto content = data.subspan(xmpKey.size()+1);
    if (content.size() < 4 || content[0] > 1 || content[1] != 0 || !metadata.xmp.empty()) {
        metadata.uncertain = true;
        return;
    }
    const bool compressed = content[0] == 1;
    content = content.subspan(2);
    for (int field = 0; field < 2; ++field) {
        auto end = std::find(content.begin(),content.end(),0);
        if (end == content.end()) { metadata.uncertain = true; return; }
        content = content.subspan(static_cast<std::size_t>(end-content.begin())+1);
    }
    if (compressed) {
        auto decoded = inflateMetadata(content);
        if (decoded && !decoded->empty()) metadata.xmp = std::move(*decoded);
        else metadata.uncertain = true;
    } else if (content.empty() || content.size() > metadataLimit) metadata.uncertain = true;
    else metadata.xmp.assign(content.begin(),content.end());
}

Bytes pngColorProfile(unsigned channels, const std::optional<double>& gamma, const std::array<double,8>& chroma) {
    using Profile = std::unique_ptr<void,decltype(&cmsCloseProfile)>;
    using Curve = std::unique_ptr<cmsToneCurve,decltype(&cmsFreeToneCurve)>;
    Profile fallback(cmsCreate_sRGBProfile(),cmsCloseProfile);
    require(bool(fallback),"Cannot establish the PNG color profile");
    Curve power(gamma ? cmsBuildGamma(nullptr,1 / *gamma) : nullptr,cmsFreeToneCurve);
    auto* curve = gamma ? power.get() : static_cast<cmsToneCurve*>(cmsReadTag(fallback.get(),cmsSigRedTRCTag));
    require(curve != nullptr,"Invalid PNG gamma");
    cmsCIExyY white{chroma[0],chroma[1],1};
    cmsCIExyYTRIPLE primaries{{chroma[2],chroma[3],1},{chroma[4],chroma[5],1},{chroma[6],chroma[7],1}};
    cmsToneCurve* curves[]{curve,curve,curve};
    Profile profile(channels == 1 ? cmsCreateGrayProfile(&white,curve) : cmsCreateRGBProfile(&white,&primaries,curves),cmsCloseProfile);
    require(bool(profile),"Invalid PNG chromaticities");
    cmsUInt32Number size = 0;
    require(cmsSaveProfileToMem(profile.get(),nullptr,&size) && size <= metadataLimit,"Cannot size PNG color profile");
    Bytes result(size);
    require(cmsSaveProfileToMem(profile.get(),result.data(),&size),"Cannot store PNG color profile");
    return result;
}

struct PngReader {
    ByteView remaining;
    const Stop& stop;
    png_structp png = png_create_read_struct(PNG_LIBPNG_VER_STRING,nullptr,nullptr,nullptr);
    png_infop header = png ? png_create_info_struct(png) : nullptr;
    Bytes rows;
    unsigned depth = 0, channels = 0;
    ~PngReader() { png_destroy_read_struct(&png,&header,nullptr); }
};

void PNGCBAPI readPngBytes(png_structp png, png_bytep dest, std::size_t count) {
    auto& reader = *static_cast<PngReader*>(png_get_io_ptr(png));
    if (reader.stop.flag.load(std::memory_order_relaxed) || count > reader.remaining.size())
        png_error(png,"PNG was canceled or truncated");
    std::memcpy(dest,reader.remaining.data(),count);
    reader.remaining = reader.remaining.subspan(count);
}

void PNGCBAPI ignorePngWarning(png_structp, png_const_charp) {}

#ifdef _MSC_VER
#pragma warning(push)
#pragma warning(disable: 4611)
#endif
bool readPngRows(PngReader& reader, Dimensions size) {
    const auto png = reader.png;
    // Keep resources in the caller's object, outside libpng's jump target.
    if (setjmp(png_jmpbuf(png))) return false;
    png_set_error_fn(png,nullptr,nullptr,ignorePngWarning);
    png_set_read_fn(png,&reader,readPngBytes);
    png_set_user_limits(png,static_cast<png_uint_32>(pixelLimit),static_cast<png_uint_32>(pixelLimit));
    png_set_chunk_malloc_max(png,metadataLimit);
    png_set_crc_action(png,PNG_CRC_ERROR_QUIT,PNG_CRC_ERROR_QUIT);
    png_read_info(png,reader.header);
    if (png_get_image_width(png,reader.header) != size.width || png_get_image_height(png,reader.header) != size.height) return false;
    png_set_expand(png);
    const int passes = png_set_interlace_handling(png);
    png_read_update_info(png,reader.header);
    reader.depth = png_get_bit_depth(png,reader.header);
    reader.channels = png_get_channels(png,reader.header);
    const auto rowBytes = png_get_rowbytes(png,reader.header);
    if ((reader.depth != 8 && reader.depth != 16) || reader.channels < 1 || reader.channels > 4 ||
        rowBytes != std::size_t(size.width)*reader.channels*(reader.depth/8)) return false;
    reader.rows.resize(rowBytes * size.height);
    for (int pass = 0; pass < passes; ++pass)
        for (std::size_t y = 0; y < size.height; ++y) {
            if (reader.stop.flag.load(std::memory_order_relaxed)) return false;
            png_read_row(png,reader.rows.data()+y*rowBytes,nullptr);
        }
    png_read_end(png,nullptr);
    return true;
}
#ifdef _MSC_VER
#pragma warning(pop)
#endif
}

Info inspectPng(ByteView data, std::uint64_t totalBytes) {
    const auto total = std::max<std::uint64_t>(totalBytes,data.size());
    require(data.size() >= 33 && be32(data,8) == 13 && std::memcmp(data.data()+12,"IHDR",4) == 0,"Invalid PNG IHDR");
    Info info;
    info.format = "png";
    info.headerLimited = total > data.size();
    info.size = {be32(data,16),be32(data,20)};
    pixelCount(info.size);
    const auto colorType = data[25];
    const auto bitDepth = data[24];
    info.pngIndexed = colorType == PNG_COLOR_TYPE_PALETTE;
    info.alpha = (colorType & PNG_COLOR_MASK_ALPHA) != 0;
    info.colorChannels = colorType == PNG_COLOR_TYPE_GRAY || colorType == PNG_COLOR_TYPE_GRAY_ALPHA ? 1u : 3u;
    info.bits = info.pngIndexed ? 8u : bitDepth;
    const bool lowDepth = bitDepth == 1 || bitDepth == 2 || bitDepth == 4;
    require((colorType == 0 || colorType == 2 || colorType == 3 || colorType == 4 || colorType == 6) &&
        (bitDepth == 8 || (bitDepth == 16 && !info.pngIndexed) || (lowDepth && (colorType == 0 || info.pngIndexed))) &&
        data[26] == 0 && data[27] == 0 && data[28] <= 1,"Unsupported PNG IHDR values");
    auto& metadata = info.metadata;
    bool imageData = false, ended = false, srgb = false, haveChroma = false, haveIcc = false, haveDensity = false, unsupportedColor = false;
    std::optional<double> gamma;
    std::array<double,8> chroma{0.3127,0.3290,0.6400,0.3300,0.3000,0.6000,0.1500,0.0600};
    for (std::size_t offset = 8; offset + 8 <= data.size();) {
        const auto length = be32(data,offset);
        const std::string_view type(reinterpret_cast<const char*>(data.data()+offset+4),4);
        const auto next = offset + 12ull + length;
        require(next <= total,"Truncated PNG chunk");
        if (type == "IDAT") {
            imageData = true;
            if (info.headerLimited) break;
        } else {
            require(next <= data.size(),"PNG header exceeds the inspection budget");
            const auto payload = data.subspan(offset+8,length);
            if (type != "fdAT")
                require(crc32(0,data.data()+offset+4,length+4) == be32(data,offset+8+length),"Invalid PNG chunk checksum");
            if (type == "IEND") {
                require(payload.empty(),"Invalid PNG IEND");
                ended = true;
                if (next != total) metadata.secondary = metadata.independentSecondary = true;
                break;
            }
            if (type == "acTL" || type == "fcTL" || type == "fdAT") info.animated = true;
            else if (type == "tRNS") info.alpha = true;
            else if (type == "iCCP") {
                const auto end = std::find(payload.begin(),payload.end(),0);
                const auto nameLength = static_cast<std::size_t>(end-payload.begin());
                if (haveIcc || nameLength == 0 || nameLength > 79 || payload.size() <= nameLength+2 || payload[nameLength+1] != 0)
                    unsupportedColor = true;
                else if (auto profile = inflateMetadata(payload.subspan(nameLength+2)); profile && !profile->empty())
                    metadata.icc = std::move(*profile);
                else unsupportedColor = true;
                haveIcc = true;
            } else if (type == "sRGB") srgb = true;
            else if (type == "gAMA") {
                require(payload.size() == 4 && be32(payload,0) != 0,"Malformed PNG gamma");
                gamma = static_cast<double>(be32(payload,0))/100000;
            } else if (type == "cHRM") {
                require(payload.size() == 32,"Malformed PNG chromaticities");
                for (std::size_t i = 0; i < chroma.size(); ++i) chroma[i] = static_cast<double>(be32(payload,i*4))/100000;
                haveChroma = true;
            } else if (type == "cICP") {
                constexpr std::array<Byte,4> cicpSrgb{1,13,0,1};
                if (std::ranges::equal(payload,cicpSrgb)) srgb = true;
                else unsupportedColor = true;
            } else if (type == "mDCV" || type == "cLLI") unsupportedColor = true;
            else if (type == "eXIf") {
                if (payload.empty() || payload.size() > metadataLimit || !metadata.exif.empty()) metadata.uncertain = true;
                else metadata.exif.assign(payload.begin(),payload.end());
            } else if (type == "iTXt") readPngText(payload,metadata);
            else if (type == "pHYs") {
                if (haveDensity || imageData || payload.size() != 9 || payload[8] != 1 || !be32(payload,0) || !be32(payload,4))
                    metadata.uncertain = true;
                else metadata.pixelsPerMetre = PixelDensity{be32(payload,0),be32(payload,4)};
                haveDensity = true;
            } else if (type == "tEXt" || type == "zTXt" || type == "tIME" || type == "sBIT" || type == "bKGD")
                metadata.uncertain = true;
            else if (type != "IHDR" && type != "PLTE") metadata.vendor = true;
        }
        offset = static_cast<std::size_t>(next);
    }
    require(imageData && (info.headerLimited || ended),"PNG image data or end marker is missing");
    if (unsupportedColor) {
        metadata.secondary = metadata.independentSecondary = true;
        metadata.warnings.emplace_back("PNG color information requires keeping the original file.");
    } else if (!srgb && !haveIcc && (gamma || haveChroma)) metadata.icc = pngColorProfile(info.colorChannels,gamma,chroma);
    inspectMetadata(metadata);
    info.orientation = exifOrientation(metadata.exif);
    return info;
}

Image decodePng(ByteView data, const Info& info, const Stop& stop) {
    PngReader reader{data,stop};
    require(reader.header != nullptr,"Cannot allocate PNG decoder");
    const bool decoded = readPngRows(reader,info.size);
    stop.check();
    require(decoded,"PNG pixel data could not be decoded");
    require(reader.channels == info.colorChannels + (info.alpha ? 1u : 0u),"PNG channel layout did not verify");
    const auto count = pixelCount(info.size);
    Image image{info.size,info.bits,info.colorChannels,std::vector<std::uint16_t>(count*4),info.metadata.icc};
    for (std::size_t i = 0; i < count; ++i) {
        if ((i & 8191) == 0) stop.check();
        const auto sample = [&](unsigned channel) -> std::uint16_t {
            const auto index = i*reader.channels+channel;
            return reader.depth == 8 ? static_cast<std::uint16_t>(reader.rows[index]*257u) :
                static_cast<std::uint16_t>((unsigned(reader.rows[index*2]) << 8) | reader.rows[index*2+1]);
        };
        auto* pixel = image.samples.data()+i*4;
        pixel[0] = sample(0);
        pixel[1] = image.channels == 3 ? sample(1) : pixel[0];
        pixel[2] = image.channels == 3 ? sample(2) : pixel[0];
        pixel[3] = info.alpha ? sample(image.channels) : 65535;
    }
    return image;
}
}
