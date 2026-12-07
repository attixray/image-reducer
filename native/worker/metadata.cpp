#include "image.hpp"
#include <algorithm>
#include <array>
#include <brotli/decode.h>
#include <cstring>
#include <memory>
#include <numeric>
#include <regex>
#include <string_view>

namespace ir {
#ifdef IMAGE_REDUCER_EXIV2_AUDIT
void auditRecognizedMetadata(Metadata& metadata);
#endif
namespace {
constexpr std::string_view exifHead{"Exif\0\0", 6};
constexpr std::string_view xmpHead{"http://ns.adobe.com/xap/1.0/\0", 29};
constexpr std::string_view iccHead{"ICC_PROFILE\0", 12};
constexpr std::size_t maxMetadata = 32 * 1024 * 1024;

bool starts(ByteView data, std::string_view text) {
    return data.size() >= text.size() && std::memcmp(data.data(), text.data(), text.size()) == 0;
}
std::uint32_t be32(ByteView d, std::size_t i) {
    return (std::uint32_t(d[i]) << 24) | (std::uint32_t(d[i+1]) << 16) |
           (std::uint32_t(d[i+2]) << 8) | d[i+3];
}
std::uint32_t le32(ByteView d, std::size_t i) {
    return std::uint32_t(d[i]) | (std::uint32_t(d[i+1]) << 8) |
           (std::uint32_t(d[i+2]) << 16) | (std::uint32_t(d[i+3]) << 24);
}
void attach(Bytes& slot, ByteView bytes, Metadata& m) {
    if (bytes.empty() || bytes.size() > maxMetadata || !slot.empty()) { m.uncertain = true; return; }
    slot.assign(bytes.begin(), bytes.end());
}
void attachExif(ByteView bytes, Metadata& m) {
    if (starts(bytes, exifHead)) bytes = bytes.subspan(exifHead.size());
    attach(m.exif, bytes, m);
}
struct Tiff {
    ByteView data;
    bool big;
    explicit Tiff(ByteView d) : data(d), big(starts(d, "MM")) {
        require(d.size() >= 8 && (big || starts(d, "II")) && get(2,2) == 42, "Malformed EXIF TIFF header");
    }
    std::uint32_t get(std::size_t offset, unsigned bytes) const {
        require(offset <= data.size() && bytes <= data.size() - offset, "EXIF field falls outside its segment");
        if (bytes == 4) return big ? be32(data, offset) : le32(data, offset);
        return big ? (unsigned(data[offset]) << 8) | data[offset+1] : data[offset] | (unsigned(data[offset+1]) << 8);
    }
    void put(Bytes& target, std::size_t offset, unsigned bytes, unsigned value) const {
        require(offset <= target.size() && bytes <= target.size() - offset, "Missing EXIF field");
        for (unsigned i = 0; i < bytes; ++i)
            target[offset + (big ? bytes - i - 1 : i)] = Byte(value >> (i * 8));
    }
    struct Entry { unsigned tag, type, count; std::size_t value; };
    template <class Fn> std::size_t walk(std::size_t directory, Fn&& visit) const {
        auto count = get(directory, 2);
        auto end = directory + 2ull + 12ull * count;
        require(end + 4 <= data.size(), "EXIF directory falls outside its segment");
        for (auto i = directory + 2; i < end; i += 12)
            visit(Entry{get(i,2), get(i+2,2), get(i+4,4), i+8});
        return static_cast<std::size_t>(end);
    }
};
void readExif(Metadata& m) {
    if (m.exif.empty()) return;
    try {
        Tiff t(m.exif);
        std::size_t exif = 0;
        auto top = t.walk(t.get(4,4), [&](Tiff::Entry e) {
            if (e.tag == 0x8825) m.gps = true;
            if (e.tag == 0x8769) exif = t.get(e.value,4);
        });
        if (exif) t.walk(exif, [&](Tiff::Entry e) { if (e.tag == 0x927c) m.maker = true; });
        auto next = t.get(top,4);
        if (next) {
            m.thumbnail = true;
            t.walk(next, [](Tiff::Entry) {});
        }
    } catch (const std::exception&) { m.uncertain = true; }
}
void inspectText(Metadata& m) {
    const std::string_view xmp = m.xmp.empty() ? std::string_view{} :
        std::string_view(reinterpret_cast<const char*>(m.xmp.data()), m.xmp.size());
    if (xmp.find("GPS") != xmp.npos) m.gps = true;
    const auto mentions = [xmp](std::string_view key) { return xmp.find(key) != xmp.npos; };
    if (mentions("GCamera:MotionPhoto") || mentions("GCamera:MicroVideo") || mentions("video/mp4") ||
        mentions("Camera:MotionPhoto") || mentions("SamsungMotionPhoto")) m.motion = m.secondary = true;
    if (mentions("hdrgm:") || mentions("GainMap") || mentions("GDepth:") || mentions("GImage:Data"))
        m.secondary = true;
    if (mentions("xmp:Thumbnails")) m.thumbnail = true;
}
Metadata jpegMetadata(ByteView data, bool partial, std::size_t* loneDqtPadding) {
    require(data.size() > 3 && data[0] == 0xff && data[1] == 0xd8, "Invalid JPEG signature");
    Metadata m;
    std::array<ByteView, 256> iccParts{};
    unsigned iccCount = 0;
    std::size_t i = 2;
    bool entropy = false, ended = false, scanStarted = false;
    while (i < data.size()) {
        if (entropy) {
            auto marker = static_cast<const Byte*>(std::memchr(data.data() + i, 0xff, data.size() - i));
            if (!marker) break;
            i = static_cast<std::size_t>(marker - data.data());
        }
        if (loneDqtPadding && !*loneDqtPadding && !scanStarted && data[i] != 0xff &&
            data.size() - i >= 3 && data[i + 1] == 0xff) {
            auto marker = i + 2;
            while (marker < data.size() && data[marker] == 0xff) ++marker;
            if (marker < data.size() && data[marker] == 0xdb) *loneDqtPadding = i++;
        }
        require(data[i] == 0xff, "Bad JPEG marker framing");
        do { ++i; } while (i < data.size() && data[i] == 0xff);
        if (i == data.size()) break;
        const auto marker = data[i++];
        if (entropy && (marker == 0 || (marker >= 0xd0 && marker <= 0xd7))) continue;
        entropy = false;
        if (marker == 0xd9) { ended = true; break; }
        if (marker == 1 || (marker >= 0xd0 && marker <= 0xd7)) continue;
        require(i + 2 <= data.size(), "Truncated JPEG marker");
        const auto length = std::size_t(data[i]) * 256 + data[i+1];
        require(length >= 2 && length <= data.size() - i, "Truncated JPEG segment");
        auto part = data.subspan(i + 2, length - 2);
        i += length;
        if (marker == 0xda) entropy = scanStarted = true;
        else if (marker == 0xe1 && starts(part, exifHead)) attachExif(part, m);
        else if (marker == 0xe1 && starts(part, xmpHead)) attach(m.xmp, part.subspan(xmpHead.size()), m);
        else if (marker == 0xe2 && starts(part, iccHead)) {
            if (part.size() <= 14 || !part[12] || part[12] > part[13] ||
                (iccCount && iccCount != part[13]) || !iccParts[part[12]].empty()) m.uncertain = true;
            else { iccCount = part[13]; iccParts[part[12]] = part.subspan(14); }
        } else if (marker == 0xed && starts(part, "Photoshop 3.0")) attach(m.iptc, part, m);
        else if (marker == 0xe2 && starts(part, "MPF")) m.secondary = true;
        else if (marker == 0xeb && starts(part, "JP")) m.secondary = true;
        else if (marker == 0xe0 && (starts(part, "JFIF") || starts(part, "JFXX"))) {
            if (starts(part, "JFXX") || (part.size() >= 14 && (part[12] || part[13])))
                m.thumbnail = true;
        } else if (marker == 0xee && starts(part, "Adobe")) {
            // APP14 describes the coded color representation and belongs to the encoder.
        } else if ((marker >= 0xe0 && marker <= 0xef) || marker == 0xfe) m.vendor = true;
    }
    require(partial || ended, "JPEG is missing its end-of-image marker");
    const auto trailer = ended ? data.subspan(i) : ByteView{};
    if (!trailer.empty()) {
        m.secondary = true;
        const auto scan = trailer.first(std::min<std::size_t>(trailer.size(), 65536));
        const std::string_view text(reinterpret_cast<const char*>(scan.data()), scan.size());
        if (text.find("ftyp") != text.npos || text.find("MotionPhoto") != text.npos) m.motion = true;
    }
    for (unsigned part = 1; part <= iccCount; ++part) {
        if (iccParts[part].empty()) { m.uncertain = true; m.icc.clear(); break; }
        m.icc.insert(m.icc.end(), iccParts[part].begin(), iccParts[part].end());
    }
    return m;
}
Metadata webpMetadata(ByteView data, std::uint64_t totalBytes) {
    require(data.size() >= 12 && starts(data, "RIFF") && starts(data.subspan(8), "WEBP"), "Invalid WebP container");
    const auto end = std::uint64_t(le32(data,4)) + 8;
    if (!totalBytes) totalBytes = data.size();
    require(end <= totalBytes && end >= 12, "Truncated WebP container");
    Metadata m;
    if (end != totalBytes) m.secondary = true;
    for (std::size_t i = 12; i < end;) {
        require(end - i >= 8, "Truncated WebP chunk");
        if (i + 8 > data.size()) break;
        auto type = data.subspan(i,4);
        const auto n = le32(data,i+4);
        require(std::uint64_t(n) + (n & 1) + 8 <= end - i, "Truncated WebP chunk payload");
        if (std::uint64_t(i) + 8 + n > data.size()) break;
        auto box = data.subspan(i+8,n);
        i += 8ull + n + (n & 1);
        if (starts(type, "EXIF")) attachExif(box, m);
        else if (starts(type, "XMP ")) attach(m.xmp, box, m);
        else if (starts(type, "ICCP")) attach(m.icc, box, m);
        else if (starts(type,"VP8 ") || starts(type,"VP8L") || starts(type,"VP8X") || starts(type,"ALPH") ||
                 starts(type,"ANIM") || starts(type,"ANMF")) {}
        else m.vendor = true;
    }
    return m;
}
Bytes decompressBox(ByteView data) {
    Bytes output;
    std::size_t available = data.size();
    auto nextIn = data.data();
    std::array<Byte, 16384> chunk{};
    auto* decoder = BrotliDecoderCreateInstance(nullptr, nullptr, nullptr);
    require(decoder != nullptr, "Cannot allocate Brotli box decoder");
    const auto release = [](BrotliDecoderState* state) { BrotliDecoderDestroyInstance(state); };
    const std::unique_ptr<BrotliDecoderState, decltype(release)> owner(decoder, release);
    for (;;) {
        std::size_t free = chunk.size();
        auto* next = chunk.data();
        auto result = BrotliDecoderDecompressStream(decoder, &available, &nextIn, &free, &next, nullptr);
        require(result == BROTLI_DECODER_RESULT_SUCCESS || result == BROTLI_DECODER_RESULT_NEEDS_MORE_OUTPUT,
                "Unreadable compressed JXL metadata box");
        require(output.size() + chunk.size() - free <= maxMetadata, "Compressed JXL metadata exceeds worker limits");
        output.insert(output.end(), chunk.begin(), chunk.begin() + (chunk.size() - free));
        if (result == BROTLI_DECODER_RESULT_SUCCESS) return output;
    }
}
Metadata jxlMetadata(ByteView data, std::uint64_t totalBytes) {
    Metadata m;
    if (data.size() >= 2 && data[0] == 0xff && data[1] == 0x0a) return m;
    if (!totalBytes) totalBytes = data.size();
    const auto partial = totalBytes > data.size();
    for (std::size_t i = 0; i < data.size();) {
        if (partial && data.size() - i < 8) break;
        require(data.size() - i >= 8, "Truncated JXL box");
        std::uint64_t length = be32(data,i);
        auto type = data.subspan(i+4,4);
        std::size_t header = 8;
        if (length == 1) {
            if (partial && data.size() - i < 16) break;
            require(data.size() - i >= 16, "Truncated extended JXL box");
            length = (std::uint64_t(be32(data,i+8)) << 32) | be32(data,i+12);
            header = 16;
        }
        if (!length) length = totalBytes - i;
        require(length >= header && length <= totalBytes - i, "Truncated JXL box payload");
        if (length > data.size() - i) break;
        auto box = data.subspan(i+header, static_cast<std::size_t>(length) - header);
        i += static_cast<std::size_t>(length);
        Bytes expanded;
        if (starts(type,"brob")) {
            if (box.size() < 4) { m.uncertain = true; continue; }
            type = box.first(4);
            try { expanded = decompressBox(box.subspan(4)); box = expanded; }
            catch (const std::exception&) { m.uncertain = true; continue; }
        }
        if (starts(type,"Exif")) {
            if (box.size() < 4 || be32(box,0) > box.size() - 4) m.uncertain = true;
            else attachExif(box.subspan(4ull + be32(box,0)), m);
        } else if (starts(type,"xml ")) attach(m.xmp, box, m);
        else if (starts(type,"jbrd")) m.reconstructable = true;
        else if (starts(type,"jxll") || starts(type,"ftyp") || starts(type,"JXL ") || starts(type,"jxlc") ||
                 starts(type,"jxlp") || starts(type,"jxli") || starts(type,"free")) {}
        else if (starts(type,"jumb") || starts(type,"gmap")) m.vendor = m.secondary = m.independentSecondary = true;
        else m.vendor = true;
    }
    return m;
}
}

Metadata readMetadata(ByteView data, const std::string& format, std::uint64_t totalBytes, std::size_t* loneDqtPadding) {
    auto m = format == "jpeg" ? jpegMetadata(data,totalBytes > data.size(),loneDqtPadding) :
        format == "webp" ? webpMetadata(data,totalBytes) : jxlMetadata(data,totalBytes);
    inspectMetadata(m);
    return m;
}

void inspectMetadata(Metadata& m) {
    readExif(m);
    inspectText(m);
#ifdef IMAGE_REDUCER_EXIV2_AUDIT
    auditRecognizedMetadata(m);
#endif
    if (m.uncertain) m.warnings.emplace_back("Some embedded metadata could not be read completely.");
    if (m.vendor || m.maker) m.warnings.emplace_back("Opaque vendor metadata may require the original file.");
    if (m.secondary) m.warnings.emplace_back("Secondary content requires exact preservation.");
}

unsigned exifOrientation(ByteView exif) {
    if (exif.empty()) return 1;
    try {
        Tiff t(exif);
        unsigned orientation = 1;
        t.walk(t.get(4,4), [&](Tiff::Entry e) {
            if (e.tag == 0x0112 && e.type == 3 && e.count == 1) orientation = t.get(e.value,2);
        });
        return orientation >= 1 && orientation <= 8 ? orientation : 1;
    } catch (const std::exception&) { return 1; }
}

bool preserveExifDensity(Bytes& exif, PixelDensity density, bool swapAxes) {
    constexpr unsigned xTag = 0x011a, yTag = 0x011b, unitTag = 0x0128;
    constexpr unsigned inch = 2, centimetre = 3;
    constexpr std::array<Byte,14> emptyExif{'I','I',42,0,8,0,0,0,0,0,0,0,0,0};
    try {
        Tiff t(exif.empty() ? ByteView(emptyExif) : ByteView(exif));
        const auto root = t.get(4,4);
        std::optional<Tiff::Entry> x, y, unit;
        std::vector<std::pair<unsigned,std::size_t>> entries;
        const auto nextField = t.walk(root, [&](Tiff::Entry e) {
            entries.emplace_back(e.tag,e.value - 8);
            auto* field = e.tag == xTag ? &x : e.tag == yTag ? &y : e.tag == unitTag ? &unit : nullptr;
            if (!field) return;
            require(!*field,"Duplicate EXIF resolution field");
            *field = e;
        });

        if (x || y || unit) {
            require(x && y && (!unit || (unit->type == 3 && unit->count == 1)), "Incomplete EXIF resolution");
            const auto units = unit ? t.get(unit->value,2) : inch;
            require(units == inch || units == centimetre, "Unsupported EXIF resolution unit");
            const auto matches = [&](Tiff::Entry field,std::uint32_t perMetre) {
                require(field.type == 5 && field.count == 1, "Invalid EXIF resolution");
                const std::size_t offset = t.get(field.value,4);
                const std::uint64_t numerator = t.get(offset,4), denominator = t.get(offset+4,4);
                const std::uint64_t targetNumerator = std::uint64_t(perMetre) * (units == inch ? 127 : 1);
                const std::uint64_t targetDenominator = units == inch ? 5000 : 100;
                if (!numerator || !denominator) return false;
                const auto actualDivisor = std::gcd(numerator,denominator);
                const auto targetDivisor = std::gcd(targetNumerator,targetDenominator);
                return numerator / actualDivisor == targetNumerator / targetDivisor &&
                    denominator / actualDivisor == targetDenominator / targetDivisor;
            };
            if (!matches(*x,density.x) || !matches(*y,density.y)) return false;
            if (swapAxes) {
                const auto xOffset = t.get(x->value,4), yOffset = t.get(y->value,4);
                t.put(exif,x->value,4,yOffset);
                t.put(exif,y->value,4,xOffset);
            }
            return true;
        }

        // Append IFD0 so existing EXIF values and subordinate directories keep their offsets.
        if (swapAxes) std::swap(density.x,density.y);
        entries.emplace_back(xTag,0);
        entries.emplace_back(yTag,0);
        entries.emplace_back(unitTag,0);
        std::sort(entries.begin(),entries.end());
        const auto newRoot = exif.empty() ? std::size_t(8) : ((exif.size() + 1) & ~std::size_t(1));
        const auto next = newRoot + 2 + 12 * entries.size();
        const auto values = next + 4;
        require(entries.size() <= 65535 && values + 16 <= maxMetadata, "EXIF resolution exceeds metadata limits");
        Bytes updated(t.data.begin(),t.data.end());
        updated.resize(values + 16);
        t.put(updated,4,4,static_cast<unsigned>(newRoot));
        t.put(updated,newRoot,2,static_cast<unsigned>(entries.size()));
        t.put(updated,next,4,t.get(nextField,4));
        auto dest = newRoot + 2;
        for (const auto& [tag,source] : entries) {
            if (source) std::copy_n(t.data.begin() + source,12,updated.begin() + dest);
            else {
                const bool isUnit = tag == unitTag;
                const auto value = values + (tag == yTag ? 8 : 0);
                t.put(updated,dest,2,tag);
                t.put(updated,dest+2,2,isUnit ? 3 : 5);
                t.put(updated,dest+4,4,1);
                t.put(updated,dest+8,4,0);
                if (isUnit) t.put(updated,dest+8,2,centimetre);
                else {
                    t.put(updated,dest+8,4,static_cast<unsigned>(value));
                    t.put(updated,value,4,tag == xTag ? density.x : density.y);
                    t.put(updated,value+4,4,100);
                }
            }
            dest += 12;
        }
        exif = std::move(updated);
        return true;
    } catch (const std::exception&) { return false; }
}

bool adjustMetadata(Metadata& m, Dimensions size, bool keepThumb, ByteView thumbnail) {
    bool lost = false;
    if (!m.exif.empty()) {
        try {
            Tiff t(m.exif);
            auto root = t.get(4,4);
            std::size_t exif = 0;
            const auto set = [&](Tiff::Entry e, unsigned value) {
                require(e.count == 1 && (e.type == 4 || (e.type == 3 && value <= 65535)), "Unsupported EXIF dimension field");
                t.put(m.exif, e.value, e.type == 3 ? 2 : 4, value);
            };
            auto next = t.walk(root, [&](Tiff::Entry e) {
                if (e.tag == 0x0112) set(e,1);
                if (e.tag == 0x0100) set(e,size.width);
                if (e.tag == 0x0101) set(e,size.height);
                if (e.tag == 0x8769) exif = t.get(e.value,4);
            });
            if (exif) t.walk(exif, [&](Tiff::Entry e) {
                if (e.tag == 0xa002) set(e,size.width);
                if (e.tag == 0xa003) set(e,size.height);
            });
            auto ifd1 = t.get(next,4);
            if (ifd1) {
                std::size_t offsetField = 0, lengthField = 0;
                unsigned thumbnailOffset = 0, oldLength = 0;
                std::vector<Tiff::Entry> geometry;
                t.walk(ifd1, [&](Tiff::Entry e) {
                    if (e.tag == 0x0201 && e.type == 4 && e.count == 1) { offsetField = e.value; thumbnailOffset = t.get(e.value,4); }
                    if (e.tag == 0x0202 && e.type == 4 && e.count == 1) { lengthField = e.value; oldLength = t.get(e.value,4); }
                    if (e.tag == 0x0112 || e.tag == 0x0100 || e.tag == 0x0101) geometry.push_back(e);
                });
                if (keepThumb && !thumbnail.empty() && offsetField && lengthField && thumbnailOffset && oldLength &&
                    thumbnailOffset <= m.exif.size() && oldLength <= m.exif.size() - thumbnailOffset &&
                    thumbnail.size() + m.exif.size() < 65527) {
                    const auto thumb = inspect(thumbnail).display();
                    for (auto e : geometry) set(e, e.tag == 0x0112 ? 1 : e.tag == 0x0100 ? thumb.width : thumb.height);
                    t.put(m.exif, offsetField,4,static_cast<unsigned>(m.exif.size()));
                    t.put(m.exif, lengthField,4,static_cast<unsigned>(thumbnail.size()));
                    std::fill_n(m.exif.begin() + thumbnailOffset, oldLength, Byte(0));
                    m.exif.insert(m.exif.end(), thumbnail.begin(), thumbnail.end());
                } else {
                    t.put(m.exif, next,4,0);
                    if (thumbnailOffset && oldLength && thumbnailOffset <= m.exif.size() && oldLength <= m.exif.size()-thumbnailOffset)
                        std::fill_n(m.exif.begin()+thumbnailOffset, oldLength, Byte(0));
                    lost |= keepThumb;
                }
            }
        } catch (const std::exception&) { m.exif.clear(); lost = true; }
    }
    if (!m.xmp.empty()) {
        if (m.xmp.size() > 1024 * 1024) { m.xmp.clear(); return true; }
        std::string xmp(m.xmp.begin(),m.xmp.end());
        const auto set = [&](const std::string& name, unsigned value) {
            const auto number = std::to_string(value);
            const std::regex attr("(" + name + "\\s*=\\s*[\"'])\\s*[0-9]+\\s*([\"'])");
            const std::regex element("(<" + name + "\\s*>)\\s*[0-9]+\\s*(</" + name + "\\s*>)");
            xmp = std::regex_replace(xmp, attr, "$01" + number + "$02");
            xmp = std::regex_replace(xmp, element, "$01" + number + "$02");
        };
        if (xmp.find("xmp:Thumbnails") != std::string::npos) {
            m.xmp.clear();
            return true;
        }
        set("tiff:Orientation",1);
        set("tiff:ImageWidth",size.width);
        set("tiff:ImageLength",size.height);
        set("exif:PixelXDimension",size.width);
        set("exif:PixelYDimension",size.height);
        m.xmp.assign(xmp.begin(),xmp.end());
    }
    return lost;
}
}
