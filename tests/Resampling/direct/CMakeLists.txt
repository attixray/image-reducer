cmake_minimum_required(VERSION 3.24)
project(ImageReducerDirectResampler LANGUAGES CXX)

set(VIPS_ROOT "" CACHE PATH "Extracted libvips Windows development archive")
set(NATIVE_PREFIX "" CACHE PATH "Installed Image Reducer vcpkg triplet directory")
set(WORKER "${CMAKE_CURRENT_SOURCE_DIR}/../../../native/worker")
find_library(ZIMG_LIB NAMES zimg PATHS "${NATIVE_PREFIX}/lib" REQUIRED NO_DEFAULT_PATH)
find_library(LCMS_LIB NAMES lcms2 PATHS "${NATIVE_PREFIX}/lib" REQUIRED NO_DEFAULT_PATH)
find_library(VIPS_LIB NAMES libvips vips PATHS "${VIPS_ROOT}/lib" REQUIRED NO_DEFAULT_PATH)
find_library(GLIB_LIB NAMES libglib-2.0 glib-2.0 PATHS "${VIPS_ROOT}/lib" REQUIRED NO_DEFAULT_PATH)
find_library(GOBJECT_LIB NAMES libgobject-2.0 gobject-2.0 PATHS "${VIPS_ROOT}/lib" REQUIRED NO_DEFAULT_PATH)

add_executable(resample-direct direct.cpp "${WORKER}/resize_zimg.cpp")
target_compile_features(resample-direct PRIVATE cxx_std_20)
target_compile_definitions(resample-direct PRIVATE NOMINMAX WIN32_LEAN_AND_MEAN)
target_include_directories(resample-direct PRIVATE "${WORKER}" "${NATIVE_PREFIX}/include" "${VIPS_ROOT}/include"
    "${VIPS_ROOT}/include/glib-2.0" "${VIPS_ROOT}/lib/glib-2.0/include")
target_link_libraries(resample-direct PRIVATE "${ZIMG_LIB}" "${LCMS_LIB}" "${VIPS_LIB}" "${GOBJECT_LIB}" "${GLIB_LIB}" Psapi)
set_property(TARGET resample-direct PROPERTY MSVC_RUNTIME_LIBRARY MultiThreaded)
