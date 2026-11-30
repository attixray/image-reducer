#include "resize_backend.hpp"
#include <algorithm>
#include <chrono>
#include <cmath>
#include <fstream>
#include <iomanip>
#include <iostream>
#include <lcms2.h>
#include <memory>
#include <windows.h>
#include <psapi.h>
#include <vips/vips.h>

using namespace ir;

namespace {
using Profile = std::unique_ptr<std::remove_pointer_t<cmsHPROFILE>, decltype(&cmsCloseProfile)>;
using Transform = std::unique_ptr<std::remove_pointer_t<cmsHTRANSFORM>, decltype(&cmsDeleteTransform)>;
struct Fixture { Dimensions size; std::vector<LinearPixel> rows; };

Profile rgbProfile(const cmsCIExyYTRIPLE& primaries, double gamma) {
    const cmsCIExyY white{.3127,.3290,1};
    auto curve = std::unique_ptr<cmsToneCurve,decltype(&cmsFreeToneCurve)>(cmsBuildGamma(nullptr,gamma),cmsFreeToneCurve);
    require(bool(curve),"Cannot allocate ICC test tone curve");
    cmsToneCurve* curves[] = {curve.get(),curve.get(),curve.get()};
    return Profile(cmsCreateRGBProfile(&white,&primaries,curves),cmsCloseProfile);
}
Fixture makeFixture(const std::string& title) {
    const Dimensions size = title == "checker" ? Dimensions{2048,1536} : title == "translucent" ? Dimensions{2048,512} :
        title == "tagged16" ? Dimensions{4096,3072} : throw std::runtime_error("Unknown direct fixture");
    Fixture fixture{size,std::vector<LinearPixel>(pixelCount(size))};
    if (title == "tagged16") {
        auto source = rgbProfile({{.68,.32,1},{.265,.690,1},{.150,.060,1}},2.2);
        auto target = rgbProfile({{.64,.33,1},{.300,.600,1},{.150,.060,1}},1);
        auto converter = Transform(cmsCreateTransform(source.get(),TYPE_RGB_16,target.get(),TYPE_RGB_FLT,
            INTENT_RELATIVE_COLORIMETRIC,cmsFLAGS_NOCACHE | cmsFLAGS_NOOPTIMIZE),cmsDeleteTransform);
        require(bool(converter),"Cannot transform 16-bit P3-primary TIFF-equivalent samples to linear RGB");
        std::vector<std::uint16_t> encoded(std::size_t(size.width)*3);
        std::vector<float> linear(std::size_t(size.width)*3);
        for (unsigned y=0; y<size.height; ++y) {
            for (unsigned x=0;x<size.width;++x) {
                encoded[x*3] = static_cast<std::uint16_t>(x * 65535u / (size.width-1));
                encoded[x*3+1] = static_cast<std::uint16_t>(y * 65535u / (size.height-1));
                encoded[x*3+2] = static_cast<std::uint16_t>((x*197 + y*71 + (x+y)%5*1231) & 65535);
            }
            cmsDoTransform(converter.get(),encoded.data(),linear.data(),size.width);
            for (unsigned x=0;x<size.width;++x)
                fixture.rows[std::size_t(y)*size.width+x] = {linear[x*3],linear[x*3+1],linear[x*3+2],1};
        }
        return fixture;
    }
    for (unsigned y=0; y<size.height; ++y) for (unsigned x=0; x<size.width; ++x) {
        auto& p = fixture.rows[std::size_t(y)*size.width+x];
        if (title == "checker") {
            auto v = static_cast<float>((x ^ y) & 1);
            p = {v,v,v,1};
        } else {
            // Hidden straight RGB on the zero-alpha side is saturated green.
            auto alpha = x < (y / 2 + size.width / 3) ? 0.f : .5f;
            p = {alpha,0,0,alpha};
        }
    }
    return fixture;
}
std::vector<LinearPixel> vipsResize(const Fixture& fixture, Dimensions target) {
    using ImagePtr = std::unique_ptr<VipsImage,decltype(&g_object_unref)>;
    auto size = fixture.size;
    auto input = ImagePtr(vips_image_new_from_memory(fixture.rows.data(),fixture.rows.size()*sizeof(LinearPixel),
        static_cast<int>(size.width),static_cast<int>(size.height),4,VIPS_FORMAT_FLOAT),g_object_unref);
    require(bool(input),"Cannot wrap linear pixels for libvips");
    VipsImage* resized = nullptr;
    auto status = vips_resize(input.get(),&resized,double(target.width)/size.width,"vscale",double(target.height)/size.height,
        "kernel",VIPS_KERNEL_LANCZOS3,"gap",0.0,nullptr);
    auto output = ImagePtr(resized,g_object_unref);
    require(status == 0 && bool(output),vips_error_buffer());
    std::size_t n;
    auto data = std::unique_ptr<void,decltype(&g_free)>(vips_image_write_to_memory(output.get(),&n),g_free);
    require(data != nullptr && n == pixelCount(target)*sizeof(LinearPixel),"Unexpected libvips output shape");
    const auto* start = static_cast<const LinearPixel*>(data.get());
    return {start,start+pixelCount(target)};
}
}

int main(int argc,char** argv) {
    if (argc != 4) return 2;
    try {
        const std::string backend = argv[1], title = argv[2];
        if (backend == "vips") {
            require(VIPS_INIT(argv[0]) == 0,"Cannot load libvips");
            vips_concurrency_set(1);
            vips_cache_set_max(0);
        }
        const auto fixture = makeFixture(title);
        const Dimensions target{fixture.size.width/4,fixture.size.height/4};
        auto before = std::chrono::steady_clock::now();
        std::vector<LinearPixel> pixels;
        if (backend == "zimg") {
            pixels.resize(pixelCount(target));
            std::atomic_bool canceled{false};
            resampleZimg(fixture.size,target,"lanczos3",
                [&](unsigned y,unsigned x,std::span<LinearPixel> buf) {
                    std::copy_n(fixture.rows.begin()+std::size_t(y)*fixture.size.width+x,buf.size(),buf.begin());
                }, [&](unsigned y,unsigned x,std::span<const LinearPixel> buf) {
                    std::copy(buf.begin(),buf.end(),pixels.begin()+std::size_t(y)*target.width+x);
                },Stop{canceled});
        } else pixels = vipsResize(fixture,target);
        const auto elapsed = std::chrono::duration<double>(std::chrono::steady_clock::now()-before).count();
        PROCESS_MEMORY_COUNTERS_EX ranges{};
        ranges.cb = sizeof(ranges);
        require(GetProcessMemoryInfo(GetCurrentProcess(),reinterpret_cast<PROCESS_MEMORY_COUNTERS*>(&ranges),sizeof(ranges)) != 0,
            "Cannot read benchmark process memory");
        std::ofstream output(argv[3],std::ios::binary);
        output.write(reinterpret_cast<const char*>(pixels.data()),static_cast<std::streamsize>(pixels.size()*sizeof(LinearPixel)));
        require(bool(output),"Cannot save comparison float samples");
        std::cout << std::fixed << std::setprecision(3)
            << "{\"width\":" << target.width << ",\"height\":" << target.height << ",\"seconds\":" << elapsed
            << ",\"peakWorkingMiB\":" << ranges.PeakWorkingSetSize/1048576.0 << ",\"peakCommitMiB\":"
            << ranges.PeakPagefileUsage/1048576.0 << "}\n";
        if (backend == "vips") vips_shutdown();
        return 0;
    } catch (const std::exception& error) { std::cerr << error.what() << '\n'; return 1; }
}
