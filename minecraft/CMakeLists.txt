cmake_minimum_required(VERSION 3.20)
project(minecraft C)

set(CMAKE_C_STANDARD 99)
set(CMAKE_C_STANDARD_REQUIRED ON)
set(CMAKE_C_EXTENSIONS OFF)

if(NOT CMAKE_BUILD_TYPE AND NOT CMAKE_CONFIGURATION_TYPES)
    set(CMAKE_BUILD_TYPE Debug CACHE STRING "" FORCE)
endif()

option(BUILD_GAME_EXE "Build the standalone executables"      ON)
option(BUILD_GAME_DLL "Build the embeddable shared libraries" ON)
option(COPY_RUNTIME_DLLS "Copy MinGW runtime DLLs next to the built binaries" ON)

# The same objects must be linkable into a .so/.dll.
# No-op on Windows, required on Linux/macOS.
set(CMAKE_POSITION_INDEPENDENT_CODE ON)

if(CMAKE_C_COMPILER_ID MATCHES "GNU|Clang")
    set(CMAKE_C_FLAGS_DEBUG   "-O0 -g")
    set(CMAKE_C_FLAGS_RELEASE "-O2 -fwrapv -DNDEBUG")
endif()

# --- MinGW link fix ---------------------------------------------------------
# mingw-w64's memoryapi.h emits an unused inline MapViewOfFile2 wrapper that
# references __imp_MapViewOfFileNuma2, which isn't in libkernel32.a. Giving each
# function its own section lets the linker discard the unreferenced wrapper.
# MUST appear before any add_library / add_executable.
if(WIN32 AND CMAKE_C_COMPILER_ID MATCHES "GNU|Clang")
    add_compile_options(-ffunction-sections -fdata-sections)
    add_link_options(-Wl,--gc-sections)
endif()
# ---------------------------------------------------------------------------

set(SRC_DIR "${CMAKE_CURRENT_SOURCE_DIR}/src")

get_filename_component(_tc_bin    "${CMAKE_C_COMPILER}" DIRECTORY)
get_filename_component(_tc_prefix "${_tc_bin}" DIRECTORY)
list(APPEND CMAKE_PREFIX_PATH "${_tc_prefix}")

# Shared sources. stb_vorbis.c is #included by sound.c — do NOT list it.
# minecraft.c is deliberately NOT here: it is compiled per-variant so the
# survival build gets its own SURVIVAL define.
set(GAME_SOURCES
        player.c mob.c mob_ai.c timer.c hitresult.c user.c options.c
        jrandom.c save.c math_helper.c java_sort.c inventory.c fps_limiter.c
        paths.c
        level/chunk.c level/level.c level/level_renderer.c level/javaser.c
        level/tile/tile.c phys/aabb.c entity.c character/creature.c
        item/arrow.c item/item.c item/primed_tnt.c
        character/polygon.c character/cube.c
        level/levelgen/level_gen.c
        level/levelgen/synth/synth.c level/levelgen/synth/improved_noise.c
        level/levelgen/synth/perlin_noise.c level/levelgen/synth/distort.c
        particle/particle_engine.c particle/particle.c
        character/zombie_model.c character/mob_zombie_model.c
        character/mob_skeleton_model.c character/quadruped_model.c
        character/mob_creeper_model.c character/mob_spider_model.c
        character/humanoid_armor_model.c
        renderer/textures.c renderer/tessellator.c renderer/texture_fx.c renderer/frustum.c
        gui/font.c gui/screen.c gui/pause_screen.c gui/generate_level_screen.c gui/fov_screen.c
        gui/chat_input_screen.c gui/message_screen.c gui/options_screen.c
        gui/controls_screen.c gui/block_select_screen.c gui/game_over_screen.c gui/fps_screen.c
        net/net_socket.c net/packet.c net/connection.c net/network_player.c
        audio/sound.c
)

if(WIN32)
    list(APPEND GAME_SOURCES audio/audio_backend_win.c)
    set(PLATFORM_LIBS OpenGL::GL OpenGL::GLU ws2_32 winmm)
    find_library(ONECORE_LIBRARY NAMES onecore)
    if(ONECORE_LIBRARY)
        list(APPEND PLATFORM_LIBS "${ONECORE_LIBRARY}")
    endif()
