cmake_minimum_required(VERSION 3.25)
project(backdesk-session-rdp LANGUAGES CXX)

set(CMAKE_CXX_STANDARD 17)
set(CMAKE_CXX_STANDARD_REQUIRED ON)

set(FREERDP_SOURCE_DIR "" CACHE PATH "FreeRDP source tree")
set(FREERDP_BUILD_DIR "" CACHE PATH "FreeRDP build tree matching the runtime DLLs")
if(NOT FREERDP_SOURCE_DIR OR NOT FREERDP_BUILD_DIR)
    message(FATAL_ERROR "Set FREERDP_SOURCE_DIR and FREERDP_BUILD_DIR")
endif()

find_library(FREERDP_LIBRARY NAMES freerdp3 libfreerdp3
    PATHS "${FREERDP_BUILD_DIR}/libfreerdp" REQUIRED NO_DEFAULT_PATH)
find_library(FREERDP_CLIENT_LIBRARY NAMES freerdp-client3 libfreerdp-client3
    PATHS "${FREERDP_BUILD_DIR}/client/common" REQUIRED NO_DEFAULT_PATH)
find_library(WINPR_LIBRARY NAMES winpr3 libwinpr3
    PATHS "${FREERDP_BUILD_DIR}/winpr" "${FREERDP_BUILD_DIR}/winpr/libwinpr" REQUIRED NO_DEFAULT_PATH)

add_executable(backdesk-rdp-session backdesk_rdp_session.cpp)
target_include_directories(backdesk-rdp-session PRIVATE
    "${FREERDP_BUILD_DIR}/include"
    "${FREERDP_SOURCE_DIR}/include"
    "${FREERDP_BUILD_DIR}/winpr/include"
    "${FREERDP_SOURCE_DIR}/winpr/include")
target_link_libraries(backdesk-rdp-session PRIVATE "${FREERDP_CLIENT_LIBRARY}" "${FREERDP_LIBRARY}" "${WINPR_LIBRARY}" ws2_32)
target_compile_definitions(backdesk-rdp-session PRIVATE WIN32_LEAN_AND_MEAN NOMINMAX)
if(MINGW)
    target_link_options(backdesk-rdp-session PRIVATE -mconsole)
endif()
