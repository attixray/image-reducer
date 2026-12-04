#include "image.hpp"

#include <lcms2.h>
#include <libheif/heif.h>
#include <libheif/heif_properties.h>
#include <libheif/heif_sequences.h>

#include <algorithm>
#include <array>
#include <cstring>
#include <fstream>
#include <memory>
#include <string_view>

namespace ir {
namespace {
template <class T, auto release>
using Owned = std::unique_ptr<T, decltype(release)>;
using Context = Owned<heif_context, heif_context_free>;
using Handle = Owned<heif_image_handle, heif_image_handle_release>;
using Nclx = Owned<heif_color_profile_nclx, heif_nclx_color_profile_free>;

constexpr std::size_t metadataLimit = 16 * 1024 * 1024;
constexpr std::size_t reviewBudget = 2 * 1024 * 1024;

void check(heif_error error) {
    if (error.code != heif_error_Ok)
        throw std::runtime_error(std::string("HEIF/AVIF: ") + error.message);
}

std::uint64_t bigEndian(ByteView data) {
    std::uint64_t value = 0;
    for (auto byte : data) value = value * 256 + byte;
    return value;
}

struct Brands {
    std::string_view format;
    bool sequence = false;
};

Brands brands(ByteView data) {
    if (data.size() < 16 || std::memcmp(data.data() + 4, "ftyp", 4) != 0) return {};
    auto length = bigEndian(data.first(4));
    std::size_t start = 8;
    if (length == 1) {
        length = bigEndian(data.subspan(8, 8));
        start = 16;
    }
    const auto end = std::min<std::uint64_t>(length, data.size());
    if (end < start + 8) return {};
    // The minimized-image brand uses this word for the codec brand.
    if (std::memcmp(data.data() + start, "mif3", 4) == 0) {
        const std::string_view codec(reinterpret_cast<const char*>(data.data() + start + 4), 4);
        return {codec == "avif" ? "avif" : "heif", false};
    }
    Brands result;
    for (std::size_t at = start; at + 4 <= end; at += at == start ? 8 : 4) {
        const std::string_view brand(reinterpret_cast<const char*>(data.data() + at), 4);
        if (brand == "crx " || brand == "cr3 " || brand == "jxl ") return {};
        if (brand == "avif" || brand == "avis") result.format = "avif";
        constexpr std::array heif = { "heic", "heix", "hevc", "hevx", "heim", "heis", "hevm", "hevs",
            "mif1", "msf1", "MiHB", "miaf", "mif2", "msf2" };
        if (result.format.empty() && std::ranges::find(heif, brand) != heif.end()) result.format = "heif";
        constexpr std::array sequences = { "avis", "hevc", "hevx", "hevm", "hevs", "msf1", "msf2" };
        result.sequence |= std::ranges::find(sequences, brand) != sequences.end();
    }
    return result;
}

Context context() {
    Context ctx(heif_context_alloc(), heif_context_free);
    require(bool(ctx), "Cannot allocate HEIF context");
    auto* limits = heif_context_get_security_limits(ctx.get());
    limits->max_image_size_pixels = pixelLimit;
    limits->max_color_profile_size = metadataLimit;
    return ctx;
}

Context readContainer(ByteView data) {
    auto ctx = context();
    check(heif_context_read_from_memory_without_copy(ctx.get(), data.data(), data.size(), nullptr));
    return ctx;
}

Handle primaryImage(const Context& ctx) {
    heif_image_handle* raw = nullptr;
    auto error = heif_context_get_primary_image_handle(ctx.get(), &raw);
    Handle handle(raw, heif_image_handle_release);
    check(error);
    return handle;
}

struct ReviewReader {
    std::ifstream& input;
    const Stop& stop;
    std::int64_t length;
    std::size_t remaining = reviewBudget;
    std::int64_t offset = -1;
    std::int64_t position = 0;

