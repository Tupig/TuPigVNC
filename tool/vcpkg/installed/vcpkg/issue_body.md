Package: vcpkg-make:x64-windows@2026-07-09#2

**Host Environment**

- Host: x64-windows
- Compiler: MSVC 19.52.37029.0
- CMake Version: 4.4.5
-    vcpkg-tool version: 2026-11-30-43a535d19973ad34883828ded8ccac274e6905ed
    vcpkg-scripts version: unknown

**To Reproduce**

`vcpkg install zlib libjpeg-turbo pixman nettle`

**Failure logs**

```
-- Using cached automake-1.17.tar.gz
-- Extracting source G:/VNCView/tool/vcpkg/downloads/automake-1.17.tar.gz
CMake Error at scripts/cmake/vcpkg_extract_source_archive.cmake:153 (file):
  file RENAME failed to rename

    G:/VNCView/tool/vcpkg/buildtrees/vcpkg-make/src/automake-1-c362683103.clean.tmp/automake-1.17

  to

    G:/VNCView/tool/vcpkg/buildtrees/vcpkg-make/src/automake-1-c362683103.clean

  because: 拒绝访问。



Call Stack (most recent call first):
  ports/vcpkg-make/portfile.cmake:12 (vcpkg_extract_source_archive)
  scripts/ports.cmake:210 (include)



```

