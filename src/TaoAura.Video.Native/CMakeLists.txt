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

# QNN(Hexagon NPU) 通路（2026-12-05 老板令必选项）：TAOAI_QNN_SDK=QAIRT SDK 根目录时实装，
# 未提供=桩（init 恒 false，构建不依赖 SDK，行为零差异）。
set(TAOAI_QNN_SDK "" CACHE PATH "QAIRT SDK root (contains include/QNN)")

add_library(taoai_kernel SHARED src/taoai_kernel.cpp src/taoai_c_api.cpp src/taoai_qnn.cpp src/taoai_audio.cpp)
if(TAOAI_QNN_SDK)
    # 实装口径（2026-12-06 修序）：QNN 定义与头路径必须在 add_library 之后挂目标
    target_compile_definitions(taoai_kernel PRIVATE TAOAI_WITH_QNN)
    target_include_directories(taoai_kernel PRIVATE "${TAOAI_QNN_SDK}/include/QNN")
endif()
target_include_directories(taoai_kernel PRIVATE src ${ncnn_INCLUDE_DIRS})
target_link_libraries(taoai_kernel PRIVATE ncnn)
if(ANDROID)
    target_link_libraries(taoai_kernel PRIVATE dl) # QNN 运行库 dlopen 装载
endif()
target_compile_options(taoai_kernel PRIVATE -O2 -fvisibility=hidden)

# JNI 桥（安卓侧；沙箱冒烟不编译）
if(ANDROID)
    target_sources(taoai_kernel PRIVATE src/taoai_jni.cpp)
    find_library(log-lib log)
    target_link_libraries(taoai_kernel PRIVATE ${log-lib})
endif()
