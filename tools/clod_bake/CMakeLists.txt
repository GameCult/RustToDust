# Offline .clod v1 Cluster-DAG Builder (clod_bake)
#
# Out-of-tree Windows build (2 lines):
#   cmake -S tools/clod_bake -B F:/Temp/clod_bake_build -DMESHOPT_DIR=F:/Projects/godot/thirdparty/meshoptimizer -DZLIB_DIR=F:/Projects/godot/thirdparty/zlib
#   cmake --build F:/Temp/clod_bake_build --config Release
#
cmake_minimum_required(VERSION 3.20)
project(clod_bake LANGUAGES C CXX)

set(CMAKE_CXX_STANDARD 17)
set(CMAKE_CXX_STANDARD_REQUIRED ON)
set(CMAKE_CXX_EXTENSIONS OFF)

set(MESHOPT_DIR "F:/Projects/godot/thirdparty/meshoptimizer" CACHE PATH "Path to meshoptimizer source directory")
set(ZLIB_DIR "F:/Projects/godot/thirdparty/zlib" CACHE PATH "Path to zlib source directory")

if(NOT EXISTS "${MESHOPT_DIR}/meshoptimizer.h")
    message(FATAL_ERROR "meshoptimizer.h not found in MESHOPT_DIR='${MESHOPT_DIR}'")
endif()
if(NOT EXISTS "${ZLIB_DIR}/zlib.h")
    message(FATAL_ERROR "zlib.h not found in ZLIB_DIR='${ZLIB_DIR}'")
endif()

file(GLOB MESHOPT_SOURCES CONFIGURE_DEPENDS "${MESHOPT_DIR}/*.cpp")
file(GLOB ZLIB_SOURCES CONFIGURE_DEPENDS "${ZLIB_DIR}/*.c")

add_library(clod_zlib STATIC ${ZLIB_SOURCES})
target_include_directories(clod_zlib PUBLIC "${ZLIB_DIR}")
if(MSVC)
    target_compile_definitions(clod_zlib PRIVATE _CRT_SECURE_NO_WARNINGS)
    target_compile_options(clod_zlib PRIVATE /W0)
endif()

add_library(clod_meshopt STATIC ${MESHOPT_SOURCES})
target_include_directories(clod_meshopt PUBLIC "${MESHOPT_DIR}")
if(MSVC)
    target_compile_options(clod_meshopt PRIVATE /W3)
endif()

add_executable(clod_bake clod_bake.cpp)
target_include_directories(clod_bake PRIVATE
    "${CMAKE_CURRENT_SOURCE_DIR}/../../third_party/meshoptimizer"
    "${MESHOPT_DIR}"
    "${ZLIB_DIR}"
)
target_link_libraries(clod_bake PRIVATE clod_meshopt clod_zlib)

if(MSVC)
    target_compile_definitions(clod_bake PRIVATE _CRT_SECURE_NO_WARNINGS NOMINMAX)
    target_compile_options(clod_bake PRIVATE /W4 /permissive-)
else()
    target_compile_options(clod_bake PRIVATE -Wall -Wextra -Wpedantic)
endif()
