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
- **Structural geology & relief:** directional mountain ranges, intermontane drainage basins, and asymmetric
  fault-block escarpments follow warped, non-periodic bedrock formations. Hard rock resists erosion into rugged
  uplands and steeper gorges; softer strata wear down into broad valleys and sedimentary basins.
- **Slopes & sediment:** hillslope diffusion, catchment-scaled valley floors, alluvial fans spreading from mountain
  mouths, and talus scree aprons beneath steep cliffs give slopes natural concave-convex profiles.
- **Rivers traced from the terrain:** they rise from a spring in the hills, flow out of a lake, run in from the
  map edge, or end in a lake. Each river flows downhill to the sea or off the map, with valleys, banks, gorges,
  and alluvial floodplain meanders cut to match, fed from its source like the game's own rivers.
- **Its own outside connections:** a four-lane highway, a railway, a ship lane and a power line, planned
  around lakes, valleys, and steep terrain with realistic bridge-vs-tunnel trade-offs (can be turned off to keep
  the base map's).
- **Starting tiles** chosen on dry, gentle land near water.
- **Coasts, rias, fjords & archipelagos:** geology drives the shoreline — hard-rock headlands and cliffs (12-35 m,
  up to 56 m in fjords), recessed sandy bays and river-mouth beaches, low tidal marsh, drowned coastal valleys
  (rias), and fractured strike-aligned archipelagos. On **Fjords** coasts and islands, steep mountains rise right
  behind deep drowned glacial inlets that narrow organically into mountain valleys.
- **Climate-driven water & landforms:** humid regions grow denser branching tributary networks; arid regions
  (Desert, Dry hills, Australian bush) flatten closed basins into salt-pan playas and carve incised dry washes
  (arroyos) plus fields of low dunes; cold and alpine regions carve parabolic U-shaped glacial troughs and cirques
  fed from snowfields, with ice-aligned lakes and drumlins on Boreal/Subarctic plains.
- **Erosion:** rock-controlled stream-power erosion carves branching dendritic V-valleys and gullies into hill and
  mountain sides (sharper in dry badlands, softer under boreal and prairie cover) while keeping plains, roads,
  the starting area, rivers, and shores clean.
- **Tributaries:** side streams join the river where the land drains into it, scaled by climate and the **Streams**
  option (None, Few, Normal or Many), with head streams and side branches.
- **Resources follow the geology:** ore concentrates in hard-rock uplands and ancient shields, oil in sedimentary
  basins and shallow sea shelves, and farmland and groundwater along river and lake plains. Regions shift both
  placement and amounts (half to 1.6 times the base map's).
- **Regions:** Boreal forest, Subarctic, Fjords, Alpine, Highlands and moors, Continental, Mediterranean,
  Subtropical (East Asia), Tropical, Australian bush, Desert, Prairie, Dry hills (ranch), or Random. A region
  switches the city to one of the game's climates (seasons, temperature, rain and snow) and ground textures
  (red rock and dry grass for deserts, dry hills and the bush; alpine, Mediterranean and tropical ground), plants
  its own tree species, and steers the sea, land, river and lakes you leave on Random. "Base map's own" keeps the
  base map's climate and trees.
- **Natural forests:** a tree line, woods along rivers and lakes, woods on shaded slopes and open sunny slopes in
  dry regions, scrub on wet flats, palms and pines by the sea, lone trees and cacti in open land, open woodland
  rather than solid forest in dry regions.
- **Generator panel** in the new-game screen: preset, custom parts, region, sliders for hilliness, water,
  resources and forest, base map, and seed. A seed can be replayed with the same options and base map.

The map is generated once, when the city is created. After that it is an ordinary city.

## Requirements

- Cities: Skylines II 1.7.x (built against 1.7.0f1).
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

`MIX="region=Desert"` picks a region (and, for the Custom style, `sea=`, `land=`, `river=`, `lakes=` parts);
`TREES=1` also writes `<map>_trees.png`, every planted tree coloured by species.
`RES=1` writes `<map>_res.png`: rock map, fertile land, ore and oil, groundwater on relief.
