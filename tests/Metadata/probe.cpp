#include <exiv2/exiv2.hpp>
#include <filesystem>
#include <fstream>
#include <iostream>
#include <iterator>
#include <vector>

// Development-only independent reading of recognized metadata from a memory buffer.
int main(int argc, char** argv) try {
    if (argc != 2) {
        std::cerr << "Usage: MetadataProbe <fixture>\n";
        return 2;
    }
    std::ifstream input(std::filesystem::u8path(argv[1]), std::ios::binary);
    if (!input) throw std::runtime_error("Cannot open fixture");
    std::vector<Exiv2::byte> bytes(std::istreambuf_iterator<char>(input), {});
    auto image = Exiv2::ImageFactory::open(bytes.data(), bytes.size());
    image->readMetadata();
    const auto print = [](const auto& tags) {
        for (const auto& tag : tags) std::cout << tag.key() << '\t' << tag.toString() << '\n';
    };
    print(image->exifData());
    print(image->iptcData());
    print(image->xmpData());
    return 0;
} catch (const std::exception& error) {
    std::cerr << error.what() << '\n';
    return 1;
}
