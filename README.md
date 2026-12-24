**Last tested KSA version for latest release: v2026.12.16.6121**

## MinecraftKSA
MinecraftKSA is a KSA mod that adds a vehicle part that is an in world screen that allows you to play minecraft on it. You can also spawn floating screens using the Minecraft tab on the menu bar. This mod uses a version of [minecraft rewritten in C](https://github.com/degradka/mc-classic-c).

### Modifications
The minecraft portion of this project was made by [degradka](https://github.com/degradka/mc-classic-c). He rewrote minecraft in C using decompiled source code. My modifications to his code include: adjustable FPS limiter, adjustable FOV, and modifications so that it can be used as a shared library for a KSA mod.

## Installation
MinecraftKSA supports manual installation through StarMap or by using the mod loader Borea.

### Borea
1. Install [Borea](https://github.com/KSAModding/Borea)
2. Search for MinecraftKSA and install.
3. Launch from Borea to use the mod.

### StarMap
1. Follow the install instructions and install [StarMap](https://github.com/StarMapLoader/StarMap).
2. Download and extract the latest release MinecraftKSA from the releases.
3. Place the MinecraftKSA folder into ```Documents/My Games/Kitten Space Agency/mods/``` (recommended, persists across game updates) or ```<KSA Installation>/Content/<ModName>/```
   make sure the mod is ```MinecraftKSA/<mod files>``` and not ```MinecraftKSA/MinecraftKSA/<mod files>```
4. Open ```Documents/My Games/Kitten Space Agency/manifest.toml``` and add this to it and save:
```
[[mods]]
id = "MinecraftKSA"
enabled = true
```

## Gallery

### Part Screen
![Part Screen](https://github.com/Restricted117/MinecraftKSA/blob/master/images/partScreen.png?raw=true)

### IVA Screen
![IVA Screen](https://github.com/Restricted117/MinecraftKSA/blob/master/images/normalIVA.png?raw=true)

### IVA wide Curved Screen
![Part wide Curved Screen](https://github.com/Restricted117/MinecraftKSA/blob/master/images/ultraWideIVA.png?raw=true)

### Scaled Screens
Can be scaled using the in game scaling tool
![Scaled Screens](https://github.com/Restricted117/MinecraftKSA/blob/master/images/scaledScreens.png?raw=true)

### Screen Lighting
![Screen Lighting](https://github.com/Restricted117/MinecraftKSA/blob/master/images/lighting.png?raw=true)

## Building (windows)
1. This project targets net10.0. You must have the .NET 10 SDK installed.
2. Kitten Space Agency: Must be installed at the default path (C:\Program Files\Kitten Space Agency) so the local assembly references (KSA.dll, Brutal.*.dll, Planet.*.dll) can resolve.
3. Must build the minecraft shared library in [in this directory](https://github.com/Restricted117/MinecraftKSA/tree/master/minecraft) before building the .NET portion of the project.
4. Ensure that the /MinecraftKSA/MinecraftKSA/minecraft directory has the dlls from step 3 (should be copied automatically).
5. Open a terminal in the MinecraftKSA project directory and run:

   ```
   dotnet build -c Release
   ```