elseif(APPLE)
    list(APPEND GAME_SOURCES audio/audio_backend_coreaudio.c)
    set(PLATFORM_LIBS OpenGL::GL "-framework AudioToolbox" ${CMAKE_DL_LIBS})
else()
    list(APPEND GAME_SOURCES audio/audio_backend_alsa.c)
    find_package(ALSA REQUIRED)
    # ${CMAKE_DL_LIBS} = dl, needed by paths.c for dladdr
    set(PLATFORM_LIBS OpenGL::GL OpenGL::GLU ALSA::ALSA m ${CMAKE_DL_LIBS})
endif()

list(TRANSFORM GAME_SOURCES PREPEND "${SRC_DIR}/")

find_package(OpenGL REQUIRED)
find_package(GLEW   REQUIRED)
find_package(Threads REQUIRED)

# ZLIB, with a fallback for MinGW's import-library naming.
find_package(ZLIB QUIET)
if(NOT ZLIB_FOUND)
    find_path(ZLIB_INCLUDE_DIR NAMES zlib.h HINTS "${_tc_prefix}/include")
    find_library(ZLIB_LIBRARY NAMES z zlib zdll HINTS "${_tc_prefix}/lib")
    if(ZLIB_INCLUDE_DIR AND ZLIB_LIBRARY)
        add_library(ZLIB::ZLIB UNKNOWN IMPORTED)
        set_target_properties(ZLIB::ZLIB PROPERTIES
                IMPORTED_LOCATION "${ZLIB_LIBRARY}"
                INTERFACE_INCLUDE_DIRECTORIES "${ZLIB_INCLUDE_DIR}")
        message(STATUS "ZLIB fallback: ${ZLIB_LIBRARY}")
    else()
        message(FATAL_ERROR "ZLIB not found — install mingw-w64-x86_64-zlib and check your toolchain.")
    endif()
endif()

find_package(glfw3 CONFIG QUIET)
if(TARGET glfw)
    set(GLFW_LIB glfw)
elseif(TARGET glfw3)
    set(GLFW_LIB glfw3)
else()
    find_library(GLFW_LIB NAMES glfw glfw3 REQUIRED)
endif()

set(COMMON_LIBS ${GLFW_LIB} GLEW::GLEW ZLIB::ZLIB Threads::Threads ${PLATFORM_LIBS})

# --- runtime DLLs ----------------------------------------------------------
set(RUNTIME_DLLS "")
if(WIN32 AND COPY_RUNTIME_DLLS)
    file(GLOB _dll_z    "${_tc_prefix}/bin/libz-*.dll"
            "${_tc_prefix}/bin/libz.dll"
            "${_tc_prefix}/bin/zlib*.dll")
    file(GLOB _dll_glfw "${_tc_prefix}/bin/*glfw*.dll")
    file(GLOB _dll_glew "${_tc_prefix}/bin/*glew*.dll")
    file(GLOB _dll_rt   "${_tc_prefix}/bin/libwinpthread*.dll"
            "${_tc_prefix}/bin/libgcc_s_*.dll"
            "${_tc_prefix}/bin/libstdc++*.dll")
    set(RUNTIME_DLLS ${_dll_z} ${_dll_glfw} ${_dll_glew} ${_dll_rt})
    if(RUNTIME_DLLS)
        list(REMOVE_DUPLICATES RUNTIME_DLLS)
        message(STATUS "Runtime DLLs to copy: ${RUNTIME_DLLS}")
    else()
        message(WARNING "No runtime DLLs found in ${_tc_prefix}/bin — the exe will need the MSYS2 shell.")
    endif()
endif()

# --- object libraries ------------------------------------------------------
# Two builds of the same sources. The embedded one needs MC_EMBEDDED PUBLIC so
# player.c / options.c / save.c / textures.c see it too — otherwise Player_turn
# still calls glfwSetCursorPos from the game thread (GLFW is main-thread-only).
macro(mc_add_object_lib name)
    add_library(${name} OBJECT ${GAME_SOURCES})
    target_include_directories(${name} PUBLIC "${SRC_DIR}")
    if(CMAKE_C_COMPILER_ID MATCHES "GNU|Clang")
        target_compile_options(${name} PUBLIC -Wall -Wextra)
    endif()
    target_link_libraries(${name} PUBLIC ${COMMON_LIBS})
