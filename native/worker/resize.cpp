#include "resize_backend.hpp"
#include <algorithm>
#include <array>
#include <cmath>
#include <lcms2.h>
#include <limits>
#include <memory>

namespace ir {
namespace {
using Profile = std::unique_ptr<std::remove_pointer_t<cmsHPROFILE>, decltype(&cmsCloseProfile)>;
using Transform = std::unique_ptr<std::remove_pointer_t<cmsHTRANSFORM>, decltype(&cmsDeleteTransform)>;
using Pixel = LinearPixel;
Profile openProfile(ByteView data) {
    auto p = Profile(cmsOpenProfileFromMem(data.data(), static_cast<cmsUInt32Number>(data.size())), cmsCloseProfile);
    require(bool(p), "Invalid source ICC profile");
    return p;
}
Profile openSrgb() { return Profile(cmsCreate_sRGBProfile(), cmsCloseProfile); }
Profile openLinearSrgb() {
    const cmsCIExyY white{0.3127, 0.3290, 1.0};
    const cmsCIExyYTRIPLE primaries{{0.6400, 0.3300, 1.0}, {0.3000, 0.6000, 1.0}, {0.1500, 0.0600, 1.0}};
    auto gamma = std::unique_ptr<cmsToneCurve, decltype(&cmsFreeToneCurve)>(cmsBuildGamma(nullptr, 1), cmsFreeToneCurve);
    require(bool(gamma), "Cannot allocate ICC tone curve");
    cmsToneCurve* curves[] = {gamma.get(), gamma.get(), gamma.get()};
    return Profile(cmsCreateRGBProfile(&white, &primaries, curves), cmsCloseProfile);
}
Transform transform(cmsHPROFILE in, cmsUInt32Number inType, cmsHPROFILE out, cmsUInt32Number outType) {
    require(in != nullptr && out != nullptr, "Cannot create color profile");
    auto result = Transform(cmsCreateTransform(in, inType, out, outType,
        INTENT_RELATIVE_COLORIMETRIC, cmsFLAGS_NOCACHE | cmsFLAGS_NOOPTIMIZE), cmsDeleteTransform);
    require(bool(result), "The source ICC profile does not support the required color transform");
    return result;
}
std::uint16_t sample(float value) {
    if (!std::isfinite(value)) throw std::runtime_error("ICC transform produced an invalid color sample");
    return static_cast<std::uint16_t>(std::lround(std::clamp(value, 0.0f, 1.0f) * 65535));
}
const auto& srgbToLinearTable() {
    static const auto values = [] {
        std::array<float, 65536> table{};
        for (std::size_t i = 0; i < table.size(); ++i) {
            const float x = static_cast<float>(i) / 65535.0f;
            table[i] = x <= .04045f ? x / 12.92f : std::pow((x + .055f) / 1.055f, 2.4f);
        }
        return table;
    }();
    return values;
}
float srgb(float x) { return x <= .0031308f ? 12.92f * x : 1.055f * std::pow(x, 1.f / 2.4f) - .055f; }
class WorkingColor {
public:
    explicit WorkingColor(const Image& image)
        : channels_(image.channels), from_(nullptr, cmsDeleteTransform), to_(nullptr, cmsDeleteTransform) {
        if (image.icc.empty()) return;
        auto source = openProfile(image.icc);
        auto work = openLinearSrgb();
        auto type = channels_ == 1 ? TYPE_GRAY_16 : TYPE_RGB_16;
        from_ = transform(source.get(), type, work.get(), TYPE_RGB_FLT);
        to_ = transform(work.get(), TYPE_RGB_FLT, source.get(), type);
    }
    void readRow(std::span<const std::uint16_t> row,std::span<Pixel> result) const {
        const auto width = result.size();
        if (!from_) {
            const auto& linear = srgbToLinearTable();
            for (std::size_t x = 0; x < width; ++x) {
                const auto a = row[x*4+3] / 65535.0f;
                result[x] = {a * linear[row[x*4]], a * linear[row[x*4+1]], a * linear[row[x*4+2]], a};
            }
            return;
        }
        std::vector<std::uint16_t> packed(width * channels_);
        for (std::size_t x = 0; x < width; ++x)
            std::copy_n(row.begin() + x * 4, channels_, packed.begin() + x * channels_);
        std::vector<float> linearRgb(width * 3);
        cmsDoTransform(from_.get(), packed.data(), linearRgb.data(), static_cast<cmsUInt32Number>(width));
        for (std::size_t x = 0; x < width; ++x) {
            const auto a = row[x*4+3] / 65535.0f;
            for (int c = 0; c < 3; ++c)
                result[x][c] = a * linearRgb[x*3+c];
            result[x][3] = a;
        }
    }
    void writeRow(std::span<const Pixel> row, std::span<std::uint16_t> output) const {
        std::vector<float> rgb(row.size() * 3);
        for (std::size_t x = 0; x < row.size(); ++x) {
            auto a = row[x][3];
            output[x*4+3] = sample(a);
            for (int c = 0; c < 3; ++c) rgb[x*3+c] = a > 1e-7f ? row[x][c] / a : 0.0f;
        }
        if (to_) {
            std::vector<std::uint16_t> packed(row.size() * channels_);
            cmsDoTransform(to_.get(), rgb.data(), packed.data(), static_cast<cmsUInt32Number>(row.size()));
            for (std::size_t x = 0; x < row.size(); ++x)
                for (unsigned c = 0; c < 3; ++c) output[x*4+c] = packed[x*channels_ + c % channels_];
        } else {
            for (std::size_t x = 0; x < row.size(); ++x)
                for (int c = 0; c < 3; ++c) output[x*4+c] = sample(srgb(rgb[x*3+c]));
        }
    }
private:
    unsigned channels_;
    Transform from_, to_;
};
struct Tap { unsigned index; float weight; };
struct Axis {
    std::vector<Tap> taps;
    std::vector<std::size_t> offsets;
    std::span<const Tap> operator[](unsigned i) const {
        return std::span(taps).subspan(offsets[i], offsets[i+1] - offsets[i]);
    }
};
Axis boxAxis(unsigned source, unsigned target) {
    Axis axis;
    axis.offsets.reserve(static_cast<std::size_t>(target) + 1);
    const auto scale = double(source) / target;
    for (unsigned out = 0; out < target; ++out) {
        axis.offsets.push_back(axis.taps.size());
        const auto left = out * scale;
        const auto right = (out + 1) * scale;
        const auto begin = static_cast<unsigned>(std::floor(left));
        const auto end = std::min(source,static_cast<unsigned>(std::ceil(right)));
        for (auto in = begin; in < end; ++in) {
            const auto overlap = std::min(right,in+1.) - std::max(left,double(in));
            if (overlap > 0) axis.taps.push_back({in,static_cast<float>(overlap/scale)});
        }
    }
    axis.offsets.push_back(axis.taps.size());
    return axis;
}

void resampleBox(Dimensions source,Dimensions target,const ReadLinear& unpack,const WriteLinear& pack,const Stop& stop) {
    const auto horizontal = boxAxis(source.width,target.width);
    const auto vertical = boxAxis(source.height,target.height);
    std::vector<Pixel> input(source.width), row(target.width), filtered(target.width);
    unsigned previous = source.height;
    for (unsigned y = 0; y < target.height; ++y) {
        std::fill(row.begin(),row.end(),Pixel{});
        for (auto v : vertical[y]) {
            stop.check();
            if (previous != v.index) {
                unpack(v.index,0,input);
                for (unsigned x = 0; x < target.width; ++x) {
                    auto& pixel = filtered[x];
                    pixel = {};
                    for (auto tap : horizontal[x])
                        for (unsigned c = 0; c < 4; ++c) pixel[c] += input[tap.index][c] * tap.weight;
                }
                previous = v.index;
            }
            for (unsigned x = 0; x < target.width; ++x)
                for (unsigned c = 0; c < 4; ++c) row[x][c] += filtered[x][c] * v.weight;
        }
        pack(y,0,row);
    }
}

}

bool Image::transparent() const {
    for (std::size_t i = 3; i < samples.size(); i += 4) if (samples[i] != 65535) return true;
    return false;
}

Bytes srgbProfile() {
    static const auto bytes = [] {
        auto p = openSrgb();
        cmsUInt32Number n = 0;
        require(bool(p) && cmsSaveProfileToMem(p.get(), nullptr, &n), "Cannot create sRGB profile");
        Bytes result(n);
        require(cmsSaveProfileToMem(p.get(), result.data(), &n), "Cannot serialize sRGB profile");
        const std::array<Byte, 12> date{0x07, 0xd0, 0, 1, 0, 1, 0, 0, 0, 0, 0, 0};
        std::copy(date.begin(), date.end(), result.begin() + 24);
        return result;
    }();
    return bytes;
}
void verifyIcc(ByteView bytes, unsigned channels) {
    if (bytes.empty()) return;
    auto profile = openProfile(bytes);
    auto expected = channels == 1 ? cmsSigGrayData : channels == 4 ? cmsSigCmykData : cmsSigRgbData;
    require(cmsGetColorSpace(profile.get()) == expected, "ICC profile does not match the source color channels");
}
Image toSrgb(Image source, const Stop& stop) {
    if (source.icc.empty()) { source.icc = srgbProfile(); source.channels = 3; return source; }
    if (source.icc == srgbProfile()) return source;
    auto profile = openProfile(source.icc);
    auto target = openSrgb();
    auto ch = source.channels;
    auto xform = transform(profile.get(), ch == 1 ? TYPE_GRAY_16 : TYPE_RGB_16, target.get(), TYPE_RGB_16);
    std::vector<std::uint16_t> in(std::size_t(source.size.width) * ch), out(std::size_t(source.size.width) * 3);
    for (unsigned y = 0; y < source.size.height; ++y) {
        stop.check();
        auto begin = source.samples.begin() + std::size_t(y) * source.size.width * 4;
        for (unsigned x = 0; x < source.size.width; ++x) std::copy_n(begin + x*4ull, ch, in.begin() + x*std::size_t(ch));
        cmsDoTransform(xform.get(), in.data(), out.data(), source.size.width);
        for (unsigned x = 0; x < source.size.width; ++x) std::copy_n(out.begin() + x*3ull, 3, begin + x*4ull);
    }
    source.icc = srgbProfile();
    source.channels = 3;
    return source;
}
Image cmykToSrgb(Image source, bool inverted, const Stop& stop) {
    require(!source.icc.empty() && inverted, "CMYK/YCCK requires a valid profile and known Adobe channel interpretation");
    verifyIcc(source.icc, 4);
    auto profile = openProfile(source.icc);
    auto target = openSrgb();
    auto xform = transform(profile.get(), TYPE_CMYK_16, target.get(), TYPE_RGB_16);
    std::vector<std::uint16_t> in(std::size_t(source.size.width) * 4), out(std::size_t(source.size.width) * 3);
    for (unsigned y = 0; y < source.size.height; ++y) {
        stop.check();
        auto row = source.samples.begin() + std::size_t(y) * source.size.width * 4;
        for (std::size_t i = 0; i < in.size(); ++i) in[i] = static_cast<std::uint16_t>(65535 - row[i]);
        cmsDoTransform(xform.get(), in.data(), out.data(), source.size.width);
        for (unsigned x = 0; x < source.size.width; ++x) {
            std::copy_n(out.begin() + x*3ull, 3, row + x*4ull);
            row[x*4ull+3] = 65535;
        }
    }
    source.icc = srgbProfile();
    source.channels = 3;
    return source;
}

Dimensions limitedDimensions(Dimensions source, unsigned width, unsigned height, double megapixels) {
    const auto w = double(source.width), h = double(source.height);
    const auto cap = megapixels > 0 ? std::max(1.0, std::floor(megapixels * 1'000'000)) : w*h;
    auto scale = std::min({1.0, width ? width / w : 1.0, height ? height / h : 1.0, std::sqrt(cap/(w*h))});
    const auto quantize = [](double x) { return static_cast<unsigned>(std::max(1.0, std::round(x))); };
    const auto fit = [&](Dimensions d) { return (!width || d.width <= width) && (!height || d.height <= height) && double(d.width)*d.height <= cap; };
    Dimensions best{quantize(w*scale),quantize(h*scale)};
    if (fit(best)) return best;
    double low = 0, high = scale;
    for (int i = 0; i < 52; ++i) {
        const auto mid = (low + high) * .5;
        Dimensions next{quantize(w*mid),quantize(h*mid)};
        if (fit(next)) { best = next; low = mid; } else high = mid;
    }
    return best;
}

Image orient(Image source, unsigned orientation, const Stop& stop) {
    if (orientation <= 1 || orientation > 8) return source;
    const auto [w,h] = source.size;
    Image result{orientation >= 5 ? Dimensions{h,w} : source.size, source.bits, source.channels,
        std::vector<std::uint16_t>(source.samples.size()), std::move(source.icc), source.srgbPixels};
    for (unsigned y = 0; y < h; ++y) {
        stop.check();
        for (unsigned x = 0; x < w; ++x) {
            unsigned a = x, b = y;
            switch (orientation) {
                case 2: a = w-1-x; break;
                case 3: a = w-1-x; b = h-1-y; break;
                case 4: b = h-1-y; break;
                case 5: a = y; b = x; break;
                case 6: a = h-1-y; b = x; break;
                case 7: a = h-1-y; b = w-1-x; break;
                case 8: a = y; b = w-1-x; break;
            }
            std::copy_n(source.samples.begin() + 4 * (std::size_t(y)*w+x), 4,
                result.samples.begin() + 4 * (std::size_t(b)*result.size.width+a));
        }
    }
    return result;
}

Image resize(const Image& source, Dimensions target, const std::string& filter, const Stop& stop) {
    require(target.width <= source.size.width && target.height <= source.size.height, "Resizing cannot upscale the image");
    const auto count = pixelCount(target);
    if (target == source.size) return source;
    WorkingColor color(source);
    Image result{target,source.bits,source.channels,std::vector<std::uint16_t>(count*4),source.icc};
    const auto in = std::span(source.samples);
    const auto out = std::span(result.samples);
    const ReadLinear unpack = [&](unsigned y,unsigned x,std::span<Pixel> destination) {
        color.readRow(in.subspan((std::size_t(y)*source.size.width+x)*4,destination.size()*4),destination);
    };
    const WriteLinear pack = [&](unsigned y,unsigned x,std::span<const Pixel> pixels) {
        color.writeRow(pixels,out.subspan((std::size_t(y)*target.width+x)*4,pixels.size()*4));
    };
    if (filter == "box") resampleBox(source.size,target,unpack,pack,stop);
    else resampleZimg(source.size,target,filter,unpack,pack,stop);
    return result;
}
}
