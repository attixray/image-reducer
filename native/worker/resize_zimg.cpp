#include "resize_backend.hpp"
#include <exception>
#include <memory>
#include <new>
#include <zimg.h>

namespace ir {
namespace {
constexpr std::size_t alignment = 64;
constexpr std::size_t workspaceLimit = 512 * 1024 * 1024;

struct AlignedDelete {
    void operator()(void* memory) const { ::operator delete(memory, std::align_val_t(alignment)); }
};
using Aligned = std::unique_ptr<void, AlignedDelete>;
Aligned allocate(std::size_t bytes) {
    return Aligned(::operator new(bytes, std::align_val_t(alignment)));
}

struct Planes {
    unsigned mask;
    std::size_t stride, planeSize;
    Aligned memory;

    Planes(Dimensions size, unsigned lines)
        : mask(zimg_select_buffer_mask(lines)), stride((std::size_t(size.width)*sizeof(float)+alignment-1)&~(alignment-1)),
          planeSize(stride*(mask == ZIMG_BUFFER_MAX ? size.height : static_cast<std::size_t>(mask)+1)) {
        require(planeSize <= workspaceLimit/4,"zimg row buffers exceed the worker memory budget");
        memory = allocate(planeSize * 4);
    }
    float* row(unsigned ch, unsigned y) const {
        return reinterpret_cast<float*>(static_cast<Byte*>(memory.get()) + ch*planeSize + (y & mask)*stride);
    }
    template <class Buffer> Buffer buffer() const {
        Buffer b{};
        b.version = ZIMG_API_VERSION;
        for (unsigned ch = 0; ch < 4; ++ch) b.plane[ch] = {row(ch,0),static_cast<std::ptrdiff_t>(stride),mask};
        return b;
    }
};
void check(bool success, const char* operation) {
    if (success) return;
    char detail[256]{};
    zimg_get_last_error(detail,sizeof(detail));
    throw std::runtime_error(std::string(operation) + ": " + detail);
}
zimg_image_format linearFormat(Dimensions dimensions) {
    zimg_image_format format;
    zimg_image_format_default(&format,ZIMG_API_VERSION);
    format.width = dimensions.width;
    format.height = dimensions.height;
    format.pixel_type = ZIMG_PIXEL_FLOAT;
    format.color_family = ZIMG_COLOR_RGB;
    format.matrix_coefficients = ZIMG_MATRIX_RGB;
    format.transfer_characteristics = ZIMG_TRANSFER_LINEAR;
    format.color_primaries = ZIMG_PRIMARIES_709;
    format.pixel_range = ZIMG_RANGE_FULL;
    format.alpha = ZIMG_ALPHA_PREMULTIPLIED;
    return format;
}
struct StreamingRows {
    const ReadLinear& unpack;
    const WriteLinear& pack;
    const Stop& stop;
    Planes& source;
    Planes& destination;
    std::vector<LinearPixel> scratch;
    std::exception_ptr error;

    static int read(void* user, unsigned y, unsigned left, unsigned right) {
        auto& self = *static_cast<StreamingRows*>(user);
        try {
            self.stop.check();
            auto region = std::span(self.scratch).first(right - left);
            self.unpack(y,left,region);
            for (unsigned c = 0; c < 4; ++c) {
                auto* plane = self.source.row(c,y) + left;
                for (std::size_t x = 0; x < region.size(); ++x) plane[x] = region[x][c];
            }
            return 0;
        } catch (...) { self.error = std::current_exception(); return 1; }
    }
    static int write(void* user, unsigned y, unsigned left, unsigned right) {
        auto& self = *static_cast<StreamingRows*>(user);
        try {
            self.stop.check();
            auto region = std::span(self.scratch).first(right - left);
            for (unsigned c = 0; c < 4; ++c) {
                const auto* plane = self.destination.row(c,y) + left;
                for (std::size_t x = 0; x < region.size(); ++x) region[x][c] = plane[x];
            }
            self.pack(y,left,region);
            return 0;
        } catch (...) { self.error = std::current_exception(); return 1; }
    }
};
}

void resampleZimg(Dimensions source, Dimensions target, const std::string& filter,
                  const ReadLinear& unpack, const WriteLinear& pack, const Stop& stop) {
    auto in = linearFormat(source), out = linearFormat(target);
    zimg_graph_builder_params params;
    zimg_graph_builder_params_default(&params,ZIMG_API_VERSION);
    params.resample_filter = filter == "lanczos3" ? ZIMG_RESIZE_LANCZOS : ZIMG_RESIZE_BILINEAR;
    if (filter == "lanczos3") params.filter_param_a = 3;
    auto graph = std::unique_ptr<zimg_filter_graph, decltype(&zimg_filter_graph_free)>(
        zimg_filter_graph_build(&in,&out,&params),zimg_filter_graph_free);
    check(bool(graph),"Cannot create zimg filter graph");
    std::size_t temporaryBytes = 0;
    unsigned inLines = 0, outLines = 0;
    check(zimg_filter_graph_get_tmp_size(graph.get(),&temporaryBytes) == ZIMG_ERROR_SUCCESS,"Cannot size zimg scratch data");
    check(zimg_filter_graph_get_input_buffering(graph.get(),&inLines) == ZIMG_ERROR_SUCCESS,"Cannot size zimg input buffer");
    check(zimg_filter_graph_get_output_buffering(graph.get(),&outLines) == ZIMG_ERROR_SUCCESS,"Cannot size zimg output buffer");
    require(temporaryBytes <= workspaceLimit,"zimg scratch data exceeds the worker memory budget");
    auto temporary = allocate(temporaryBytes);
    auto inPlanes = Planes(source,inLines), outPlanes = Planes(target,outLines);
    auto inBuffer = inPlanes.buffer<zimg_image_buffer_const>();
    auto outBuffer = outPlanes.buffer<zimg_image_buffer>();
    auto state = StreamingRows{unpack,pack,stop,inPlanes,outPlanes,std::vector<LinearPixel>(source.width),{}};
    auto status = zimg_filter_graph_process(graph.get(),&inBuffer,&outBuffer,temporary.get(),
        StreamingRows::read,&state,StreamingRows::write,&state);
    if (state.error) std::rethrow_exception(state.error);
    check(status == ZIMG_ERROR_SUCCESS,"zimg resampling failed");
}
}
