#include "image.hpp"
#include <exiv2/exiv2.hpp>
#include <exiv2/photoshop.hpp>
#include <string_view>

namespace ir {
// The prototype asks a separate parser to interpret recognized fields, while keeping
// the original container inventory responsible for opaque boxes, offsets and trailers.
void auditRecognizedMetadata(Metadata& m) {
    try {
        if (!m.exif.empty()) {
            Exiv2::ExifData fields;
            if (Exiv2::ExifParser::decode(fields, m.exif.data(), m.exif.size()) == Exiv2::invalidByteOrder)
                m.uncertain = true;
            for (const auto& field : fields) {
                if (field.groupName() == "GPSInfo") m.gps = true;
                if (field.key() == "Exif.Photo.MakerNote") m.maker = true;
            }
        }
        if (!m.xmp.empty()) {
            Exiv2::XmpData fields;
            if (Exiv2::XmpParser::decode(fields, std::string(m.xmp.begin(), m.xmp.end())) != 0) m.uncertain = true;
            for (const auto& field : fields) {
                const auto key = field.key();
                if (key.find("GPS") != key.npos) m.gps = true;
                if (key.find("Thumbnails") != key.npos) m.thumbnail = true;
            }
        }
        constexpr std::string_view header{"Photoshop 3.0\0", 14};
        if (m.iptc.size() > header.size()) {
            const Exiv2::byte* record = nullptr;
            uint32_t offset = 0, length = 0;
            auto status = Exiv2::Photoshop::locateIptcIrb(m.iptc.data() + header.size(),
                m.iptc.size() - header.size(), &record, offset, length);
            if (status == 0) {
                Exiv2::IptcData fields;
                if (Exiv2::IptcParser::decode(fields, record + offset, length) != 0) m.uncertain = true;
            } else if (status < 0) m.uncertain = true;
        }
    } catch (const Exiv2::Error&) {
        m.uncertain = true;
    }
}
}
