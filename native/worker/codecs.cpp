#include "image.hpp"
#include <algorithm>
#include <array>
#include <cstring>
#include <jxl/cms.h>
#include <jxl/decode.h>
#include <jxl/encode.h>
#include <jxl/resizable_parallel_runner.h>
#include <memory>
#include <optional>
#include <png.h>
#include <string_view>
#include <turbojpeg.h>
#include <webp/decode.h>
#include <webp/demux.h>
#include <webp/encode.h>
#include <webp/mux.h>

namespace ir {
namespace {
using Tj = std::unique_ptr<void, decltype(&tj3Destroy)>;
using Decoder = std::unique_ptr<JxlDecoder, decltype(&JxlDecoderDestroy)>;
using Encoder = std::unique_ptr<JxlEncoder, decltype(&JxlEncoderDestroy)>;
constexpr std::string_view exifHead{"Exif\0\0",6};
constexpr std::string_view xmpHead{"http://ns.adobe.com/xap/1.0/\0",29};
constexpr std::string_view iccHead{"ICC_PROFILE\0",12};

bool prefix(ByteView data, std::string_view text) {
    return data.size() >= text.size() && std::memcmp(data.data(), text.data(), text.size()) == 0;
}
bool hdrProfile(ByteView bytes) {
    if (bytes.size() < 132) return false;
    const auto u32 = [&](std::size_t pos) {
        return (std::uint32_t(bytes[pos]) << 24) | (std::uint32_t(bytes[pos+1]) << 16) |
            (std::uint32_t(bytes[pos+2]) << 8) | bytes[pos+3];
    };
    const auto count = u32(128);
    if (count > (bytes.size()-132)/12) return false;
    for (std::size_t i=0; i<count; ++i) {
        const auto table = 132 + i * 12;
        if (!prefix(bytes.subspan(table),"cicp")) continue;
        const auto offset = u32(table+4);
        const auto length = u32(table+8);
        if (offset <= bytes.size() && length >= 12 && length <= bytes.size()-offset && prefix(bytes.subspan(offset),"cicp")) {
            // ITU-T H.273 CICP transfer characteristics, PQ and HLG.
            const auto transfer = bytes[offset+9];
            if (transfer == 16 || transfer == 18) return true;
        }
    }
    return false;
}
void tjCheck(tjhandle handle, int result) {
    if (result != 0) throw std::runtime_error(tj3GetErrorStr(handle));
}
Tj tj(int operation) {
    Tj handle(tj3Init(operation),tj3Destroy);
    require(bool(handle), "Cannot allocate JPEG codec");
    tjCheck(handle.get(),tj3Set(handle.get(),TJPARAM_STOPONWARNING,1));
    return handle;
}
void jpegHeader(tjhandle handle, ByteView input) {
    tjCheck(handle, tj3Set(handle,TJPARAM_MAXPIXELS,static_cast<int>(pixelLimit)));
    tjCheck(handle, tj3DecompressHeader(handle,input.data(),input.size()));
}
Bytes withoutJpegPadding(ByteView data, std::size_t offset) {
    require(offset > 0 && offset < data.size(), "Invalid JPEG header padding location");
    Bytes clean;
    clean.reserve(data.size() - 1);
    const auto at = data.begin() + static_cast<std::ptrdiff_t>(offset);
    clean.insert(clean.end(), data.begin(), at);
    clean.insert(clean.end(), at + 1, data.end());
    return clean;
}
bool adobeInk(ByteView bytes, int expected) {
    for (std::size_t i = 2; i + 4 < bytes.size();) {
        if (bytes[i++] != 0xff) break;
        while (i < bytes.size() && bytes[i] == 0xff) ++i;
        if (i + 3 > bytes.size()) break;
        const auto marker = bytes[i++];
        const auto length = std::size_t(bytes[i]) * 256 + bytes[i+1];
        if (marker == 0xda || length < 2 || length > bytes.size()-i) break;
        if (marker == 0xee && length >= 14 && prefix(bytes.subspan(i+2),"Adobe"))
            return bytes[i+13] == expected;
        i += length;
    }
    return false;
}
class JxlRunner {
public:
    explicit JxlRunner(const Stop& stop) : stop_(stop) {
        if (stop.codecThreads > 1) {
            pool_.reset(JxlResizableParallelRunnerCreate(nullptr));
            require(bool(pool_), "Cannot allocate JPEG XL thread runner");
            // libjxl counts the calling thread in this total.
            JxlResizableParallelRunnerSetThreads(pool_.get(),stop.codecThreads);
        }
    }
    static JxlParallelRetCode run(void* opaque, void* codec, JxlParallelRunInit init,
                                  JxlParallelRunFunction work, std::uint32_t begin, std::uint32_t end) {
        const auto& runner = *static_cast<const JxlRunner*>(opaque);
        if (runner.stop_.flag.load(std::memory_order_relaxed)) return JXL_PARALLEL_RET_RUNNER_ERROR;
        if (runner.pool_) return JxlResizableParallelRunner(runner.pool_.get(),codec,init,work,begin,end);
        if (auto result = init(codec,1); result != JXL_PARALLEL_RET_SUCCESS) return result;
        for (auto i = begin; i < end; ++i) work(codec,i,0);
        return JXL_PARALLEL_RET_SUCCESS;
    }
private:
    const Stop& stop_;
    std::unique_ptr<void,decltype(&JxlResizableParallelRunnerDestroy)> pool_{nullptr,JxlResizableParallelRunnerDestroy};
};
Decoder decoder(ByteView data, int events, JxlRunner* runner = nullptr) {
    Decoder d(JxlDecoderCreate(nullptr),JxlDecoderDestroy);
    require(bool(d),"Cannot allocate JPEG XL decoder");
    auto* dec = d.get();
    if (runner) require(JxlDecoderSetParallelRunner(dec,JxlRunner::run,runner) == JXL_DEC_SUCCESS,
                      "Cannot configure JPEG XL decoder");
    require(JxlDecoderSetKeepOrientation(dec,JXL_TRUE) == JXL_DEC_SUCCESS &&
            JxlDecoderSubscribeEvents(dec,events) == JXL_DEC_SUCCESS &&
            JxlDecoderSetInput(dec,data.data(),data.size()) == JXL_DEC_SUCCESS,"Cannot read JPEG XL input");
    JxlDecoderCloseInput(dec);
    return d;
}
Encoder encoder(JxlRunner& runner) {
    Encoder e(JxlEncoderCreate(nullptr),JxlEncoderDestroy);
    require(bool(e) && JxlEncoderSetParallelRunner(e.get(),JxlRunner::run,&runner) == JXL_ENC_SUCCESS,
             "Cannot configure JPEG XL encoder");
    return e;
}
void jxlCheck(JxlEncoder* e, JxlEncoderStatus status) {
    if (status != JXL_ENC_SUCCESS)
        throw std::runtime_error("JPEG XL encoder rejected the image or settings (code " +
                                 std::to_string(JxlEncoderGetError(e)) + ")");
}
Bytes finishJxl(JxlEncoder* e, const Stop& stop) {
    JxlEncoderCloseInput(e);
    Bytes result;
    std::array<Byte,65536> buffer;
    for (;;) {
        stop.check();
        auto* out = buffer.data();
        auto available = buffer.size();
        auto status = JxlEncoderProcessOutput(e,&out,&available);
        stop.check();
        require(status == JXL_ENC_SUCCESS || status == JXL_ENC_NEED_MORE_OUTPUT,"JPEG XL encoding failed");
        require(result.size() + buffer.size() - available <= fileLimit,"Encoded image exceeds file size budget");
        result.insert(result.end(),buffer.data(),out);
        if (status == JXL_ENC_SUCCESS) return result;
    }
}
Bytes jxlIcc(JxlDecoder* d, JxlColorProfileTarget target) {
    std::size_t length = 0;
    if (JxlDecoderGetICCProfileSize(d,target,&length) != JXL_DEC_SUCCESS) return {};
    require(length > 0 && length <= 32 * 1024 * 1024,"Invalid JPEG XL color profile size");
    Bytes icc(length);
    require(JxlDecoderGetColorAsICCProfile(d,target,icc.data(),icc.size()) == JXL_DEC_SUCCESS,
             "Cannot read JPEG XL color profile");
    return icc;
}
bool jxlSrgb(const JxlDecoder* d, JxlColorProfileTarget target) {
    JxlColorEncoding color{};
    return JxlDecoderGetColorAsEncodedProfile(d,target,&color) == JXL_DEC_SUCCESS &&
        color.color_space == JXL_COLOR_SPACE_RGB && color.white_point == JXL_WHITE_POINT_D65 &&
        color.primaries == JXL_PRIMARIES_SRGB && color.transfer_function == JXL_TRANSFER_FUNCTION_SRGB;
}
std::uint16_t expand(unsigned sample, unsigned bits) {
    const auto maximum = (1u << bits) - 1;
    return static_cast<std::uint16_t>((sample * 65535u + maximum/2) / maximum);
}
Byte collapse(std::uint16_t sample) { return static_cast<Byte>((unsigned(sample) + 128) / 257); }
Image makeImage(const Info& info) {
    return {info.size,info.bits,info.colorChannels,std::vector<std::uint16_t>(pixelCount(info.size)*4),info.metadata.icc};
}
template<unsigned channels,class Sample,class Scale>
void unpackJpeg(const std::vector<Sample>& packed,Image& image,Scale scale,const Stop& stop) {
    const auto count = packed.size()/channels;
    for (std::size_t start = 0; start < count; start += 8192) {
        stop.check();
        const auto end = std::min(start + 8192,count);
        for (std::size_t i = start; i < end; ++i) {
            const auto* src = packed.data() + channels*i;
            auto* dst = image.samples.data() + 4*i;
            dst[0] = scale(src[0]);
            dst[1] = channels == 1 ? dst[0] : scale(src[1]);
            dst[2] = channels == 1 ? dst[0] : scale(src[2]);
            dst[3] = channels == 4 ? scale(src[3]) : 65535;
        }
    }
}
Image decodeJpeg(ByteView data,const Info& info,const Stop& stop) {
    Bytes clean;
    if (info.jpegDqtPadding) {
        clean = withoutJpegPadding(data,info.jpegDqtPadding);
        data = clean;
    }
    auto handle = tj(TJINIT_DECOMPRESS);
    jpegHeader(handle.get(),data);
    auto result = makeImage(info);
    const auto channels = info.cmyk ? 4 : info.colorChannels;
    const auto format = info.cmyk ? TJPF_CMYK : info.colorChannels == 1 ? TJPF_GRAY : TJPF_RGB;
    const auto count = pixelCount(info.size);
    const auto unpack = [&](const auto& buffer,auto scale) {
        if (channels == 1) unpackJpeg<1>(buffer,result,scale,stop);
        else if (channels == 3) unpackJpeg<3>(buffer,result,scale,stop);
        else unpackJpeg<4>(buffer,result,scale,stop);
    };
    const auto scale = [&](unsigned sample) { return expand(sample,info.bits); };
    if (info.bits <= 8) {
        Bytes decoded(count*channels);
        tjCheck(handle.get(),tj3Decompress8(handle.get(),data.data(),data.size(),decoded.data(),0,format));
        if (info.bits == 8) unpack(decoded,[](Byte v) { return std::uint16_t(v * 257u); });
        else unpack(decoded,scale);
    } else if (info.bits <= 12) {
        std::vector<short> decoded(count*channels);
        tjCheck(handle.get(),tj3Decompress12(handle.get(),data.data(),data.size(),decoded.data(),0,format));
        unpack(decoded,scale);
    } else {
        std::vector<unsigned short> decoded(count*channels);
        tjCheck(handle.get(),tj3Decompress16(handle.get(),data.data(),data.size(),decoded.data(),0,format));
        unpack(decoded,scale);
    }
    return result;
}
Image decodeWebp(ByteView data,const Info& info,const Stop& stop) {
    const WebPData source{data.data(),data.size()};
    WebPAnimDecoderOptions options{};
    require(WebPAnimDecoderOptionsInit(&options) != 0,"Incompatible WebP decoder");
    options.color_mode = MODE_RGBA;
    auto d = std::unique_ptr<WebPAnimDecoder,decltype(&WebPAnimDecoderDelete)>(WebPAnimDecoderNew(&source,&options),WebPAnimDecoderDelete);
    require(bool(d),"Corrupt WebP image");
    WebPAnimInfo animation{};
    require(WebPAnimDecoderGetInfo(d.get(),&animation) != 0,"Cannot read WebP animation header");
    auto decoded = makeImage(info);
    unsigned frames = 0;
    while (WebPAnimDecoderHasMoreFrames(d.get())) {
        stop.check();
        Byte* rgba = nullptr;
        int timestamp = 0;
        require(WebPAnimDecoderGetNext(d.get(),&rgba,&timestamp) != 0,"Corrupt WebP frame");
        if (++frames == 1)
            std::transform(rgba,rgba + decoded.samples.size(),decoded.samples.begin(),[](Byte v) { return std::uint16_t(v * 257u); });
    }
    require(frames == animation.frame_count && frames != 0,"Missing WebP frames");
    return decoded;
}
Image decodeJxl(ByteView data,const Info& info,const Stop& stop) {
    JxlRunner runner(stop);
    auto d = decoder(data,JXL_DEC_BASIC_INFO | JXL_DEC_COLOR_ENCODING | JXL_DEC_FULL_IMAGE,&runner);
    require(JxlDecoderSetUnpremultiplyAlpha(d.get(),JXL_TRUE) == JXL_DEC_SUCCESS,"Cannot configure JPEG XL alpha decoding");
    require(JxlDecoderSetCms(d.get(),*JxlGetDefaultCms()) == JXL_DEC_SUCCESS,"Cannot configure JPEG XL color decoding");
    auto result = makeImage(info);
    const auto gray = info.colorChannels == 1;
    const JxlPixelFormat format{gray ? 2u : 4u,JXL_TYPE_UINT16,JXL_NATIVE_ENDIAN,0};
    std::vector<std::uint16_t> graySamples;
    if (gray) graySamples.resize(pixelCount(info.size)*2);
    auto& out = gray ? graySamples : result.samples;
    unsigned frames = 0;
    for (;;) {
        stop.check();
        auto status = JxlDecoderProcessInput(d.get());
        stop.check();
        switch (status) {
            case JXL_DEC_COLOR_ENCODING: {
                // Ask for the original appearance when the codestream internally stores XYB.
                JxlBasicInfo basic{};
                require(JxlDecoderGetBasicInfo(d.get(),&basic) == JXL_DEC_SUCCESS,"Missing JPEG XL basic information");
                Bytes originalIcc;
                if (!basic.uses_original_profile && !info.hdr && !info.floating) {
                    originalIcc = jxlIcc(d.get(),JXL_COLOR_PROFILE_TARGET_ORIGINAL);
                    if (!originalIcc.empty()) require(JxlDecoderSetOutputColorProfile(d.get(),nullptr,originalIcc.data(),originalIcc.size()) == JXL_DEC_SUCCESS,
                        "Cannot honor the original JPEG XL color profile");
                }
                result.icc = jxlIcc(d.get(),JXL_COLOR_PROFILE_TARGET_DATA);
                // When selecting an output profile by ICC, libjxl may expose only ICC for the decoded pixels.
                // In that case accept sRGB only if the exact ICC came from a structured sRGB original.
                result.srgbPixels = jxlSrgb(d.get(),JXL_COLOR_PROFILE_TARGET_DATA) ||
                    (!originalIcc.empty() && originalIcc == result.icc && jxlSrgb(d.get(),JXL_COLOR_PROFILE_TARGET_ORIGINAL));
                break;
            }
            case JXL_DEC_NEED_IMAGE_OUT_BUFFER:
                require(JxlDecoderSetImageOutBuffer(d.get(),&format,out.data(),out.size()*sizeof(out[0])) == JXL_DEC_SUCCESS,
                    "Unsupported JPEG XL color or pixel layout");
                break;
            case JXL_DEC_FULL_IMAGE: ++frames; break;
            case JXL_DEC_BASIC_INFO: break;
            case JXL_DEC_SUCCESS:
                require(frames != 0,"JPEG XL contains no complete frame");
                if (gray) for (std::size_t i = 0; i < graySamples.size()/2; ++i) {
                    result.samples[i*4] = result.samples[i*4+1] = result.samples[i*4+2] = graySamples[i*2];
                    result.samples[i*4+3] = graySamples[i*2+1];
                }
                return result;
            default: throw std::runtime_error("Corrupt or unsupported JPEG XL frame");
        }
    }
}
void marker(Bytes& out, Byte type, std::string_view prefixValue, ByteView bytes) {
    const auto length = 2 + prefixValue.size() + bytes.size();
    require(length <= 65535,"JPEG metadata segment exceeds its format limit");
    out.insert(out.end(),{0xff,type,Byte(length >> 8),Byte(length)});
    out.insert(out.end(),prefixValue.begin(),prefixValue.end());
    out.insert(out.end(),bytes.begin(),bytes.end());
}
Bytes jpegOutput(const Image& image,const Encoding& settings,const Metadata& m,const Stop& stop) {
    require(image.bits <= 8 && !image.transparent(),"JPEG output requires opaque, 8-bit pixels");
    const auto count = pixelCount(image.size);
    Bytes packed(count*image.channels);
    for (std::size_t i=0;i<count;++i) {
        if ((i & 8191) == 0) stop.check();
        for (unsigned c=0;c<image.channels;++c) packed[i*image.channels+c] = collapse(image.samples[i*4+c]);
    }
    auto t = tj(TJINIT_COMPRESS);
    auto handle = t.get();
    tjCheck(handle,tj3Set(handle,TJPARAM_QUALITY,std::clamp(settings.jpegQuality,1,100)));
    tjCheck(handle,tj3Set(handle,TJPARAM_SUBSAMP,image.channels == 1 ? TJSAMP_GRAY : settings.subsample ? TJSAMP_420 : TJSAMP_444));
    tjCheck(handle,tj3Set(handle,TJPARAM_OPTIMIZE,settings.optimize));
    tjCheck(handle,tj3Set(handle,TJPARAM_PROGRESSIVE,settings.progressive));
    Byte* buffer = nullptr;
    std::size_t length = 0;
    auto status = tj3Compress8(handle,packed.data(),static_cast<int>(image.size.width),0,static_cast<int>(image.size.height),
                               image.channels == 1 ? TJPF_GRAY : TJPF_RGB,&buffer,&length);
    std::unique_ptr<Byte,decltype(&tj3Free)> owner(buffer,tj3Free);
    tjCheck(handle,status);
    auto start = std::size_t(2);
    if (length >= 6 && buffer[2] == 0xff && (buffer[3] == 0xe0 || buffer[3] == 0xee))
        start += 2 + std::size_t(buffer[4]) * 256 + buffer[5];
    Bytes result(buffer, buffer + start);
    if (!m.exif.empty()) marker(result,0xe1,exifHead,m.exif);
    if (!m.xmp.empty()) marker(result,0xe1,xmpHead,m.xmp);
    if (!m.iptc.empty()) marker(result,0xed,{},m.iptc);
    if (!image.icc.empty()) {
        constexpr auto limit = 65519u;
        auto segments = (image.icc.size()+limit-1)/limit;
        require(segments <= 255,"JPEG ICC profile exceeds its format limit");
        for (std::size_t i=0;i<segments;++i) {
            auto part = std::span(image.icc).subspan(i*limit,std::min<std::size_t>(limit,image.icc.size()-i*limit));
            std::string head(iccHead);
            head.push_back(static_cast<char>(i+1));
            head.push_back(static_cast<char>(segments));
            marker(result,0xe2,head,part);
        }
    }
    result.insert(result.end(),buffer+start,buffer+length);
    return result;
}
Bytes webpOutput(const Image& image,const Encoding& settings,bool lossless,const Metadata& m,const Stop& stop) {
    require(image.bits <= 8,"WebP output would reduce source precision");
    const auto count = pixelCount(image.size);
    Bytes packed(count*4);
    for (std::size_t i=0;i<packed.size();++i) {
        if ((i & 32767) == 0) stop.check();
        packed[i] = collapse(image.samples[i]);
    }
    const auto width = static_cast<int>(image.size.width);
    const auto height = static_cast<int>(image.size.height);
    struct WebpBuffer {
        WebPMemoryWriter writer;
        WebpBuffer() { WebPMemoryWriterInit(&writer); }
        ~WebpBuffer() { WebPMemoryWriterClear(&writer); }
    } losslessBuffer;
    std::unique_ptr<Byte,decltype(&WebPFree)> lossyBuffer(nullptr,WebPFree);
    WebPData source{};
    if (lossless) {
        WebPConfig config;
        require(WebPConfigInit(&config) && WebPConfigLosslessPreset(&config,5),"Cannot configure lossless WebP");
        config.exact = 1;
        struct Picture {
            WebPPicture value{};
            Picture() { require(WebPPictureInit(&value) != 0,"Cannot initialize WebP picture"); }
            ~Picture() { WebPPictureFree(&value); }
        } picture;
        picture.value.width = width;
        picture.value.height = height;
        picture.value.use_argb = 1;
        picture.value.writer = WebPMemoryWrite;
        picture.value.custom_ptr = &losslessBuffer.writer;
        require(WebPPictureImportRGBA(&picture.value,packed.data(),width*4) != 0 && WebPEncode(&config,&picture.value) != 0,
                "Lossless WebP encoding failed or dimensions exceed its format limit");
        source = {losslessBuffer.writer.mem,losslessBuffer.writer.size};
    } else {
        Byte* encoded = nullptr;
        const auto length = WebPEncodeRGBA(packed.data(),width,height,width*4,static_cast<float>(settings.webpQuality),&encoded);
        lossyBuffer.reset(encoded);
        require(length != 0,"WebP encoding failed or dimensions exceed its format limit");
        source = {encoded,length};
    }
    stop.check();
    auto mux = std::unique_ptr<WebPMux,decltype(&WebPMuxDelete)>(WebPMuxCreate(&source,0),WebPMuxDelete);
    require(bool(mux),"Cannot create WebP metadata container");
    const auto add = [&](const char tag[5],const Bytes& bytes) {
        if (bytes.empty()) return;
        const WebPData chunk{bytes.data(),bytes.size()};
        require(WebPMuxSetChunk(mux.get(),tag,&chunk,0) == WEBP_MUX_OK,"Cannot write WebP metadata");
    };
    add("ICCP",image.icc);
    add("EXIF",m.exif);
    add("XMP ",m.xmp);
    WebPData out{};
    require(WebPMuxAssemble(mux.get(),&out) == WEBP_MUX_OK,"Cannot finalize WebP output");
    auto muxBytes = std::unique_ptr<Byte,decltype(&WebPFree)>(const_cast<Byte*>(out.bytes),WebPFree);
    return Bytes(out.bytes,out.bytes + out.size);
}
Bytes jxlOutput(const Image& image,const Encoding& settings,bool lossless,const Metadata& m,const Stop& stop) {
    require(image.bits <= 16,"JPEG XL output would reduce source precision");
    JxlRunner runner(stop);
    auto e = encoder(runner);
    auto* enc = e.get();
    const bool alpha = image.transparent();
    JxlBasicInfo info;
    JxlEncoderInitBasicInfo(&info);
    info.xsize = image.size.width;
    info.ysize = image.size.height;
    info.bits_per_sample = image.bits;
    info.num_color_channels = image.channels;
    // With XYB, libjxl can replace a supplied ICC with a compact color description.
    // Keep tagged pixels in their original profile so the output retains the exact ICC bytes.
    info.uses_original_profile = lossless || settings.jxlQuality == 100 || !image.icc.empty();
    if (alpha) { info.num_extra_channels = 1; info.alpha_bits = image.bits; }
    if (image.bits > 12 || image.size.width > 262144 || image.size.height > 262144)
        jxlCheck(enc,JxlEncoderSetCodestreamLevel(enc,10));
    jxlCheck(enc,JxlEncoderSetBasicInfo(enc,&info));
    if (image.icc.empty()) {
        JxlColorEncoding srgb;
        JxlColorEncodingSetToSRGB(&srgb,image.channels == 1 ? JXL_TRUE : JXL_FALSE);
        jxlCheck(enc,JxlEncoderSetColorEncoding(enc,&srgb));
    } else jxlCheck(enc,JxlEncoderSetICCProfile(enc,image.icc.data(),image.icc.size()));
    auto* frame = JxlEncoderFrameSettingsCreate(enc,nullptr);
    require(frame != nullptr,"Cannot create JPEG XL frame");
    jxlCheck(enc,JxlEncoderFrameSettingsSetOption(frame,JXL_ENC_FRAME_SETTING_EFFORT,settings.effort));
    if (lossless || settings.jxlQuality == 100) jxlCheck(enc,JxlEncoderSetFrameLossless(frame,JXL_TRUE));
    else {
        jxlCheck(enc,JxlEncoderSetFrameDistance(frame,jxlDistance(settings.jxlQuality)));
        if (alpha) jxlCheck(enc,JxlEncoderSetExtraChannelDistance(frame,0,0));
    }
    if (alpha) jxlCheck(enc,JxlEncoderFrameSettingsSetOption(frame,JXL_ENC_FRAME_SETTING_KEEP_INVISIBLE,1));
    if (!m.exif.empty() || !m.xmp.empty()) {
        jxlCheck(enc,JxlEncoderUseBoxes(enc));
        if (!m.exif.empty()) {
            Bytes exif(4);
            exif.insert(exif.end(),m.exif.begin(),m.exif.end());
            jxlCheck(enc,JxlEncoderAddBox(enc,"Exif",exif.data(),exif.size(),JXL_FALSE));
        }
        if (!m.xmp.empty()) jxlCheck(enc,JxlEncoderAddBox(enc,"xml ",m.xmp.data(),m.xmp.size(),JXL_FALSE));
    }
    const auto components = image.channels + (alpha ? 1u : 0u);
    const auto count = pixelCount(image.size);
    auto samples = std::span(image.samples);
    std::vector<std::uint16_t> packed;
    if (components != 4) {
        packed.resize(count * components);
        for (std::size_t i=0;i<count;++i) {
            if ((i & 8191) == 0) stop.check();
            std::copy_n(samples.begin()+i*4,image.channels,packed.begin()+i*components);
            if (alpha) packed[i*components+image.channels] = samples[i*4+3];
        }
        samples = std::span<const std::uint16_t>(packed);
    }
    JxlPixelFormat format{components,JXL_TYPE_UINT16,JXL_NATIVE_ENDIAN,0};
    jxlCheck(enc,JxlEncoderAddImageFrame(frame,&format,samples.data(),samples.size_bytes()));
    return finishJxl(enc,stop);
}
}

Info inspect(ByteView data,std::uint64_t totalBytes) {
    Info info;
    info.headerLimited = totalBytes > data.size();
    if (data.size() >= 2 && data[0] == 0xff && data[1] == 0xd8) {
        info.format = "jpeg";
        auto t = tj(TJINIT_DECOMPRESS);
        Bytes checkedHeader;
        ByteView header = data;
        try { jpegHeader(t.get(),header); }
        catch (const std::runtime_error& error) {
            if (tj3GetErrorCode(t.get()) != TJERR_WARNING ||
                std::string_view(error.what()) != "Corrupt JPEG data: 1 extraneous bytes before marker 0xdb") throw;
            info.metadata = readMetadata(data,info.format,totalBytes,&info.jpegDqtPadding);
            if (!info.jpegDqtPadding) throw;
            checkedHeader = withoutJpegPadding(data.first(std::min(data.size(),headerByteLimit)),info.jpegDqtPadding);
            header = checkedHeader;
            t = tj(TJINIT_DECOMPRESS);
            jpegHeader(t.get(),header);
        }
        info.size = {static_cast<unsigned>(tj3Get(t.get(),TJPARAM_JPEGWIDTH)),
                     static_cast<unsigned>(tj3Get(t.get(),TJPARAM_JPEGHEIGHT))};
        info.bits = static_cast<unsigned>(tj3Get(t.get(),TJPARAM_PRECISION));
        require(info.bits >= 2 && info.bits <= 16,"Unsupported JPEG data precision");
        auto model = tj3Get(t.get(),TJPARAM_COLORSPACE);
        info.cmyk = model == TJCS_CMYK || model == TJCS_YCCK;
        info.colorChannels = info.cmyk ? 4 : model == TJCS_GRAY ? 1 : 3;
        info.invertedInk = info.cmyk && adobeInk(header,model == TJCS_CMYK ? 0 : 2);
        if (!info.jpegDqtPadding) info.metadata = readMetadata(data,info.format,totalBytes);
        info.orientation = exifOrientation(info.metadata.exif);
    } else if (data.size() >= 12 && prefix(data,"RIFF") && prefix(data.subspan(8),"WEBP")) {
        info.format = "webp";
        const WebPData source{data.data(),data.size()};
        WebPDemuxState state = WEBP_DEMUX_PARSE_ERROR;
        auto* demux = info.headerLimited ? WebPDemuxPartial(&source,&state) : WebPDemux(&source);
        auto d = std::unique_ptr<WebPDemuxer,decltype(&WebPDemuxDelete)>(demux,WebPDemuxDelete);
        if (d) {
            info.size = {WebPDemuxGetI(d.get(),WEBP_FF_CANVAS_WIDTH),WebPDemuxGetI(d.get(),WEBP_FF_CANVAS_HEIGHT)};
            const auto features = WebPDemuxGetI(d.get(),WEBP_FF_FORMAT_FLAGS);
            info.alpha = (features & ALPHA_FLAG) != 0;
            info.animated = (features & ANIMATION_FLAG) != 0;
        }
        if (info.headerLimited && !info.size.width) {
            WebPBitstreamFeatures features{};
            require(WebPGetFeatures(data.data(),data.size(),&features) == VP8_STATUS_OK,"WebP header exceeds the inspection budget or is damaged");
            info.size = {static_cast<unsigned>(features.width),static_cast<unsigned>(features.height)};
            info.alpha = features.has_alpha != 0;
            info.animated = features.has_animation != 0;
        } else require(bool(d),"Corrupt WebP container");
        info.metadata = readMetadata(data,info.format,totalBytes);
        info.orientation = exifOrientation(info.metadata.exif);
    } else if (data.size() >= 8 && png_sig_cmp(data.data(),0,8) == 0) {
        info = inspectPng(data,totalBytes);
    } else if (isHeif(data.first(std::min<std::size_t>(data.size(),4096)))) {
        require(!info.headerLimited,"HEIF/AVIF needs container inspection");
        info = inspectHeif(data);
    } else if (auto signature = JxlSignatureCheck(data.data(),data.size()); signature == JXL_SIG_CODESTREAM || signature == JXL_SIG_CONTAINER) {
        info.format = "jxl";
        auto d = decoder(data,JXL_DEC_BASIC_INFO | JXL_DEC_COLOR_ENCODING);
        JxlBasicInfo basic{};
        require(JxlDecoderProcessInput(d.get()) == JXL_DEC_BASIC_INFO &&
                JxlDecoderGetBasicInfo(d.get(),&basic) == JXL_DEC_SUCCESS,"Corrupt JPEG XL header");
        info.size = {basic.xsize,basic.ysize};
        info.bits = basic.bits_per_sample;
        info.orientation = static_cast<unsigned>(basic.orientation);
        info.colorChannels = basic.num_color_channels;
        info.alpha = basic.alpha_bits != 0;
        info.animated = basic.have_animation != 0;
        info.floating = basic.exponent_bits_per_sample != 0 || basic.alpha_exponent_bits != 0 || basic.bits_per_sample > 16;
        info.metadata = readMetadata(data,info.format,totalBytes);
        info.metadata.independentSecondary |= basic.num_extra_channels > (info.alpha ? 1u : 0u) ||
            (info.alpha && basic.alpha_bits > basic.bits_per_sample) ||
            (basic.intrinsic_xsize && basic.intrinsic_xsize != basic.xsize) ||
            (basic.intrinsic_ysize && basic.intrinsic_ysize != basic.ysize);
        info.metadata.secondary |= info.metadata.independentSecondary;
        if (basic.have_preview) info.metadata.thumbnail = true;
        require(JxlDecoderProcessInput(d.get()) == JXL_DEC_COLOR_ENCODING,"Unreadable JPEG XL color profile");
        info.metadata.icc = jxlIcc(d.get(),JXL_COLOR_PROFILE_TARGET_ORIGINAL);
        JxlColorEncoding color{};
        const auto hasTransfer = JxlDecoderGetColorAsEncodedProfile(d.get(),JXL_COLOR_PROFILE_TARGET_ORIGINAL,&color) == JXL_DEC_SUCCESS;
        info.hdr = basic.intensity_target > 255 || basic.min_nits != 0 || basic.linear_below != 0 ||
            (hasTransfer && (color.transfer_function == JXL_TRANSFER_FUNCTION_PQ ||
                             color.transfer_function == JXL_TRANSFER_FUNCTION_HLG));
    } else throw std::runtime_error("Unsupported or damaged image signature");
    info.hdr |= hdrProfile(info.metadata.icc);
    pixelCount(info.size);
    return info;
}

Image decode(ByteView data,const Info& info,const Stop& stop) {
    stop.check();
    if (info.format == "jpeg") return decodeJpeg(data,info,stop);
    if (info.format == "webp") return decodeWebp(data,info,stop);
    if (info.format == "png") return decodePng(data,info,stop);
    return decodeJxl(data,info,stop);
}

Bytes encode(const Image& image,const std::string& format,const Encoding& settings,bool lossless,const Metadata& m,const Stop& stop) {
    stop.check();
    if (format == "jpeg") return jpegOutput(image,settings,m,stop);
    if (format == "webp") return webpOutput(image,settings,lossless,m,stop);
    require(format == "jxl","Unsupported output format");
    return jxlOutput(image,settings,lossless,m,stop);
}

Bytes stripJpegMarkers(ByteView source,const Stop& stop) {
    stop.check();
    auto handle = tj(TJINIT_TRANSFORM);
    tjtransform transform{};
    transform.op = TJXOP_NONE;
    transform.options = TJXOPT_COPYNONE;
    Byte* data = nullptr;
    std::size_t length = 0;
    const auto status = tj3Transform(handle.get(),source.data(),source.size(),1,&data,&length,&transform);
    std::unique_ptr<Byte,decltype(&tj3Free)> owner(data,tj3Free);
    tjCheck(handle.get(),status);
    stop.check();
    require(length > 0 && length <= fileLimit,"Invalid sanitized JPEG size");
    return Bytes(data,data+length);
}

Bytes reversibleJxl(ByteView source,int effort,bool grayscale,const Stop& stop) {
    JxlRunner runner(stop);
    auto e = encoder(runner);
    auto* enc = e.get();
    jxlCheck(enc,JxlEncoderStoreJPEGMetadata(enc,JXL_TRUE));
    auto* frame = JxlEncoderFrameSettingsCreate(enc,nullptr);
    require(frame != nullptr,"Cannot create reversible JPEG XL frame");
    jxlCheck(enc,JxlEncoderFrameSettingsSetOption(frame,JXL_ENC_FRAME_SETTING_EFFORT,effort));
    // Older decoders can change grayscale JPEG coefficients when LF smoothing is enabled.
    if (grayscale) jxlCheck(enc,JxlEncoderFrameSettingsSetOption(frame,JXL_ENC_FRAME_SETTING_JPEG_RECON_LFS,0));
    jxlCheck(enc,JxlEncoderAddJPEGFrame(frame,source.data(),source.size()));
    return finishJxl(enc,stop);
}

Bytes reconstructJpeg(ByteView source,const Stop& stop,std::size_t expectedBytes) {
    require(expectedBytes <= fileLimit,"Invalid expected JPEG size");
    const auto limit = expectedBytes ? expectedBytes : static_cast<std::size_t>(fileLimit);
    const auto initial = expectedBytes ? expectedBytes : std::clamp<std::size_t>(source.size(),64 * 1024,1024 * 1024);
    Bytes jpeg;
    JxlRunner runner(stop);
    auto d = decoder(source,JXL_DEC_JPEG_RECONSTRUCTION | JXL_DEC_FULL_IMAGE,&runner);
    std::size_t written = 0;
    const auto setBuffer = [&](std::size_t size) {
        // The decoder may restart serialization without reporting any bytes on a short buffer.
        // Reuse only the prefix that ReleaseJPEGBuffer has confirmed.
        if (written == 0) Bytes{}.swap(jpeg);
        Bytes next(size);
        std::copy_n(jpeg.begin(),written,next.begin());
        jpeg.swap(next);
        require(JxlDecoderSetJPEGBuffer(d.get(),jpeg.data()+written,jpeg.size()-written) == JXL_DEC_SUCCESS,
            "Cannot configure JPEG reconstruction buffer");
    };
    const auto releaseBuffer = [&] {
        const auto offered = jpeg.size()-written;
        const auto unused = JxlDecoderReleaseJPEGBuffer(d.get());
        require(unused <= offered,"Invalid reconstructed JPEG size");
        written += offered-unused;
    };
    for (;;) {
        stop.check();
        auto status = JxlDecoderProcessInput(d.get());
        stop.check();
        switch (status) {
            case JXL_DEC_JPEG_RECONSTRUCTION: setBuffer(initial); break;
            case JXL_DEC_JPEG_NEED_MORE_OUTPUT:
                releaseBuffer();
                require(jpeg.size() < limit,"Reconstructed JPEG exceeds the allowed size");
                setBuffer(std::min(limit,jpeg.size()*2));
                break;
            case JXL_DEC_FULL_IMAGE: break;
            case JXL_DEC_SUCCESS:
                if (!jpeg.empty()) releaseBuffer();
                require(written != 0,"JPEG XL has no reconstructable JPEG");
                jpeg.resize(written);
                return jpeg;
            case JXL_DEC_NEED_IMAGE_OUT_BUFFER: throw std::runtime_error("JPEG XL has no reconstructable JPEG");
            default: throw std::runtime_error("JPEG XL could not reconstruct the original JPEG");
        }
    }
}

namespace {
void PNGCBAPI appendPreviewPng(png_structp png,png_bytep data,std::size_t size) noexcept {
    auto& result = *static_cast<Bytes*>(png_get_io_ptr(png));
    if (size > std::min<std::size_t>(result.capacity(),fileLimit) - result.size())
        png_error(png,"Preview PNG exceeds the worker file budget");
    // Insertion into reserved byte storage does not allocate. Translate any exception after leaving the handler.
    try { result.insert(result.end(),data,data + size); return; }
    catch (...) { }
    png_error(png,"Cannot buffer preview PNG");
}
void PNGCBAPI flushPreviewPng(png_structp) noexcept {}

struct PreviewPngWriter {
    png_structp png = png_create_write_struct(PNG_LIBPNG_VER_STRING,nullptr,nullptr,nullptr);
    png_infop info = png ? png_create_info_struct(png) : nullptr;
    ~PreviewPngWriter() { png_destroy_write_struct(&png,&info); }
};

#ifdef _MSC_VER
#pragma warning(push)
#pragma warning(disable: 4611) // A libpng error crosses only C frames and trivial C++ locals.
#endif
bool writePreviewRows(const PreviewPngWriter& writer,const Image& display,bool alpha,Bytes& row,Bytes& result,const Stop& stop) {
    const auto png = writer.png;
    const auto info = writer.info;
    // Keep libpng's jump target separate from the C++ owners of its state and buffers.
    if (setjmp(png_jmpbuf(png))) return false;
    png_set_write_fn(png,&result,appendPreviewPng,flushPreviewPng);
    png_set_IHDR(png,info,display.size.width,display.size.height,8,alpha ? PNG_COLOR_TYPE_RGBA : PNG_COLOR_TYPE_RGB,
        PNG_INTERLACE_NONE,PNG_COMPRESSION_TYPE_BASE,PNG_FILTER_TYPE_BASE);
    png_set_sRGB(png,info,PNG_sRGB_INTENT_PERCEPTUAL);
    png_set_filter(png,PNG_FILTER_TYPE_BASE,PNG_FILTER_NONE);
    png_set_compression_level(png,0);
    png_write_info(png,info);
    for (unsigned y = 0; y < display.size.height; ++y) {
        stop.check();
        auto src = display.samples.data() + std::size_t(y) * display.size.width * 4;
        auto dst = row.data();
        if (alpha) {
            std::transform(src,src + std::size_t(display.size.width) * 4,dst,collapse);
        } else {
            for (unsigned x = 0; x < display.size.width; ++x, src += 4, dst += 3) {
                dst[0] = collapse(src[0]);
                dst[1] = collapse(src[1]);
                dst[2] = collapse(src[2]);
            }
        }
        png_write_row(png,row.data());
    }
    png_write_end(png,info);
    return true;
}
#ifdef _MSC_VER
#pragma warning(pop)
#endif
}

Bytes previewPng(const Image& image,const Stop& stop) {
    // Preserve every source pixel for inspection. Samples already in sRGB can be written directly.
    std::optional<Image> converted;
    if (!image.srgbPixels && !image.icc.empty() && image.icc != srgbProfile()) converted = toSrgb(image,stop);
    const auto& display = converted ? *converted : image;
    pixelCount(display.size);
    const bool alpha = display.transparent();
    const auto channels = alpha ? 4 : 3;
    png_image png{};
    png.width = display.size.width;
    png.height = display.size.height;
    png.format = alpha ? PNG_FORMAT_RGBA : PNG_FORMAT_RGB;
    Bytes row(std::size_t(display.size.width) * channels);
    Bytes result;
    result.reserve(std::min<std::size_t>(PNG_IMAGE_PNG_SIZE_MAX(png),fileLimit));
    const PreviewPngWriter writer;
    require(writer.info != nullptr,"Cannot allocate preview PNG encoder");
    require(writePreviewRows(writer,display,alpha,row,result,stop),"Cannot encode preview PNG");
    return result;
}

float jxlDistance(int quality) { return JxlEncoderDistanceFromQuality(static_cast<float>(quality)); }
}
