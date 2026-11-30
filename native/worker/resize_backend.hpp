#pragma once

#include "image.hpp"
#include <array>
#include <functional>

namespace ir {
// RGB and alpha are linear, with RGB premultiplied by alpha.
using LinearPixel = std::array<float, 4>;
using ReadLinear = std::function<void(unsigned, unsigned, std::span<LinearPixel>)>;
using WriteLinear = std::function<void(unsigned, unsigned, std::span<const LinearPixel>)>;

void resampleZimg(Dimensions source, Dimensions target, const std::string& filter,
                  const ReadLinear& unpack, const WriteLinear& pack, const Stop& stop);
}
