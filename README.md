## Building (windows)
1. .NET 10 SDK: The project targets net10.0. You must have the .NET 10 SDK installed.
2. Kitten Space Agency (KSA): Must be installed at the default path (C:\Program Files\Kitten Space Agency) so the local assembly references (KSA.dll, Brutal.*.dll, Planet.*.dll) can resolve.
3. Must build the minecraft shared library in [](in this directory) before building the .NET portion of the project.
4. Ensure that the /MinecraftKSA/MinecraftKSA/minecraft directory has the dlls from step 3 (should be copied automatically).
5. Open a terminal in the MinecraftKSA project directory and run:

   ```
   dotnet build -c Release
   ```
