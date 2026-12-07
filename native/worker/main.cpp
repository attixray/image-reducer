#include "image.hpp"
#include <algorithm>
#include <array>
#include <bit>
#include <cerrno>
#include <cmath>
#include <fcntl.h>
#include <fstream>
#include <functional>
#include <iostream>
#include <mutex>
#include <nlohmann/json.hpp>
#include <optional>
#include <string_view>
#include <thread>
#ifdef _WIN32
#include <io.h>
#include <windows.h>
#else
#include <sys/stat.h>
#include <unistd.h>
#endif

namespace ir {
namespace {
using Json = nlohmann::json;
using ReportProgress = std::function<void(Json)>;

unsigned codecThreadCount(const Json& request) {
    const auto field = request.find("codecThreads");
    if (field == request.end()) return 1;
    constexpr auto invalid = "codecThreads must be a positive integer";
    require(field->is_number_integer() &&
        (field->is_number_unsigned() || field->get<std::int64_t>() > 0),invalid);
    const auto requested = field->get<std::uint64_t>();
    require(requested > 0,invalid);
    if (requested == 1) return 1;
    auto available = std::max(1u,std::thread::hardware_concurrency());
#ifdef _WIN32
    DWORD_PTR processMask = 0, systemMask = 0;
    GROUP_AFFINITY threadAffinity{};
    if (GetThreadGroupAffinity(GetCurrentThread(),&threadAffinity)) {
        auto mask = threadAffinity.Mask;
        if (GetProcessAffinityMask(GetCurrentProcess(),&processMask,&systemMask) && processMask != 0)
            mask &= processMask;
        if (mask != 0) available = static_cast<unsigned>(std::popcount(mask));
    }
#endif
    return static_cast<unsigned>(std::min<std::uint64_t>(requested,available));
}

Path pathFromUtf8(const std::string& utf8) {
    require(!utf8.empty() && utf8.find('\0') == std::string::npos,"Invalid request path");
    return Path(std::u8string_view(reinterpret_cast<const char8_t*>(utf8.data()),utf8.size()));
}
#ifdef _WIN32
Path nativePath(const Path& path) {
    const auto value = path.native();
    if (value.starts_with(L"\\\\?\\")) return path;
    require(!value.starts_with(L"\\\\.\\"),"Device paths are unsupported");
    auto absolute = std::filesystem::absolute(path).lexically_normal().make_preferred().native();
    if (absolute.starts_with(L"\\\\")) return Path(L"\\\\?\\UNC\\" + absolute.substr(2));
    return Path(L"\\\\?\\" + absolute);
}
#else
Path nativePath(const Path& path) { return path; }
#endif
constexpr std::uint64_t thumbnailFileLimit = 24 * 1024 * 1024;
constexpr std::uint64_t thumbnailPixelLimit = 32'000'000;

Bytes readFile(const Path& path,const Stop& stop,std::uint64_t limit = fileLimit) {
    std::ifstream input(nativePath(path),std::ios::binary | std::ios::ate);
    require(bool(input),"Cannot open image for reading");
    const auto length = input.tellg();
    require(length > 0 && static_cast<std::uint64_t>(length) <= limit,"Image is empty or exceeds the worker file budget");
    input.seekg(0);
    Bytes result(static_cast<std::size_t>(length));
    constexpr std::size_t block = 1024 * 1024;
    for (std::size_t i=0;i<result.size();i+=block) {
        stop.check();
        const auto count = std::min(block,result.size()-i);
        input.read(reinterpret_cast<char*>(result.data()+i),static_cast<std::streamsize>(count));
        require(bool(input),"Image was truncated or became unreadable");
    }
    return result;
}
void readInspectionBytes(std::ifstream& input, std::uint64_t offset, std::span<Byte> bytes, const Stop& stop) {
    stop.check();
    input.seekg(static_cast<std::streamoff>(offset),std::ios::beg);
    input.read(reinterpret_cast<char*>(bytes.data()),static_cast<std::streamsize>(bytes.size()));
    require(bool(input),"Image became unreadable during inspection");
}

std::uint64_t riffLength(ByteView bytes, std::size_t offset) {
    return std::uint64_t(bytes[offset]) | (std::uint64_t(bytes[offset+1]) << 8) |
           (std::uint64_t(bytes[offset+2]) << 16) | (std::uint64_t(bytes[offset+3]) << 24);
}

void inspectWebpOrientation(std::ifstream& input, ByteView head, Info& info, const Stop& stop) {
    constexpr Byte exifFlag = 0x08;
    if (!info.headerLimited || info.format != "webp" || !info.metadata.exif.empty() || head.size() <= 20 ||
        std::string_view(reinterpret_cast<const char*>(head.data()+12),4) != "VP8X" || (head[20] & exifFlag) == 0) return;

    // WebP can put EXIF after the compressed image. Skip chunk payloads while looking for orientation.
    const auto end = riffLength(head,4) + 8;
    constexpr std::string_view exifPrefix{"Exif\0\0",6};
    constexpr std::uint64_t exifLimit = 1024 * 1024;
    std::array<Byte,8> chunk{};
    std::uint64_t offset = 12;
    for (unsigned count = 0; offset + chunk.size() <= end && count < 256; ++count) {
        if (offset + chunk.size() <= head.size())
            std::copy_n(head.data() + static_cast<std::size_t>(offset),chunk.size(),chunk.begin());
        else readInspectionBytes(input,offset,chunk,stop);
        const auto size = riffLength(chunk,4);
        const auto payload = offset + chunk.size();
        const auto next = payload + size + (size & 1);
        require(next <= end,"Truncated WebP chunk payload");
        if (std::string_view(reinterpret_cast<const char*>(chunk.data()),4) == "EXIF") {
            if (size == 0 || size > exifLimit) return;
            Bytes exif(static_cast<std::size_t>(size));
            readInspectionBytes(input,payload,exif,stop);
            ByteView data(exif);
            if (std::string_view(reinterpret_cast<const char*>(data.data()),data.size()).starts_with(exifPrefix))
                data = data.subspan(exifPrefix.size());
            info.orientation = exifOrientation(data);
            info.metadata.exif.assign(data.begin(),data.end());
            return;
        }
        offset = next;
    }
}

Info inspectFile(const Path& path,const Stop& stop) {
    std::ifstream input(nativePath(path),std::ios::binary | std::ios::ate);
    require(bool(input),"Cannot open source for inspection");
    const auto length = input.tellg();
    require(length > 0 && static_cast<std::uint64_t>(length) <= fileLimit,"Image is empty or exceeds the worker file budget");
    constexpr std::uint64_t initialSize = 4096;
    const auto total = static_cast<std::uint64_t>(length);
    const auto limit = std::min<std::uint64_t>(headerByteLimit,total);
    Bytes head;
    Info result;
    for (auto size = std::min(initialSize,limit);; size = std::min(size*4,limit)) {
        const auto buffered = head.size();
        head.resize(static_cast<std::size_t>(size));
        readInspectionBytes(input,buffered,std::span(head).subspan(buffered),stop);
        if (isHeif(head)) return inspectHeifFile(input,head,total,stop);
        try {
            result = inspect(head,total);
            break;
        } catch (const std::runtime_error& error) {
            if (size != limit) continue;
            if (size < total && head[0] == 0xff && head[1] == 0xd8 &&
                std::string_view(error.what()) == "Premature end of JPEG file")
                throw std::runtime_error("JPEG header could not be verified within the Review read limit.");
            throw;
        }
    }
    inspectWebpOrientation(input,head,result,stop);
    return result;
}
void ensureStage(const Path& path) {
    require(path.is_absolute(),"The assigned staging directory must be an absolute path");
#ifdef _WIN32
    auto attrs = GetFileAttributesW(nativePath(path).c_str());
    require(attrs != INVALID_FILE_ATTRIBUTES && (attrs & FILE_ATTRIBUTE_DIRECTORY) && !(attrs & FILE_ATTRIBUTE_REPARSE_POINT),
        "The assigned staging directory is unavailable or linked");
#else
    require(std::filesystem::is_directory(std::filesystem::symlink_status(path)),
        "The assigned staging directory is unavailable or linked");
#endif
}
void writeFile(const Path& path,ByteView bytes,const Stop& stop,bool reserved = false) {
    require(!bytes.empty() && bytes.size() <= fileLimit,"Encoded image exceeds worker file budget");
    stop.check();
#ifdef _WIN32
    struct File {
        HANDLE handle;
        ~File() { if (handle != INVALID_HANDLE_VALUE) CloseHandle(handle); }
    } out{CreateFileW(nativePath(path).c_str(),GENERIC_WRITE,reserved ? FILE_SHARE_READ | FILE_SHARE_WRITE : 0,
        nullptr,reserved ? OPEN_EXISTING : CREATE_NEW,FILE_FLAG_OPEN_REPARSE_POINT,nullptr)};
    require(out.handle != INVALID_HANDLE_VALUE,"Cannot open assigned staging file for writing");
    if (reserved) {
        BY_HANDLE_FILE_INFORMATION info{};
        require(GetFileInformationByHandle(out.handle,&info) &&
            !(info.dwFileAttributes & (FILE_ATTRIBUTE_REPARSE_POINT | FILE_ATTRIBUTE_DIRECTORY | FILE_ATTRIBUTE_DEVICE)) &&
            info.nFileSizeHigh == 0 && info.nFileSizeLow == 0,"The reserved staging file is not an empty regular file");
    }
#else
    const int flags = reserved ? O_NOFOLLOW|O_NONBLOCK : O_CREAT|O_EXCL;
    struct File { int fd; ~File() { if (fd >= 0) close(fd); } } out{open(path.c_str(),O_WRONLY|O_CLOEXEC|flags,0600)};
    require(out.fd >= 0,"Cannot open assigned staging file for writing");
    if (reserved) {
        struct stat info{};
        require(fstat(out.fd,&info) == 0 && S_ISREG(info.st_mode) && info.st_size == 0,
            "The reserved staging file is not an empty regular file");
    }
#endif
    constexpr std::size_t block = 1024 * 1024;
    for (std::size_t offset=0;offset<bytes.size();) {
        stop.check();
        const auto count = std::min(block,bytes.size()-offset);
#ifdef _WIN32
        DWORD written = 0;
        require(WriteFile(out.handle,bytes.data()+offset,static_cast<DWORD>(count),&written,nullptr) && written != 0,
            "Cannot write assigned staging file");
#else
        const auto written = write(out.fd,bytes.data()+offset,count);
        if (written < 0 && errno == EINTR) continue;
        require(written > 0,"Cannot write assigned staging file");
#endif
        offset += static_cast<std::size_t>(written);
    }
#ifdef _WIN32
    require(FlushFileBuffers(out.handle) != 0,"Cannot flush staging file");
#else
    require(fsync(out.fd) == 0,"Cannot flush staging file");
#endif
}
struct Settings {
    std::string resolution, format, privacy, filter;
    unsigned width, height;
    double megapixel;
    int minimumPixelReduction;
    bool requireLimits, minimumPixelReductionEnabled, force, lossy, pngLossy, preserve, strict, thumbnail, archive, fullVerification, fastSavingsEstimate;
    double originalSavings, savingsEstimateMargin;
    std::optional<double> fullSavings;
    Encoding encoding;
    explicit Settings(const Json& p)
        : resolution(p.value("resolution",std::string("keep"))), format(p.value("outputFormat",std::string("original"))),
          privacy(p.value("privacy",std::string("none"))), filter(p.value("filter",std::string("lanczos3"))),
          width(limit<unsigned>(p,"widthLimit")), height(limit<unsigned>(p,"heightLimit")), megapixel(limit<double>(p,"megapixelLimit")),
          minimumPixelReduction(p.value("minimumPixelReduction",20)), requireLimits(p.value("requireLimits",false)),
          minimumPixelReductionEnabled(p.value("minimumPixelReductionEnabled",false)), force(p.value("forceFormat",false)),
          lossy(p.value("allowLossyFullJxl",false)), pngLossy(p.value("allowLossyPngJxl",false)), preserve(p.value("preserveMetadata",true)),
          strict(p.value("coverage",std::string("strict")) == "strict"), thumbnail(p.value("preserveThumbnail",true)),
          archive(p.value("archiveMotion",false)), fullVerification(p.value("fullVerification",true)),
          fastSavingsEstimate(p.value("fastSavingsEstimate",false)), originalSavings(percentage(p,"originalSavings",10)),
          savingsEstimateMargin(percentage(p,"savingsEstimateMargin",15)),
          fullSavings(p.contains("fullSavings") && p.at("fullSavings").is_null()
              ? std::nullopt : std::optional<double>{percentage(p,"fullSavings",10)}),
          encoding{p.value("jpegQuality",92),p.value("webpQuality",90),p.value("jxlQuality",90),
          p.value("jxlEffort",7),p.value("progressive",false),p.value("optimizeHuffman",true),p.value("subsampling",std::string("444")) == "420"} {
        require(resolution == "keep" || resolution == "resize","Unknown resolution setting");
        require(minimumPixelReduction >= 0 && minimumPixelReduction <= 100,"Invalid pixel count reduction percentage");
        require(format == "original" || format == "jpeg" || format == "jxl","Unknown output format");
        require(privacy == "none" || privacy == "gps" || privacy == "all","Unknown metadata privacy setting");
        require(filter == "lanczos3" || filter == "bilinear" || filter == "box","Unknown resampling filter");
        require(encoding.jpegQuality >= 0 && encoding.jpegQuality <= 100 && encoding.webpQuality >= 0 && encoding.webpQuality <= 100 &&
            encoding.jxlQuality >= 0 && encoding.jxlQuality <= 100 && encoding.effort >= 1 && encoding.effort <= 9,"Invalid encoder quality or effort");
    }
    Dimensions target(Dimensions source) const {
        return resolution == "resize" ? limitedDimensions(source,width,height,megapixel) : source;
    }
    bool meetsPixelReduction(Dimensions source, Dimensions resized) const {
        return requireLimits || !minimumPixelReductionEnabled ||
            std::uint64_t(resized.width) * resized.height * 100 < std::uint64_t(source.width) * source.height * (100 - minimumPixelReduction);
    }
private:
    static double percentage(const Json& p,const char* key,double fallback) {
        const auto value = p.value(key,fallback);
        require(std::isfinite(value) && value >= 0 && value <= 100,"Invalid size savings percentage");
        return value;
    }