    static auto& get(void* data) { return *static_cast<ReviewReader*>(data); }
    static std::int64_t tell(void* data) { return get(data).position; }
    static int seek(std::int64_t pos, void* data) {
        auto& self = get(data);
        if (pos < 0 || pos > self.length) return 1;
        self.position = pos;
        return 0;
    }
    static heif_reader_grow_status available(std::int64_t end, void* data) {
        return end <= get(data).length ? heif_reader_grow_status_size_reached : heif_reader_grow_status_size_beyond_eof;
    }
    static int read(void* output, std::size_t size, void* data) {
        auto& self = get(data);
        if (self.stop.flag.load(std::memory_order_relaxed) || size > self.remaining ||
            size > std::uint64_t(self.length - self.position)) return 1;
        if (self.offset != self.position) {
            self.input.clear();
            self.input.seekg(self.position);
        }
        self.input.read(static_cast<char*>(output), static_cast<std::streamsize>(size));
        if (!self.input) { self.offset = -1; return 1; }
        self.remaining -= size;
        self.position += static_cast<std::int64_t>(size);
        self.offset = self.position;
        return 0;
    }
    static constexpr heif_reader api = {1, tell, read, seek, available, nullptr, nullptr, nullptr, nullptr};
};

bool hdrTransfer(const heif_color_profile_nclx& color) {
    return color.transfer_characteristics == heif_transfer_characteristic_ITU_R_BT_2100_0_PQ ||
        color.transfer_characteristics == heif_transfer_characteristic_ITU_R_BT_2100_0_HLG;
}

void readMetadataFromItems(const Handle& handle, Info& info) {
    auto& metadata = info.metadata;
    const auto count = heif_image_handle_get_number_of_metadata_blocks(handle.get(), nullptr);
    require(count >= 0 && count <= 4096, "HEIF metadata item count exceeds the worker budget");
    std::vector<heif_item_id> ids(static_cast<std::size_t>(count));
    const auto written = count ? heif_image_handle_get_list_of_metadata_block_IDs(handle.get(), nullptr, ids.data(), count) : 0;
    require(written == count, "HEIF metadata inventory changed during inspection");

    std::size_t remaining = metadataLimit;
    for (auto id : ids) {
        const auto* type = heif_image_handle_get_metadata_type(handle.get(), id);
        const bool exif = type && std::string_view(type) == "Exif";
        const bool mime = type && std::string_view(type) == "mime";
        const auto* contentType = mime ? heif_image_handle_get_metadata_content_type(handle.get(), id) : nullptr;
        const bool xmp = contentType && std::string_view(contentType) == "application/rdf+xml";
        if (!exif && !xmp) { metadata.vendor = true; continue; }

        auto& destination = exif ? metadata.exif : metadata.xmp;
        const auto size = heif_image_handle_get_metadata_size(handle.get(), id);
        if (!destination.empty() || !size || size > remaining) { metadata.uncertain = true; continue; }
        remaining -= size;
        Bytes bytes(size);
        if (heif_image_handle_get_metadata(handle.get(), id, bytes.data()).code != heif_error_Ok) {
            metadata.uncertain = true;
            continue;
        }
        if (exif) {
            if (size < 4) { metadata.uncertain = true; continue; }
            const auto tiff = 4 + bigEndian(ByteView(bytes).first(4));
            if (tiff > size || size - tiff < 8) { metadata.uncertain = true; continue; }
            bytes.erase(bytes.begin(), bytes.begin() + static_cast<std::ptrdiff_t>(tiff));
        }
        destination = std::move(bytes);
    }
}

Info containerInfo(const Context& ctx, Brands type, bool review) {
    Info info;
    info.format = type.format;
    info.animated = type.sequence || heif_context_has_sequence(ctx.get());
    info.headerLimited = review;
    if (info.animated && heif_context_get_number_of_top_level_images(ctx.get()) == 0) {
        Owned<heif_track, heif_track_release> track(heif_context_get_track(ctx.get(), 0), heif_track_release);
        uint16_t width = 0, height = 0;
        require(bool(track), "Cannot inspect an HEIF/AVIF image sequence without a visual track");
        check(heif_track_get_image_resolution(track.get(), &width, &height));
        info.size = {width, height};
        return info;
    }

    auto handle = primaryImage(ctx);
    const auto width = heif_image_handle_get_width(handle.get());
    const auto height = heif_image_handle_get_height(handle.get());
    require(width > 0 && height > 0, "Invalid HEIF/AVIF dimensions");
    info.size = {static_cast<unsigned>(width), static_cast<unsigned>(height)};
    pixelCount(info.size);
    const auto bits = heif_image_handle_get_luma_bits_per_pixel(handle.get());
    if (bits > 0 && bits <= 16) info.bits = static_cast<unsigned>(bits);
    info.alpha = heif_image_handle_has_alpha_channel(handle.get()) != 0;
    if (heif_image_handle_is_premultiplied_alpha(handle.get())) {
        info.sourceOnly = true;
        info.metadata.warnings.emplace_back("Premultiplied HEIF/AVIF alpha requires the unchanged original.");
    }

    auto& metadata = info.metadata;
    metadata.secondary = heif_context_get_number_of_top_level_images(ctx.get()) > 1 ||
        heif_image_handle_has_depth_image(handle.get()) ||
        heif_image_handle_get_number_of_auxiliary_images(handle.get(), LIBHEIF_AUX_IMAGE_FILTER_OMIT_ALPHA) > 0;
    const auto id = heif_image_handle_get_item_id(handle.get());
    int numGroups = 0;
    if (auto* groups = heif_context_get_entity_groups(ctx.get(), 0, id, &numGroups)) {
        for (int i = 0; i < numGroups; ++i) metadata.secondary |= groups[i].num_entities > 1;
        heif_entity_groups_release(groups, numGroups);
    }
    metadata.independentSecondary = metadata.secondary;
    metadata.vendor = heif_item_get_properties_of_type(ctx.get(), id, heif_item_property_type_uuid, nullptr, 0) > 0;
    for (auto property : {heif_item_property_type_user_description, heif_item_property_type_tai_timestamp,
                          heif_item_property_type_extended_language}) {
        metadata.uncertain |= heif_item_get_properties_of_type(ctx.get(), id, property, nullptr, 0) > 0;
    }
    if (heif_image_handle_get_number_of_thumbnails(handle.get()) > 0) {
        info.containerThumbnail = true;
        metadata.warnings.emplace_back("A separate HEIF/AVIF thumbnail item cannot be embedded as-is in the output.");
    }
    const auto iccSize = heif_image_handle_get_raw_color_profile_size(handle.get());
    require(iccSize <= metadataLimit, "HEIF/AVIF color profile exceeds the worker budget");
    if (iccSize) {
        metadata.icc.resize(iccSize);
        check(heif_image_handle_get_raw_color_profile(handle.get(), metadata.icc.data()));
    }
    heif_color_profile_nclx* raw = nullptr;
    heif_image_handle_get_nclx_color_profile(handle.get(), &raw);
    const Nclx color(raw, heif_nclx_color_profile_free);
    info.hdr = (color && hdrTransfer(*color)) || heif_image_handle_has_mastering_display_colour_volume(handle.get()) ||
        heif_image_handle_has_content_light_level(handle.get());

    readMetadataFromItems(handle, info);
    inspectMetadata(metadata);
    // libheif already applies container rotation and mirroring. Only use EXIF when neither is present.
    if (!heif_item_get_properties_of_type(ctx.get(), id, heif_item_property_type_transform_rotation, nullptr, 0) &&
        !heif_item_get_properties_of_type(ctx.get(), id, heif_item_property_type_transform_mirror, nullptr, 0))
        info.orientation = exifOrientation(metadata.exif);
    return info;
}

Bytes rgbProfile(const heif_color_profile_nclx& color) {
    const auto p = color.color_primaries;
    const auto t = color.transfer_characteristics;
    const bool defaultPrimaries = p == heif_color_primaries_unspecified || p == heif_color_primaries_ITU_R_BT_709_5;
    const bool srgbTransfer = t == heif_transfer_characteristic_unspecified || t == heif_transfer_characteristic_IEC_61966_2_1;
    if (defaultPrimaries && srgbTransfer) return srgbProfile();

    const cmsCIExyY white = defaultPrimaries ? cmsCIExyY{0.3127, 0.3290, 1} :
        cmsCIExyY{color.color_primary_white_x, color.color_primary_white_y, 1};
    const cmsCIExyYTRIPLE primaries = defaultPrimaries ? cmsCIExyYTRIPLE{{0.64, 0.33, 1}, {0.30, 0.60, 1}, {0.15, 0.06, 1}} :
        cmsCIExyYTRIPLE{{color.color_primary_red_x, color.color_primary_red_y, 1},
                       {color.color_primary_green_x, color.color_primary_green_y, 1},
                       {color.color_primary_blue_x, color.color_primary_blue_y, 1}};
    if (white.y <= 0 || primaries.Red.y <= 0 || primaries.Green.y <= 0 || primaries.Blue.y <= 0) return {};

    const auto curveFor = [&]() -> cmsToneCurve* {
        if (srgbTransfer) {
            const double params[]{2.4, 1.0/1.055, 0.055/1.055, 1.0/12.92, 0.04045, 0, 0};
            return cmsBuildParametricToneCurve(nullptr, 5, params);
        }
        if (t == heif_transfer_characteristic_linear) return cmsBuildGamma(nullptr, 1.0);
        if (t == heif_transfer_characteristic_ITU_R_BT_470_6_System_B_G) return cmsBuildGamma(nullptr, 2.8);
        if (t == heif_transfer_characteristic_ITU_R_BT_470_6_System_M) return cmsBuildGamma(nullptr, 2.2);
        if (t == heif_transfer_characteristic_ITU_R_BT_709_5 || t == heif_transfer_characteristic_ITU_R_BT_601_6 ||
            t == heif_transfer_characteristic_ITU_R_BT_2020_2_10bit || t == heif_transfer_characteristic_ITU_R_BT_2020_2_12bit) {
            const bool twelveBit = t == heif_transfer_characteristic_ITU_R_BT_2020_2_12bit;
            const double a = twelveBit ? 1.0993 : 1.099;
            const double params[]{1.0/0.45, 1.0/a, (a-1)/a, 1.0/4.5, twelveBit ? 0.08145 : 0.081, 0, 0};
            return cmsBuildParametricToneCurve(nullptr, 5, params);
        }
        return nullptr;
    };
    Owned<cmsToneCurve, cmsFreeToneCurve> curve(curveFor(), cmsFreeToneCurve);
    if (!curve) return {};
    cmsToneCurve* curves[]{curve.get(), curve.get(), curve.get()};
    std::unique_ptr<void, decltype(&cmsCloseProfile)> profile(cmsCreateRGBProfile(&white, &primaries, curves), cmsCloseProfile);
    cmsUInt32Number size = 0;
    if (!profile || !cmsSaveProfileToMem(profile.get(), nullptr, &size) || !size || size > metadataLimit) return {};
    Bytes result(size);
    require(cmsSaveProfileToMem(profile.get(), result.data(), &size), "Cannot serialize the HEIF/AVIF color profile");
    return result;
}

void readPlane(const heif_image* image, heif_channel channel, Image& target, std::size_t component,
               unsigned bits, const Stop& stop) {
    std::size_t stride = 0;
    const auto* plane = heif_image_get_plane_readonly2(image, channel, &stride);
    const auto bytes = bits > 8 ? 2u : 1u;
    require(plane && stride >= std::size_t(target.size.width) * bytes &&
        heif_image_get_width(image, channel) == static_cast<int>(target.size.width) &&
        heif_image_get_height(image, channel) == static_cast<int>(target.size.height), "HEIF/AVIF decoded plane does not match the image");
    const auto max = (1u << bits) - 1;
    for (std::size_t y = 0; y < target.size.height; ++y) {
        stop.check();
        const auto* row = plane + y * stride;
        auto* destination = target.samples.data() + y * target.size.width * 4 + component;
        for (std::size_t x = 0; x < target.size.width; ++x) {
            std::uint16_t value = row[x];
            if (bytes == 2) std::memcpy(&value, row + x * 2, 2);
            require(value <= max, "Decoded HEIF/AVIF sample exceeds the signaled precision");
            destination[x * 4] = static_cast<std::uint16_t>((value * 65535u + max/2) / max);
        }
    }
}
} // namespace

bool isHeif(ByteView header) { return !brands(header).format.empty(); }

Info inspectHeif(ByteView data) {
    auto info = containerInfo(readContainer(data), brands(data), false);
    // A standalone image can carry additional opaque top-level payloads or data after the last box.
    for (std::size_t at = 0; at < data.size();) {
        auto box = data.subspan(at);
        auto length = box.size() >= 8 ? bigEndian(box.first(4)) : box.size() + 1;
        if (!length) length = box.size();
        if (length == 1 && box.size() >= 16) length = bigEndian(box.subspan(8, 8));
        if (length < 8 || length > box.size()) {
            info.metadata.secondary = true;
            info.metadata.warnings.emplace_back("The HEIF/AVIF has unverified data outside its declared boxes.");
            break;
        }
        if (std::memcmp(box.data() + 4, "uuid", 4) == 0) {
            info.metadata.secondary = true;
            info.metadata.warnings.emplace_back("The HEIF/AVIF contains a protected vendor payload.");
        }
        at += static_cast<std::size_t>(length);
    }
    return info;
}

Info inspectHeifFile(std::ifstream& stream, ByteView head, std::uint64_t size, const Stop& stop) {
    auto ctx = context();
    ReviewReader reader{stream, stop, static_cast<std::int64_t>(size)};
    const auto result = heif_context_read_from_reader(ctx.get(), &ReviewReader::api, &reader, nullptr);
    stop.check();
    check(result);
    auto info = containerInfo(ctx, brands(head), true);
    stop.check();
    return info;
}

Image decodeHeif(ByteView data, Info& info, const Stop& stop) {
    auto ctx = readContainer(data);
    auto handle = primaryImage(ctx);
    heif_context_set_max_decoding_threads(ctx.get(), static_cast<int>(stop.codecThreads));
    Owned<heif_decoding_options, heif_decoding_options_free> options(heif_decoding_options_alloc(), heif_decoding_options_free);
    require(bool(options), "Cannot allocate HEIF/AVIF decoding options");
    options->strict_decoding = 1;
    options->convert_hdr_to_8bit = 0;
    options->output_image_nclx_profile_passthrough = 1;
    options->num_codec_threads = static_cast<int>(stop.codecThreads);
    options->progress_user_data = const_cast<Stop*>(&stop);
    options->cancel_decoding = [](void* data) { return int(static_cast<Stop*>(data)->flag.load(std::memory_order_relaxed)); };
    heif_image* raw = nullptr;
    const auto result = heif_decode_image(handle.get(), &raw, heif_colorspace_RGB, heif_chroma_444, options.get());
    Owned<heif_image, heif_image_release> decoded(raw, heif_image_release);
    stop.check();
    check(result);
    require(bool(decoded), "Missing decoded HEIF/AVIF image");
    require(heif_image_get_primary_width(decoded.get()) == static_cast<int>(info.size.width) &&
        heif_image_get_primary_height(decoded.get()) == static_cast<int>(info.size.height),
        "Decoded HEIF/AVIF dimensions disagree with the container");

    Image output;
    output.size = info.size;
    output.channels = 3;
    output.icc = info.metadata.icc;
    heif_color_profile_nclx* profile = nullptr;
    heif_image_get_nclx_color_profile(decoded.get(), &profile);
    const Nclx color(profile, heif_nclx_color_profile_free);
    info.hdr |= heif_image_has_mastering_display_colour_volume(decoded.get()) || heif_image_has_content_light_level(decoded.get());
    if (color) {
        info.hdr |= hdrTransfer(*color);
        if (!info.hdr && output.icc.empty()) {
            output.icc = rgbProfile(*color);
            if (output.icc.empty()) {
                info.sourceOnly = true;
                info.metadata.warnings.emplace_back("The HEIF/AVIF color encoding could not be represented in the output.");
            }
        }
    }
    info.metadata.icc = output.icc;
    if (info.hdr || info.sourceOnly) return {};

    constexpr std::array channels{heif_channel_R, heif_channel_G, heif_channel_B, heif_channel_Alpha};
    const auto count = info.alpha ? channels.size() : channels.size() - 1;
    require(bool(heif_image_has_channel(decoded.get(), heif_channel_Alpha)) == info.alpha,
        "Decoded HEIF/AVIF alpha does not match the container");
    output.samples.resize(pixelCount(output.size) * 4, 65535);
    output.bits = 0;
    for (std::size_t i = 0; i < count; ++i) {
        const auto bits = heif_image_get_bits_per_pixel_range(decoded.get(), channels[i]);
        require(bits > 0 && bits <= 16, "Unsupported HEIF/AVIF sample precision");
        if (!output.bits) output.bits = static_cast<unsigned>(bits);
        if (output.bits != static_cast<unsigned>(bits)) output.bits = 16;
        readPlane(decoded.get(), channels[i], output, i, static_cast<unsigned>(bits), stop);
    }
    if (output.icc.size() >= 20 && std::memcmp(output.icc.data() + 16, "GRAY", 4) == 0) {
        for (std::size_t i = 0; i < output.samples.size(); i += 4) {
            if (i % 8192 == 0) stop.check();
            require(output.samples[i] == output.samples[i + 1] && output.samples[i] == output.samples[i + 2],
                "The HEIF/AVIF gray ICC profile does not match the decoded colors");
        }
        output.channels = 1;
    }
    info.bits = output.bits;
    return output;
}
} // namespace ir
