cmake_minimum_required(VERSION 3.20)
project(DynaZipShellExt LANGUAGES CXX)

# Explorer menu for DynaZip: a small in-process COM server that implements IExplorerCommand.
add_library(DynaZip.ShellExt SHARED ShellExt.cpp ShellExt.def)
set_target_properties(DynaZip.ShellExt PROPERTIES CXX_STANDARD 20 CXX_STANDARD_REQUIRED ON)
target_compile_definitions(DynaZip.ShellExt PRIVATE UNICODE _UNICODE WIN32_LEAN_AND_MEAN NOMINMAX)
target_link_libraries(DynaZip.ShellExt PRIVATE shlwapi ole32 shell32 uuid)

if(MSVC)
  # Static CRT: nothing extra to install, and Explorer never loads a CRT it doesn't expect.
  set_property(TARGET DynaZip.ShellExt PROPERTY MSVC_RUNTIME_LIBRARY "MultiThreaded$<$<CONFIG:Debug>:Debug>")
  target_compile_options(DynaZip.ShellExt PRIVATE /W4 /WX /permissive- /guard:cf /sdl)
  target_link_options(DynaZip.ShellExt PRIVATE /guard:cf /DYNAMICBASE /NXCOMPAT)
endif()

# Self-test run in CI: loads the DLL the way Explorer does and checks the menu it builds.
add_executable(DynaZip.ShellExt.Test ShellExtTest.cpp)
set_target_properties(DynaZip.ShellExt.Test PROPERTIES CXX_STANDARD 20 CXX_STANDARD_REQUIRED ON)
target_compile_definitions(DynaZip.ShellExt.Test PRIVATE UNICODE _UNICODE WIN32_LEAN_AND_MEAN NOMINMAX)
target_link_libraries(DynaZip.ShellExt.Test PRIVATE ole32 shell32 uuid)
if(MSVC)
  set_property(TARGET DynaZip.ShellExt.Test PROPERTY MSVC_RUNTIME_LIBRARY "MultiThreaded$<$<CONFIG:Debug>:Debug>")
  target_compile_options(DynaZip.ShellExt.Test PRIVATE /W4 /WX /permissive-)
endif()