    template <typename T> static T limit(const Json& input,std::string_view key) {
        auto i = input.find(key);
        if (i == input.end() || i->is_null()) return 0;
        auto number = i->get<double>();
        require(std::isfinite(number) && number > 0 && number <= 1e9,"Invalid resolution limit");
        return i->get<T>();
    }
};

bool privacyClear(const Info& info,const std::string& privacy) {
    if (privacy == "none") return true;
    const auto& m = info.metadata;
    if (info.headerLimited || m.uncertain || m.secondary || m.motion || m.vendor || m.reconstructable || m.thumbnail || m.gps || m.maker ||
        !m.xmp.empty() || !m.iptc.empty()) return false;
    return m.exif.empty() && (m.icc.empty() || m.icc == srgbProfile());
}
Json inspection(const Info& info,const Settings& settings) {
    const auto& m = info.metadata;
    auto warnings = m.warnings;
    if (info.headerLimited) warnings.emplace_back("Review reads a bounded header and checks remaining content during processing.");
    if (info.cmyk) warnings.emplace_back(info.invertedInk && !m.icc.empty() ?
        "RGB re-encoding converts Adobe CMYK/YCCK through its source ICC profile to tagged sRGB." :
        "CMYK/YCCK without a usable ICC profile and known channel interpretation requires the original or a reversible route.");
    if (info.hdr || info.floating) warnings.emplace_back("The source's HDR or floating-point representation requires an unchanged or reversible output.");
    if (info.bits > 8 && !info.floating) warnings.emplace_back("Pixel-based output requires JPEG XL to retain the source precision.");
    if (info.jpegDqtPadding) warnings.emplace_back("The JPEG header has one extra byte. Conversion requires byte-for-byte JPEG reconstruction.");
    if (info.pngLosslessOnly()) warnings.emplace_back("Indexed-color, transparent and 16-bit PNGs require full-resolution lossless encoding.");
    if (m.thumbnail && !settings.thumbnail) warnings.emplace_back("A pixel re-encode can omit the source thumbnail under this profile.");
    if (settings.privacy == "gps" && !privacyClear(info,settings.privacy))
        warnings.emplace_back("GPS-safe re-encoding can omit embedded descriptive metadata that cannot be sanitized independently.");
    const auto display = info.display();
    const auto [w,h] = display;
    return Json{{"format",info.format},{"width",w},{"height",h},{"orientation",info.orientation},{"bits",info.bits},
        {"mandatoryResizeOnly",settings.requireLimits && settings.target(display) != display},
        {"estimatedMemoryBytes",std::uint64_t(w)*h*24},{"animated",info.animated},{"alpha",info.alpha},
        {"pngLosslessOnly",info.pngLosslessOnly()},{"jpegReversibleOnly",info.jpegDqtPadding != 0},
        {"hdr",info.hdr},{"sourceOnly",info.sourceOnly},
        {"motion",m.motion},{"secondary",m.secondary},{"metadataPresent",m.hasDescriptive() || !m.icc.empty()},
        // Arbitrary source codestreams, padding, thumbnails and profiles can carry uninspected data.
        // Only fresh, allow-listed encoder output is eligible when the profile requires removal.
        {"privacyClear",settings.privacy == "none"},{"sourceEligible",true},{"reconstructable",m.reconstructable},
        {"headerLimited",info.headerLimited},
        {"warnings",std::move(warnings)}};
}

struct PreparedMetadata { Metadata metadata; bool loss = false; bool densityPreserved = true; };
PreparedMetadata outputMetadata(const Info& original,const Image& image,const std::string& target,const Settings& settings,const Stop& stop) {
    if (!settings.preserve) return {};
    if (settings.privacy != "none") {
        // GPS-only filtering cannot claim preservation of unrelated unparsed content.
        return {{},settings.privacy == "gps" && original.metadata.hasDescriptive()};
    }
    auto m = original.metadata;
    bool loss = m.uncertain || (settings.strict && (m.vendor || m.maker)) ||
        (original.containerThumbnail && (settings.strict || settings.thumbnail));
    if (target != "jpeg" && !m.iptc.empty()) { m.iptc.clear(); loss = true; }
    auto fit = [&](Bytes& data,std::size_t limit) {
        if (data.size() > limit) { data.clear(); loss = true; }
    };
    if (target == "jpeg") { fit(m.exif,65527); fit(m.xmp,65504); }
    Bytes thumb;
    if (m.thumbnail && settings.thumbnail && !m.exif.empty()) {
        try {
            auto t = toSrgb(resize(image,limitedDimensions(image.size,256,256,0),"bilinear",stop),stop);
            t.bits = 8;
            for (std::size_t i=3;i<t.samples.size();i+=4) t.samples[i] = 65535;
            thumb = encode(t,"jpeg",Encoding{75},false,{},stop);
        } catch (const Canceled&) { throw; }
        catch (const std::exception&) { loss = true; }
    }
    loss |= adjustMetadata(m,image.size,settings.thumbnail,thumb);
    const bool densityPreserved = !m.pixelsPerMetre ||
        preserveExifDensity(m.exif,*m.pixelsPerMetre,original.orientation >= 5 && original.orientation <= 8);
    return {std::move(m),loss || !densityPreserved,densityPreserved};
}
bool metadataSame(const Metadata& expected,const Metadata& actual) {
    return expected.exif == actual.exif && expected.xmp == actual.xmp && expected.iptc == actual.iptc && !actual.uncertain;
}
std::string extension(const std::string& format) { return format == "jpeg" ? "jpg" : format; }

enum class ProcessMode { Candidates, OriginalOnly, Thumbnail };

struct SavingsEstimateContext {
    bool originalAvailable = false;
    bool protectMetadata = true;
};

std::vector<std::string> reservedStageFiles(const Json& request) {
    auto names = request.at("stageFiles").get<std::vector<std::string>>();
    require(!names.empty() && names.size() <= 3,"Invalid staging file count");
    for (auto name = names.begin(); name != names.end(); ++name) {
        require(name->size() == 47 && name->starts_with(".ImgReduce-") && name->ends_with(".tmp") &&
            std::string_view(*name).substr(11,32).find_first_not_of("0123456789abcdef") == std::string_view::npos &&
            std::find(names.begin(),name,*name) == name,"Invalid assigned staging file name");
    }
    return names;
}

class Pipeline {
public:
    Pipeline(Path dir,const Settings& settings,const Stop& stop,bool preview,const ReportProgress& reportProgress,
        std::vector<std::string> reservedFiles,SavingsEstimateContext estimateContext)
        : dir_(std::move(dir)), settings_(settings), stop_(stop), preview_(preview), reportProgress_(reportProgress),
          reservedFiles_(std::move(reservedFiles)), estimateContext_(estimateContext) {}
    Json run(const Path& path,ProcessMode mode) {
        const bool thumbnail = mode == ProcessMode::Thumbnail;
        if (mode != ProcessMode::OriginalOnly || preview_) ensureStage(dir_);
        phase("readSource");
        const auto original = readFile(path,stop_,thumbnail ? thumbnailFileLimit : fileLimit);
        auto info = inspect(original);
        if (thumbnail && (info.animated || info.hdr || info.floating || info.sourceOnly || pixelCount(info.size) > thumbnailPixelLimit))
            return finish();
        const bool protectedContainer = info.isHeif() && (info.animated || info.hdr || info.sourceOnly ||
            (info.metadata.secondary && !preview_));
        Image image;
        if (!protectedContainer)
            image = info.isHeif() ? decodeHeif(original,info,stop_) : decode(original,info,stop_);
        std::optional<Bytes> embeddedJpeg;
        if (!thumbnail && info.format == "jxl" && info.metadata.reconstructable && !info.animated) {
            embeddedJpeg = reconstructJpeg(original,stop_);
            const auto embedded = inspect(*embeddedJpeg);
            info.metadata.motion |= embedded.metadata.motion;
            if (embedded.metadata.secondary && !info.metadata.secondary)
                info.metadata.warnings.emplace_back("Reconstructed JPEG contains protected secondary content.");
            info.metadata.secondary |= embedded.metadata.secondary;
        }
        result_["sourceInfo"] = inspection(info,settings_);
        warnings_ = result_["sourceInfo"]["warnings"].get<std::vector<std::string>>();
        if (protectedContainer || info.sourceOnly || (info.isHeif() && info.hdr)) return finish();
        std::optional<Image> normalized;
        std::exception_ptr pixelError;
        const auto pixels = [&]() -> const Image& {
            require(!info.hdr && !info.floating,"The source's HDR or floating-point pixel representation is unsupported for transformations");
            if (pixelError) std::rethrow_exception(pixelError);
            if (!normalized) {
                try {
                    if (info.cmyk) image = cmykToSrgb(std::move(image),info.invertedInk,stop_);
                    else verifyIcc(image.icc,image.channels);
                    normalized = orient(std::move(image),info.orientation,stop_);
                } catch (...) { pixelError = std::current_exception(); throw; }
            }
            return *normalized;
        };
        if (thumbnail) {
            const auto& input = pixels();
            const auto size = limitedDimensions(input.size,320,240,0);
            if (size == input.size) addPreview(result_,"sourcePreview","thumbnail",input);
            else addPreview(result_,"sourcePreview","thumbnail",resize(input,size,"bilinear",stop_));
            return finish();
        }
        if (preview_) {
            phase("sourcePreview");
            try { addPreview(result_,"sourcePreview","source",pixels()); }
            catch (const Canceled&) { throw; }
            catch (const std::exception& e) { warn("Preview unavailable",e); }
            if (reportProgress_ && result_.contains("sourcePreview"))
                reportProgress_(Json{{"progress","sourcePreviewReady"},{"sourcePreview",result_["sourcePreview"]}});
        }
        if (mode == ProcessMode::OriginalOnly || info.animated) return finish();
        const auto format = settings_.format == "original" ? info.format : settings_.format;
        if (info.format == "png" && format != "jxl") return finish();
        if (info.isHeif() && (format == info.format || (format == "jpeg" && (info.alpha || info.bits > 8)))) return finish();
        const auto originalPrivacy = settings_.privacy == "none";
        const auto display = info.display();
        const auto target = settings_.target(display);
        const bool needsResize = target != display;
        const bool fullResolutionEligible = !settings_.requireLimits || !needsResize;
        bool reversible = false;
        const bool canArchiveMotion = !info.metadata.motion || settings_.archive;
        if (fullResolutionEligible && format == "jxl" && info.format == "jpeg" && canArchiveMotion && originalPrivacy) {
            reversible = attempt("Reversible JPEG XL",[&] {
                auto bytes = reversibleJxl(original,settings_.encoding.effort,info.colorChannels == 1,stop_);
                const auto stage = stageFile("reversible","jxl",bytes);
                auto readback = readFile(dir_/stage,stop_);
                auto saved = inspect(readback);
                require(saved.format == "jxl" && saved.display() == info.display(),"Reversible output changed its dimensions or orientation");
                auto reconstructed = reconstructJpeg(readback,stop_,original.size());
                require(reconstructed == original,"JPEG reconstruction failed the complete byte comparison");
                auto c = candidate(stage,saved,"reversible",readback.size(),false,true,originalPrivacy);
                if (preview_) {
                    phase("candidatePreview");
                    try { addPreview(c,"preview","reversible",orient(decode(readback,saved,stop_),saved.orientation,stop_)); }
                    catch (const Canceled&) { throw; }
                    catch (const std::exception& e) { warn("Preview unavailable",e); }
                }
                candidates_.push_back(std::move(c));
            });
        }
        // The extra byte can only be carried into an output by verified JPEG reconstruction.
        if (info.jpegDqtPadding) return finish();
        bool restored = false;
        if (fullResolutionEligible && format == "jpeg" && embeddedJpeg && !info.metadata.independentSecondary && originalPrivacy) {
            restored = attempt("Restored JPEG",[&] {
                const auto stage = stageFile("restored","jpeg",*embeddedJpeg);
                auto readback = readFile(dir_/stage,stop_);
                require(readback == *embeddedJpeg,"Staged restoration differs from the reconstructed JPEG");
                auto saved = inspect(readback);
                require(saved.format == "jpeg" && saved.display() == info.display(),"Reconstructed JPEG changed its dimensions or orientation");
                auto verification = decode(readback,saved,stop_);
                const auto& after = saved.metadata;
                const auto& before = info.metadata;
                require(!before.secondary || (after.secondary && (!before.motion || after.motion) &&
                    (before.xmp.empty() || before.xmp == after.xmp)),"Reconstruction did not preserve protected secondary content");
                const bool metadataLoss = settings_.preserve &&
                    ((!before.exif.empty() && before.exif != after.exif) || (!before.xmp.empty() && before.xmp != after.xmp) ||
                    (!before.iptc.empty() && before.iptc != after.iptc) || (before.thumbnail && !after.thumbnail) ||
                    before.uncertain || (settings_.strict && before.vendor));
                auto c = candidate(stage,saved,"restored",readback.size(),metadataLoss,true,true);
                if (preview_) {
                    phase("candidatePreview");
                    try { addPreview(c,"preview","restored",orient(std::move(verification),saved.orientation,stop_)); }
                    catch (const Canceled&) { throw; }
                    catch (const std::exception& e) { warn("Preview unavailable",e); }
                }
                candidates_.push_back(std::move(c));
            });
        }
        if (info.metadata.secondary) {
            if (!fullResolutionEligible)
                warnings_.emplace_back("Protected secondary content requires full resolution, which exceeds a mandatory resolution limit.");
            else if (!reversible && !restored)
                warnings_.emplace_back("Only the original is eligible because secondary content could not be verified in any different output.");
            return finish();
        }
        if (info.hdr || info.floating) return finish();
        if (fullResolutionEligible && !originalPrivacy && info.format == "jpeg" && format == "jpeg" && info.orientation == 1 &&
            !info.cmyk && info.metadata.icc.empty()) {
            attempt("Metadata-filtered JPEG",[&] {
                const auto bytes = stripJpegMarkers(original,stop_);
                const auto stage = stageFile("pixelLossless","jpeg",bytes);
                const auto readback = readFile(dir_/stage,stop_);
                require(bytes == readback,"Filtered JPEG changed after staging");
                const auto saved = inspect(readback);
                require(saved.display() == info.display() && saved.orientation == 1 && privacyClear(saved,settings_.privacy),
                    "The filtered JPEG could not be verified");
                const auto verified = decode(readback,saved,stop_);
                require(verified.samples == pixels().samples,"JPEG coefficient transfer changed decoded samples");
                const bool lost = settings_.privacy == "gps" && settings_.preserve && info.metadata.hasDescriptive();
                auto c = candidate(stage,saved,"pixelLossless",bytes.size(),lost,true,true);
                if (preview_) {
                    phase("candidatePreview");
                    addPreview(c,"preview","pixelLossless",verified);
                }
                candidates_.push_back(std::move(c));
            });
        }
        const auto emit = [&](const std::string& kind,bool lossless,bool resized) {
            attempt(kind,[&] {
                const auto& input = pixels();
                require(format != "jpeg" || !input.transparent(),"JPEG would discard actual transparency");
                require(format == "jxl" || input.bits <= 8,"The selected output would reduce source precision");
                const bool convertColor = settings_.privacy != "none" || (format == "webp" && input.channels == 1);
                std::optional<Image> transformed;
                if (resized) transformed = resize(input,target,settings_.filter,stop_);
                if (convertColor) {
                    if (!transformed) transformed = input;
                    *transformed = toSrgb(std::move(*transformed),stop_);
                }
                const auto& processed = transformed ? *transformed : input;
                auto prepared = outputMetadata(info,processed,format,settings_,stop_);
                constexpr auto densityWarning = "PNG pixel density could not be preserved in the EXIF resolution fields.";
                if (!prepared.densityPreserved && std::ranges::find(warnings_,densityWarning) == warnings_.end())
                    warnings_.emplace_back(densityWarning);
                if (resized && format == "jxl" && skipEstimatedResize(info,original.size(),processed,prepared.metadata))
                    return;
                auto bytes = encode(processed,format,settings_.encoding,lossless,prepared.metadata,stop_);
                const auto stage = stageFile(kind,format,bytes);
                auto readback = readFile(dir_/stage,stop_);
                require(readback == bytes,"Encoded output changed after staging");
                auto saved = inspect(readback);
                require(saved.format == format && !saved.animated && saved.display() == processed.size && saved.orientation == 1,
                    "Encoded output format, orientation or dimensions did not verify");
                require(format != "jxl" || saved.bits == processed.bits,"Encoded JPEG XL lost source precision");
                require(processed.icc.empty() || processed.icc == saved.metadata.icc,"Encoded output did not retain the requested ICC profile");
                // Resizing can create samples between representable output levels.
                const auto depth = format == "jxl" ? processed.bits : 8;
                const auto maximum = (1u << depth) - 1;
                const auto quantize = [maximum](unsigned x) { return (x * maximum + 32767u) / 65535u; };
                const auto allChannels = lossless || (format == "jxl" && settings_.encoding.jxlQuality == 100);
                std::optional<Image> verification;
                if (settings_.fullVerification || preview_ || allChannels || info.alpha || saved.alpha) {
                    verification = decode(readback,saved,stop_);
                    for (std::size_t i = allChannels ? 0 : 3; i < processed.samples.size(); i += allChannels ? 1 : 4) {
                        if (i % 8192 < 4) stop_.check();
                        require(quantize(processed.samples[i]) == quantize(verification->samples[i]),
                            allChannels ? "Lossless pixel verification failed" : "Encoded alpha coverage did not verify");
                    }
                }
                const bool clear = privacyClear(saved,settings_.privacy);
                require(settings_.privacy == "none" || clear,"Requested metadata removal could not be verified in the emitted file");
                auto metadataLoss = settings_.preserve && (prepared.loss || !metadataSame(prepared.metadata,saved.metadata) ||
                    (settings_.thumbnail && info.metadata.thumbnail && !saved.metadata.thumbnail));
                auto c = candidate(stage,saved,kind,readback.size(),metadataLoss,true,clear);
                if (preview_) {
                    phase("candidatePreview");
                    try { addPreview(c,"preview",kind,*verification); }
                    catch (const Canceled&) { throw; }
                    catch (const std::exception& e) { warn("Preview unavailable",e); }
                }
                candidates_.push_back(std::move(c));
            });
        };
        if (fullResolutionEligible) {
            if (!reversible && format == "jxl" && (info.format != "jxl" || !originalPrivacy))
                emit("pixelLossless",true,false);
            if (format == "webp" && !originalPrivacy) emit("pixelLossless",true,false);
            if (!restored && format == "jpeg" && settings_.force && (info.format != "jpeg" || !originalPrivacy))
                emit("fullLossy",false,false);
        }
        const bool comparePng = info.format == "png" && settings_.pngLossy && !info.pngLosslessOnly() &&
            fullResolutionEligible && !candidates_.empty(); // The verified full-resolution lossless result is the baseline.
        if (needsResize && !info.pngLosslessOnly()) {
            if (settings_.meetsPixelReduction(display,target)) emit("resized",false,true);
            else warnings_.push_back("Resizing skipped because the pixel count would not drop by more than " +
                std::to_string(settings_.minimumPixelReduction) + "%.");
        }
        const bool compareOther = info.format != "png" && settings_.lossy && settings_.resolution == "keep";
        if ((comparePng || compareOther) && format == "jxl" && settings_.encoding.jxlQuality < 100)
            emit("fullLossy",false,false);
        return finish();
    }
private:
    Path dir_;
    const Settings& settings_;
    const Stop& stop_;
    bool preview_;
    const ReportProgress& reportProgress_;
    const std::vector<std::string> reservedFiles_;
    const SavingsEstimateContext estimateContext_;
    std::size_t nextFile_ = 0;
    Json result_ = Json::object(), candidates_ = Json::array();
    std::vector<std::string> warnings_;
    Json finish() {
        result_["candidates"] = std::move(candidates_);
        result_["warnings"] = std::move(warnings_);
        return std::move(result_);
    }
    void warn(const std::string& label,const std::exception& e) { warnings_.push_back(label + ": " + e.what()); }
    void phase(const char* code) const { if (reportProgress_) reportProgress_(Json{{"progress",code}}); }

