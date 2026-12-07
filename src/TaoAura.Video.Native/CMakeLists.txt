cmake_minimum_required(VERSION 3.18)
project(TaoAuraVideoNative CXX)

set(CMAKE_CXX_STANDARD 17)
set(CMAKE_CXX_STANDARD_REQUIRED ON)

# ncnn：安卓侧由 NDK 工具链文件提供（ncnn-<abi>/lib/cmake/ncnn）；
# 沙箱侧指向 aibench 已编译的 ncnn（VULKAN=OFF）。
if(NOT ncnn_DIR)
    set(ncnn_DIR "" CACHE PATH "ncnn install prefix (contains lib/cmake/ncnn)")
endif()

find_package(ncnn REQUIRED)

add_library(taoai_kernel SHARED src/taoai_kernel.cpp src/taoai_c_api.cpp)
target_include_directories(taoai_kernel PRIVATE src ${ncnn_INCLUDE_DIRS})
target_link_libraries(taoai_kernel PRIVATE ncnn)
target_compile_options(taoai_kernel PRIVATE -O2 -fvisibility=hidden)

# JNI 桥（安卓侧；沙箱冒烟不编译）
if(ANDROID)
    target_sources(taoai_kernel PRIVATE src/taoai_jni.cpp)
    find_library(log-lib log)
    target_link_libraries(taoai_kernel PRIVATE ${log-lib})
endif()
