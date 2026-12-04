# RandomMap

A Cities: Skylines II mod that generates a new map every time you start a city.

Pick **Random Map** in the new-game map list. The mod loads one of the game's default maps as a base, for its
climate and theme. Before the city starts, it replaces the terrain, water, natural resources and forests with a
freshly generated map.

![A generated Mountains map in the Preview tool](docs/preview.jpg)

*A generated Mountains map in the Preview tool. Left: the playable area with lakes, the starting tiles (red), and
the highway, railway and power line. Right: the world map, then fertile land, ore, oil and groundwater.*

## Features

- **Presets:** Surprise Me, Island, Archipelago, Coast, River Valley, Mountains, Lakes, or a **Custom** mix of
  sea (none / coast / island / archipelago), land (flat to mountainous), river and lakes.
- **Rivers traced from the terrain:** they rise from a spring in the hills, flow out of a lake, run in from the
  map edge, or end in a lake. Each river flows downhill to the sea or off the map, with valleys, banks and gorges
  cut to match. It is fed from its source like the game's own rivers, so dams work.
- **Its own outside connections:** a four-lane highway, a railway, a ship lane and a power line, planned
  around the new terrain (can be turned off to keep the base map's).
- **Starting tiles** chosen on dry, gentle land near water.
- **Resources** in a few large deposits; forests planted from the base map's tree species.
- **Generator panel** in the new-game screen: preset, custom parts, sliders for hilliness, water, resources and
  forest, base map, and seed. A seed can be replayed.

The map is generated once, when the city is created. After that it is an ordinary city.

## Requirements

- Cities: Skylines II 1.6.x (built against 1.6.2f1).
- Harmony at runtime, from BepInEx 5 or a Harmony mod.

## Installing

1. Download `RandomMap-<version>.zip` from [Releases](../../releases).
2. Extract it into the game's `Mods` folder, so you get `Mods/RandomMap/RandomMap.dll`:
   - Windows: `%USERPROFILE%\AppData\LocalLow\Colossal Order\Cities Skylines II\Mods\`
   - Linux (Proton): the same path inside the game's prefix,
     `steamapps/compatdata/949230/pfx/drive_c/users/steamuser/AppData/LocalLow/...`
3. Start the game and pick **Random Map** in the new-game map list.

## Building

The project references the game's assemblies directly, so it builds with the plain .NET SDK on Linux or
Windows, without the official modding toolchain.

```sh
dotnet build -c Release -p:GameDir="/path/to/Cities Skylines II"
```

Copy `bin/Release/RandomMap.dll` and `UI/RandomMap.mjs` into
`<user data>/Cities Skylines II/Mods/RandomMap/`. The `.mjs` must sit in the mod folder's root.
Close the game first: overwriting a loaded mod DLL crashes it.

## Preview tool

`Preview/` runs the same generator outside the game and writes PNGs: relief, water, connections, start area
and resources.

```sh
cd Preview && dotnet run -c Release -- out/ Mountains 42 --own
```