    bool skipEstimatedResize(const Info& source,std::size_t sourceBytes,const Image& resized,const Metadata& metadata) {
        if (!settings_.fastSavingsEstimate || settings_.requireLimits || settings_.encoding.effort < 6 || source.metadata.motion)
            return false;
        std::optional<std::size_t> fullBytes;
        if (estimateContext_.originalAvailable && settings_.privacy == "none" && (!settings_.force || source.format == "jxl"))
            fullBytes = sourceBytes;
        // Only the verified full-resolution candidates have been staged at this point.
        for (const auto& full : candidates_) {
            if (estimateContext_.protectMetadata && full.at("metadataLoss").get<bool>()) continue;
            const auto bytes = full.at("bytes").get<std::size_t>();
            fullBytes = fullBytes ? std::min(*fullBytes,bytes) : bytes;
        }
        if (!fullBytes) return false; // Preserve the chance to deliver an output when a resize is the only route.
        const auto goal = [](std::size_t bytes,double savings) { return static_cast<double>(bytes) * (100 - savings) / 100; };
        auto limit = goal(sourceBytes,settings_.originalSavings);
        if (settings_.fullSavings) limit = std::min(limit,goal(*fullBytes,*settings_.fullSavings));
        const auto withMargin = static_cast<std::uint64_t>(std::ceil(limit * (1 + settings_.savingsEstimateMargin / 100)));
        auto trial = settings_.encoding;
        trial.effort = 4;
        phase("estimatingSavings");
        std::size_t estimatedBytes;
        try { estimatedBytes = encode(resized,"jxl",trial,false,metadata,stop_).size(); }
        catch (const Canceled&) { throw; }
        catch (const std::exception&) { phase("processCandidates"); return false; }
        if (estimatedBytes <= withMargin) {
            phase("processCandidates");
            return false;
        }
        warnings_.push_back("Fast savings estimate skipped the resized JPEG XL. The Effort 4 trial was " +
            std::to_string(estimatedBytes) + " bytes. The size limit with margin was " + std::to_string(withMargin) + " bytes.");
        return true;
    }