endmacro()

if(BUILD_GAME_EXE)
    mc_add_object_lib(game_common)
endif()

if(BUILD_GAME_DLL)
    mc_add_object_lib(game_common_emb)
    target_compile_definitions(game_common_emb PUBLIC MC_EMBEDDED=1)
endif()

# --- variants --------------------------------------------------------------
set(MC_TARGETS "")

macro(mc_add_variant name survival embedded)
    if(${embedded})
        add_library(${name} SHARED "${SRC_DIR}/minecraft.c")
        target_compile_definitions(${name} PRIVATE MC_EMBEDDED=1)
        set_target_properties(${name} PROPERTIES PREFIX "")  # mcclassic.dll
        target_link_libraries(${name} PRIVATE game_common_emb)
    else()
        add_executable(${name} "${SRC_DIR}/minecraft.c")
        target_link_libraries(${name} PRIVATE game_common)
    endif()
    if(${survival})
        target_compile_definitions(${name} PRIVATE SURVIVAL)
    endif()
    list(APPEND MC_TARGETS ${name})
endmacro()

if(BUILD_GAME_EXE)
    mc_add_variant(minecraft          OFF OFF)
    mc_add_variant(minecraft-survival ON  OFF)
endif()

if(BUILD_GAME_DLL)
    mc_add_variant(mcclassic          OFF ON)
    mc_add_variant(mcclassic-survival ON  ON)
endif()

if(NOT MC_TARGETS)
    message(FATAL_ERROR "BUILD_GAME_EXE and BUILD_GAME_DLL are both OFF - nothing to build.")
endif()

# A plugin DLL should not depend on libgcc_s_seh-1.dll being findable.
if(WIN32 AND CMAKE_C_COMPILER_ID MATCHES "GNU")
    foreach(tgt mcclassic mcclassic-survival)
        if(TARGET ${tgt})
            target_link_options(${tgt} PRIVATE -static-libgcc)
        endif()
    endforeach()
endif()

# Release = GUI subsystem, executables only.
foreach(tgt IN LISTS MC_TARGETS)
    get_target_property(_mc_type ${tgt} TYPE)
    if(WIN32 AND _mc_type STREQUAL "EXECUTABLE")
        set_target_properties(${tgt} PROPERTIES WIN32_EXECUTABLE $<CONFIG:Release>)
    endif()
endforeach()

# --- post-build: resources + DLLs beside every binary ----------------------
set(RESOURCES_DIR "${CMAKE_CURRENT_SOURCE_DIR}/resources")
if(NOT EXISTS "${RESOURCES_DIR}")
    set(RESOURCES_DIR "${SRC_DIR}/resources")
endif()

foreach(tgt IN LISTS MC_TARGETS)
    if(EXISTS "${RESOURCES_DIR}")
        add_custom_command(TARGET ${tgt} POST_BUILD
                COMMAND ${CMAKE_COMMAND} -E copy_directory
                "${RESOURCES_DIR}" "$<TARGET_FILE_DIR:${tgt}>/resources"
                COMMENT "Copying resources/ next to ${tgt}")
    endif()
    if(RUNTIME_DLLS)
        add_custom_command(TARGET ${tgt} POST_BUILD
                COMMAND ${CMAKE_COMMAND} -E copy_if_different
                ${RUNTIME_DLLS} "$<TARGET_FILE_DIR:${tgt}>"
                COMMAND_EXPAND_LISTS
                COMMENT "Copying runtime DLLs next to ${tgt}")
    endif()
endforeach()

if(NOT EXISTS "${RESOURCES_DIR}")
    message(WARNING "resources/ not found at the project root or in src/ — copy c0.30/resources there.")
endif()

