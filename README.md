**Last tested KSA version for latest release: v2026.12.7.6067**

## MinecraftKSA
MinecraftKSA is a KSA mod that adds a vehicle part that is an in world screen that allows you to play minecraft on it. You can also spawn floating screens using the Minecraft tab on the menu bar. This mod uses a version of [minecraft rewritten in C](https://github.com/degradka/mc-classic-c).

### Modifications
The minecraft portion of this project was made by [degradka](https://github.com/degradka/mc-classic-c). His project list the changes from the original source code. My modifications to his code include: adjustable FPS limiter, adjustable FOV, and modifications so that it can be used as a shared library for a KSA mod.

## Gallery

### Part Screen
![Part Screen]()

### IVA Screen
![IVA Screen]()

### Part wide Curved Screen
![Part wide Curved Screen]()

### Scaled Screens
![Scaled Screens]()

### Screen Lighting
![Screen Lighting]()

## Building (windows)
1. .NET 10 SDK: The project targets net10.0. You must have the .NET 10 SDK installed.
2. Kitten Space Agency (KSA): Must be installed at the default path (C:\Program Files\Kitten Space Agency) so the local assembly references (KSA.dll, Brutal.*.dll, Planet.*.dll) can resolve.
3. Must build the minecraft shared library in [](in this directory) before building the .NET portion of the project.
4. Ensure that the /MinecraftKSA/MinecraftKSA/minecraft directory has the dlls from step 3 (should be copied automatically).
5. Open a terminal in the MinecraftKSA project directory and run:

   ```
   dotnet build -c Release
   ```