    template <class Fn> bool attempt(const std::string& label,Fn&& operation) {
        try { stop_.check(); phase("processCandidates"); operation(); return true; }
        catch (const Canceled&) { throw; }
        catch (const std::exception& e) { warn(label,e); return false; }
    }
    void addPreview(Json& object,const char* field,const std::string& name,const Image& image) {
        auto previewPath = name + "-preview.png";
        writeFile(dir_/previewPath,previewPng(image,stop_),stop_);
        object[field] = previewPath;
    }
    std::string stageFile(const std::string& kind,const std::string& format,ByteView bytes) {
        if (!reservedFiles_.empty()) {
            require(nextFile_ < reservedFiles_.size(),"The request has no remaining assigned staging files");
            auto name = reservedFiles_[nextFile_++];
            writeFile(dir_/name,bytes,stop_,true);
            return name;
        }
        auto name = kind + "." + extension(format);
        writeFile(dir_/name,bytes,stop_);
        return name;
    }
    static Json candidate(const std::string& path,const Info& info,const std::string& kind,std::size_t size,
                          bool loss,bool secondarySafe,bool clear) {
        auto [w,h] = info.display();
        return Json{{"path",path},{"format",info.format},{"width",w},{"height",h},{"bytes",size},{"kind",kind},
            {"verified",true},{"metadataLoss",loss},{"secondarySafe",secondarySafe},{"privacyClear",clear}};
    }
};

Json dispatch(const Json& request,const Stop& stop,const ReportProgress& reportProgress) {
    const auto op = request.at("op").get<std::string>();
    if (op == "hello") return Json{{"build",IMAGE_REDUCER_VERSION},{"minor",0},{"codecs",{"jpeg","webp","jxl"}},
        {"resampler","zimg 3.0.6 and linear-light area box"},{"jxlDistanceAt90",jxlDistance(90)},
        {"metadata",{"EXIF","XMP","IPTC","ICC","container checks"}}};
    Settings settings(request.value("profile",Json::object()));
    auto src = pathFromUtf8(request.at("source").get<std::string>());
    if (op == "inspect") return inspection(inspectFile(src,stop),settings);
    if (op == "thumbnail" || op == "process" || op == "processToFiles" || op == "validateOriginal") {
        const auto mode = op == "thumbnail" ? ProcessMode::Thumbnail :
            op == "validateOriginal" ? ProcessMode::OriginalOnly : ProcessMode::Candidates;
        const bool preview = mode == ProcessMode::Thumbnail || request.value("renderPreview",false);
        require(op != "processToFiles" || !preview,"Previews require a private staging directory");
        const auto dir = mode == ProcessMode::OriginalOnly && !preview ? Path{} : pathFromUtf8(request.at("stage").get<std::string>());
        SavingsEstimateContext estimateContext;
        if (auto context = request.find("savingsEstimateContext"); context != request.end() && !context->is_null()) {
            estimateContext.originalAvailable = context->value("originalAvailable",false);
            estimateContext.protectMetadata = context->value("protectMetadata",true);
        }
        return Pipeline(dir,settings,stop,preview,reportProgress,
            op == "processToFiles" ? reservedStageFiles(request) : std::vector<std::string>{},estimateContext).run(src,mode);
    }
    throw std::runtime_error("Unsupported worker operation");
}
}
}