# --- optional: redirect the embedded DLLs to a fixed folder ----------------
# Leave this EMPTY when using MC_CS_PAYLOAD_DIR below; the payload copy already
# places the DLLs, and setting both just writes them twice.
set(MC_DLL_OUTPUT_DIR "" CACHE PATH "Output dir for the embedded shared libraries")
if(MC_DLL_OUTPUT_DIR)
    foreach(tgt mcclassic mcclassic-survival)
        if(TARGET ${tgt})
            set_target_properties(${tgt} PROPERTIES
                    RUNTIME_OUTPUT_DIRECTORY "${MC_DLL_OUTPUT_DIR}"
                    LIBRARY_OUTPUT_DIRECTORY "${MC_DLL_OUTPUT_DIR}"
                    ARCHIVE_OUTPUT_DIRECTORY "${MC_DLL_OUTPUT_DIR}")
            # Multi-config generators (VS/Xcode) otherwise append a per-config subdir.
            foreach(cfg DEBUG RELEASE RELWITHDEBINFO MINSIZEREL)
                set_target_properties(${tgt} PROPERTIES
                        RUNTIME_OUTPUT_DIRECTORY_${cfg} "${MC_DLL_OUTPUT_DIR}"
                        LIBRARY_OUTPUT_DIRECTORY_${cfg} "${MC_DLL_OUTPUT_DIR}"
                        ARCHIVE_OUTPUT_DIRECTORY_${cfg} "${MC_DLL_OUTPUT_DIR}")
            endforeach()
        endif()
    endforeach()
endif()

# --- payload for the C# project -------------------------------------------
# Layout: <root>/minecraft (this project), <root>/MinecraftKSA (C# project).
# Build order is C first, then C#: this post-build step fills
# MinecraftKSA/minecraft/, and the csproj globs that folder into its output.
# Only the embedded DLLs are copied — no .exe, no .lib/.exp import libraries.
set(MC_CS_PAYLOAD_DIR "${CMAKE_CURRENT_SOURCE_DIR}/../MinecraftKSA/minecraft"
        CACHE PATH "Copy embedded DLLs + runtime DLLs here (empty to disable)")
option(MC_CS_PAYLOAD_RESOURCES "Also copy resources/ into MC_CS_PAYLOAD_DIR" ON)

if(BUILD_GAME_DLL AND MC_CS_PAYLOAD_DIR)
    get_filename_component(MC_CS_PAYLOAD_DIR_ABS "${MC_CS_PAYLOAD_DIR}" ABSOLUTE)
    message(STATUS "C# payload dir: ${MC_CS_PAYLOAD_DIR_ABS}")

    foreach(tgt mcclassic mcclassic-survival)
        if(TARGET ${tgt})
            # $<TARGET_FILE> resolves wherever the DLL actually landed, so this works
            # whether or not MC_DLL_OUTPUT_DIR redirected it.
            add_custom_command(TARGET ${tgt} POST_BUILD
                    COMMAND ${CMAKE_COMMAND} -E make_directory "${MC_CS_PAYLOAD_DIR_ABS}"
                    COMMAND ${CMAKE_COMMAND} -E copy_if_different
                    "$<TARGET_FILE:${tgt}>" "${MC_CS_PAYLOAD_DIR_ABS}"
                    COMMENT "Copying ${tgt} -> C# payload dir")

            if(RUNTIME_DLLS)
                add_custom_command(TARGET ${tgt} POST_BUILD
                        COMMAND ${CMAKE_COMMAND} -E copy_if_different
                        ${RUNTIME_DLLS} "${MC_CS_PAYLOAD_DIR_ABS}"
                        COMMAND_EXPAND_LISTS
                        COMMENT "Copying runtime DLLs -> C# payload dir")
            endif()

            if(MC_CS_PAYLOAD_RESOURCES AND EXISTS "${RESOURCES_DIR}")
                add_custom_command(TARGET ${tgt} POST_BUILD
                        COMMAND ${CMAKE_COMMAND} -E copy_directory
                        "${RESOURCES_DIR}" "${MC_CS_PAYLOAD_DIR_ABS}/resources"
                        COMMENT "Copying resources/ -> C# payload dir")
            endif()
        endif()
    endforeach()
endif()