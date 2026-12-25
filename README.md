# Mars First Logistics: painting mod

A BepInEx 6 (IL2CPP) mod that lets you paint Mars. Open Photo Mode, press **P** and paint your vehicle, the ground,
rocks, stations, cargo and the sky, in the game's own 32 part colours. The paint is still there when you drive on.

![A race car with a flame livery under a sky painted like Van Gogh's Starry Night](images/starry-night.jpg)

| | |
|---|---|
| ![The colour panel and brush](images/brush.jpg) | ![The same scene in Colouring-in mode](images/starry-night-colouring-in.jpg) |
| The colour panel, in the game's own style | Colouring-in mode: the world turns white, your paint stays |
| ![Writing on a mountainside](images/mountain.jpg) | ![The mountainside in Colouring-in mode](images/mountain-colouring-in.jpg) |
| Write on a mountain by hand | The same mountain in Colouring-in mode |
| ![The race car from the side](images/race-car.jpg) | |
| Vehicle paint stays on when you drive | |

The Starry Night and the race car were painted in the game with this mod's brush, with a script moving the mouse. The
mountain was painted by hand.

This is an unofficial fan mod, not made or supported by Shape Shop. It is a **beta**: it has been tested on one Windows
PC with mouse and keyboard. Multiplayer, gamepads and Steam Deck are untested, and a game update may break it.

## Install

1. In Steam, right-click the game, then **Manage > Browse local files**. This opens the game folder.
2. Download BepInEx, the mod loader. Use this exact build, the one the mod was tested with:
   [BepInEx 6.0.0-be.794, Unity IL2CPP, Windows x64](https://builds.bepinex.dev/projects/bepinex_be/794/BepInEx-Unity.IL2CPP-win-x64-6.0.0-be.794%2B54792c7.zip).
   Extract everything in the zip into the game folder, so `winhttp.dll` sits next to `Mars First Logistics.exe`.
3. Start the game once and wait for the main menu, then quit. This first start is slow (over a minute) and needs the
   internet, because BepInEx is setting itself up.
4. Download `MFLColoringMod.dll` from [Releases](https://github.com/trob9/mars-first-logistics-painting/releases) and
   put it in `BepInEx\plugins` in the game folder.
5. Start the game, open Photo Mode and press **P**.

It is worth backing up your saves first. They are in `%USERPROFILE%\AppData\LocalLow\Shape Shop\Mars First Logistics`.

**To remove it**, delete `MFLColoringMod.dll`. To remove BepInEx as well, delete `winhttp.dll`, `doorstop_config.ini`,
`.doorstop_version`, `changelog.txt` and the `BepInEx` and `dotnet` folders. Your paint is in `BepInEx\colouring`.

### If Windows shows a "blocked" message

Neither BepInEx nor this mod is code-signed, so Windows Smart App Control may block parts of them. On the test PC, with
Smart App Control on, it blocked two files BepInEx generates (`UnityEngine.UnityWebRequestTextureModule.dll` and
`UnityEngine.TerrainPhysicsModule.dll`). The mod doesn't use either and still loaded. If it blocks the mod or BepInEx
itself on your PC, the mod won't work there.

If something else goes wrong, open an issue and attach `BepInEx\LogOutput.log`. It can contain your Windows username, so
check it first.

## Controls

| Input | Does |
|---|---|
| Left mouse | paint |
| Hold right mouse | look around |
| W A S D E Q | move the camera |
| Scroll | brush size |
| Middle mouse | pick up the colour under the brush |
| Z / Y | undo / redo |
| Hold Backspace | clear all paint (can be undone) |
| Space | Colouring-in mode: the world turns white, your paint keeps its colour |
| Tab | hide the panel and hints, for a clean picture |
| Esc or P | put the brush away |

- A stroke stays on the kind of thing it starts on: vehicle, cargo, world or sky. So you can paint a wheel without
  getting any on the ground behind it.
- Paint on the world and cargo belongs to the save it was made in. It is saved when the game saves, and putting the
  brush away makes the game autosave.
- Paint on a vehicle belongs to its design. Edit the vehicle and the paint stays on the parts you keep.
- In multiplayer, paint is only seen by you, and a guest's paint on the world is not saved.

The key can be changed in `BepInEx/config/tom.mfl.coloring.cfg`. Paint is kept in `BepInEx/colouring`.

## Build

You need the .NET 10 SDK, and the game with BepInEx installed and started once. If the game is not in Steam's default
folder, add `-p:GameDir="..."` to the build command.

    dotnet build -c Release
    dotnet run -c Release --project tests

Copy `bin/Release/net6.0/MFLColoringMod.dll` to the game's `BepInEx/plugins`.

## How it works (found by probing the running game, build 25687582)

- The game's shaders have no paintable texture. Mesh `uv.x` is a palette number and `uv.y` an id used for outlines.
  So paint is extra geometry just above the surface. The ground keeps its height in `uv.y` instead of an id.
- Paint uses 32 palette entries nothing else draws with, so it keeps its colour in Colouring-in mode.
- Vehicle parts and cargo are drawn at the `_InterpMat` matrix in their property block, not at their transform.
- Station meshes are only on the graphics card, so they are read back through Direct3D 11.
- `Mesh.triangles` and `Mesh.uv` are stripped from this build; `GetTriangles` and `GetUVs` with lists work.
- `Control.GetPointerPos` stays mid-screen in photo mode; `Save.SaveState` is inlined into `Game.SaveGame`; a parcel's
  `instanceId` changes on every load.
- The `Game` instance is `Conf.g`.

## Licence

[MIT](LICENSE)
