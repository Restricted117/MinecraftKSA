## Building (windows)
1. Install [https://www.msys2.org](MSYS2)
2. Open the MSYS2 UCRT64 terminal and install the required toolchain and dependencies:

```
   # Update package database
pacman -Syu

# Install build tools
pacman -S mingw-w64-ucrt-x86_64-cmake \
          mingw-w64-ucrt-x86_64-ninja \
          mingw-w64-ucrt-x86_64-gcc

# Install game dependencies
pacman -S mingw-w64-ucrt-x86_64-glfw \
          mingw-w64-ucrt-x86_64-glew \
          mingw-w64-ucrt-x86_64-zlib
```

3. Open your MSYS2 UCRT64 terminal, navigate to the project root, and run:

```
# 1. Configure the build (Release mode, using Ninja)
cmake -B build -G Ninja -DCMAKE_BUILD_TYPE=Release

# 2. Compile all targets (Executables + DLLs)
cmake --build build

# OR: Build only the KSA embeddable DLL
cmake --build build --target mcclassic
```

### Other build targets
| Target   | Output                | Description          |  
|-----------|----------------------------|------------------|  
| minecraft  | .exe  | standalone creative    |  
| minecraft-survival  | .exe   | standalone survival     |  
| mcclassic    | .dll       | embedded for KSA |  
| mcclassic-survival | .dll  | mc survival embedded for KSA    |
