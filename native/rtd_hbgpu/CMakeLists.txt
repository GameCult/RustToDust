cmake_minimum_required(VERSION 3.22)

project(rtd_hbgpu VERSION 0.1.0 LANGUAGES C CXX)

set(CMAKE_POSITION_INDEPENDENT_CODE ON)

if(MSVC)
    set(CMAKE_MSVC_RUNTIME_LIBRARY "MultiThreaded$<$<CONFIG:Debug>:Debug>")
endif()

# Resolve pinned HarfBuzz 15.2.0 source
set(RTD_HARFBUZZ_DIR "" CACHE PATH "Path to HarfBuzz 15.2.0 source directory")
if(NOT RTD_HARFBUZZ_DIR AND DEFINED ENV{RTD_HARFBUZZ_DIR} AND EXISTS "$ENV{RTD_HARFBUZZ_DIR}/CMakeLists.txt")
    set(RTD_HARFBUZZ_DIR "$ENV{RTD_HARFBUZZ_DIR}")
elseif(NOT RTD_HARFBUZZ_DIR AND EXISTS "${CMAKE_CURRENT_SOURCE_DIR}/../../extern/harfbuzz/CMakeLists.txt")
    set(RTD_HARFBUZZ_DIR "${CMAKE_CURRENT_SOURCE_DIR}/../../extern/harfbuzz")
elseif(NOT RTD_HARFBUZZ_DIR AND EXISTS "F:/aeth-wt/text-probe-gpu-build2/src/harfbuzz/CMakeLists.txt")
    set(RTD_HARFBUZZ_DIR "F:/aeth-wt/text-probe-gpu-build2/src/harfbuzz")
endif()

# Minimal HarfBuzz configuration: zero ICU/FreeType/Cairo/Glib/Subset/Raster/Vector bloat
set(BUILD_SHARED_LIBS OFF CACHE BOOL "" FORCE)
set(HB_HAVE_CAIRO OFF CACHE BOOL "" FORCE)
set(HB_HAVE_FREETYPE OFF CACHE BOOL "" FORCE)
set(HB_HAVE_GRAPHITE2 OFF CACHE BOOL "" FORCE)
set(HB_HAVE_GLIB OFF CACHE BOOL "" FORCE)
set(HB_HAVE_ICU OFF CACHE BOOL "" FORCE)
set(HB_HAVE_GOBJECT OFF CACHE BOOL "" FORCE)
set(HB_HAVE_INTROSPECTION OFF CACHE BOOL "" FORCE)
set(HB_HAVE_CORETEXT OFF CACHE BOOL "" FORCE)
set(HB_HAVE_UNISCRIBE OFF CACHE BOOL "" FORCE)
set(HB_HAVE_GDI OFF CACHE BOOL "" FORCE)
set(HB_HAVE_DIRECTWRITE OFF CACHE BOOL "" FORCE)
set(HB_BUILD_UTILS OFF CACHE BOOL "" FORCE)
set(HB_BUILD_SUBSET OFF CACHE BOOL "" FORCE)
set(HB_BUILD_RASTER OFF CACHE BOOL "" FORCE)
set(HB_BUILD_VECTOR OFF CACHE BOOL "" FORCE)
set(HB_BUILD_GPU ON CACHE BOOL "" FORCE)
set(HB_BUILD_GPU_DEMO OFF CACHE STRING "" FORCE)

if(RTD_HARFBUZZ_DIR AND EXISTS "${RTD_HARFBUZZ_DIR}/CMakeLists.txt")
    add_subdirectory("${RTD_HARFBUZZ_DIR}" "${CMAKE_CURRENT_BINARY_DIR}/harfbuzz" EXCLUDE_FROM_ALL)
else()
    include(FetchContent)
    FetchContent_Declare(
        harfbuzz
        URL "https://github.com/harfbuzz/harfbuzz/releases/download/15.2.0/harfbuzz-15.2.0.tar.xz"
        URL_HASH SHA256=e2ec49090744383cdbe7df808c1cedaafba06a97be8dc4211fe546ba585f12cb
    )
    FetchContent_MakeAvailable(harfbuzz)
endif()

add_library(rtd_hbgpu SHARED rtd_hbgpu.c)
target_link_libraries(rtd_hbgpu PRIVATE harfbuzz-gpu harfbuzz)
target_include_directories(rtd_hbgpu
    PUBLIC "${CMAKE_CURRENT_SOURCE_DIR}/include"
    PRIVATE "${harfbuzz_SOURCE_DIR}/src"
)
if(RTD_HARFBUZZ_DIR)
    target_include_directories(rtd_hbgpu PRIVATE "${RTD_HARFBUZZ_DIR}/src")
endif()

target_compile_features(rtd_hbgpu PRIVATE c_std_17)
target_compile_definitions(rtd_hbgpu PRIVATE RTD_HBGPU_EXPORTS)

if(MSVC)
    set_property(TARGET rtd_hbgpu PROPERTY MSVC_RUNTIME_LIBRARY "MultiThreaded$<$<CONFIG:Debug>:Debug>")
    target_compile_options(harfbuzz PRIVATE $<$<CONFIG:Release>:/O2 /GL /Gy>)
    target_compile_options(harfbuzz-gpu PRIVATE $<$<CONFIG:Release>:/O2 /GL /Gy>)
    target_compile_options(rtd_hbgpu PRIVATE $<$<CONFIG:Release>:/O2 /GL /Gy>)
    target_link_options(rtd_hbgpu PRIVATE $<$<CONFIG:Release>:/OPT:REF /OPT:ICF /LTCG>)
elseif(CMAKE_C_COMPILER_ID MATCHES "GNU|Clang")
    target_compile_options(rtd_hbgpu PRIVATE $<$<CONFIG:Release>:-O2 -ffunction-sections -fdata-sections>)
    if(NOT APPLE)
        target_link_options(rtd_hbgpu PRIVATE $<$<CONFIG:Release>:-Wl,--gc-sections>)
    endif()
endif()

set_target_properties(rtd_hbgpu PROPERTIES
    C_VISIBILITY_PRESET hidden
    CXX_VISIBILITY_PRESET hidden
    VISIBILITY_INLINES_HIDDEN ON
    RUNTIME_OUTPUT_DIRECTORY "${CMAKE_BINARY_DIR}/bin/$<CONFIG>"
    LIBRARY_OUTPUT_DIRECTORY "${CMAKE_BINARY_DIR}/bin/$<CONFIG>"
    ARCHIVE_OUTPUT_DIRECTORY "${CMAKE_BINARY_DIR}/lib"
)
if(MINGW)
    set_property(TARGET rtd_hbgpu PROPERTY PREFIX "")
endif()