#ifdef _WIN32
// The GUI subsystem avoids allocating a console. The parent provides the protocol pipes.
int WINAPI wWinMain(HINSTANCE, HINSTANCE, PWSTR, int) {
    _setmode(_fileno(stdin),_O_BINARY);
    _setmode(_fileno(stdout),_O_BINARY);
#else
int main() {
#endif
    using ir::Json;
    std::atomic_bool busy{false}, canceled{false};
    std::mutex output;
    std::string activeId;
    std::jthread operation;
    const auto send = [&](Json result,const std::string& id,bool finishes = false) {
        result["v"] = 1;
        result["id"] = id;
        auto data = result.dump(-1,' ',false,Json::error_handler_t::replace);
        std::scoped_lock lock(output);
        if (finishes) busy.store(false,std::memory_order_release);
        std::cout << data << '\n' << std::flush;
    };
    for (std::string line; std::getline(std::cin,line);) {
        std::string id;
        try {
            ir::require(line.size() <= 1024*1024,"Worker request exceeds protocol limits");
            auto request = Json::parse(line);
            id = request.at("id").get<std::string>();
            ir::require(!id.empty() && request.at("v").get<int>() == 1,"Unsupported worker protocol version");
            const auto op = request.at("op").get<std::string>();
            if (op == "cancel") {
                if (busy.load(std::memory_order_acquire) && id == activeId) canceled.store(true,std::memory_order_relaxed);
                continue;
            }
            ir::require(!busy.load(std::memory_order_acquire),"Worker is already processing a request");
            if (operation.joinable()) operation.join();
            activeId = id;
            canceled.store(false,std::memory_order_relaxed);
            busy.store(true,std::memory_order_release);
            operation = std::jthread([&,id,op,request=std::move(request)] {
                try {
                    const bool processesImage = op == "process" || op == "processToFiles" || op == "validateOriginal";
                    ir::Stop stop{canceled,processesImage ? ir::codecThreadCount(request) : 1u};
                    ir::ReportProgress reportProgress;
                    if (processesImage && request.value("reportProgress",false))
                        reportProgress = [&](Json progress) { send(std::move(progress),id); };
                    auto result = ir::dispatch(request,stop,reportProgress);
                    stop.check();
                    result["ok"] = true;
                    send(std::move(result),id,true);
                } catch (const std::exception& e) { send(Json{{"ok",false},{"error",e.what()}},id,true); }
            });
        } catch (const std::exception& e) { send(Json{{"ok",false},{"error",e.what()}},id); }
    }
    if (operation.joinable()) operation.join();
    return 0;
}
