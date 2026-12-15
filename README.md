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
  cut to match. It is fed from its source like the game's own rivers.
- **Its own outside connections:** a four-lane highway, a railway, a ship lane and a power line, planned
  around the new terrain (can be turned off to keep the base map's).
- **Starting tiles** chosen on dry, gentle land near water.
- **Coast types:** the shore changes along its length between cliffs (12-35 m straight up from deep water, up to 56 m in fjords), sandy
  beaches and low marsh with wide tidal shallows. Regions set the mix: fjords mostly cliffs, Mediterranean and
  highland coasts rocky, prairie coasts marshy, subtropical and tropical coasts mostly beaches with tidal marsh.
- **Fjords:** on Fjords maps with sea, one to five drowned valleys run 2-6 km inland from the coast: narrow, deep
  sea inlets between steep walls, widening and narrowing along the way.
- **Lakes and landforms by region:** glacial land (Boreal, Subarctic, Fjords) has many long lakes lying in one
  direction, the way the ice left them, with low drumlins on Boreal and Subarctic plains; deserts and the Australian bush get fields
  of low dunes; dry regions have few lakes.
- **Erosion:** water draining over the finished terrain carves branching gullies into hill and mountain sides
  (stream power: sqrt(catchment) x slope), up to 30 m deep (over 40 m in desert badlands); plains, roads, the start area, the river and the shore are
  left alone. Sharper in dry regions (badlands), softer in boreal and prairie land.
- **Tributaries:** side streams join the river where the land drains into it: about one per 3 km of river on Normal
  (capped at 2 on Few, 5 on Normal, 10 on Many), short head streams where a river rises in the hills, and side branches on the longer
  tributaries. The **Streams** option sets how many: None, Few, Normal or Many (a land of streams, for wetland or
  river country).
- **Resources follow the land:** a rough rock map (hard old rock in uplands and rugged ground, soft sediment in
  basins and plains) puts ore in hard rock and oil in sedimentary basins and on the shallow sea shelf; farmland and
  groundwater favour river and lake plains. Regions shift it: boreal and fjord land is mostly old rock, prairies deep
  sediment, deserts farm and pump only along rivers, cold and dry regions have less farmland and groundwater.
  The amount follows too: hard-rock and shield maps have more ore, sediment basins and desert or prairie maps more
  oil (half to 1.6 times the base map's).
- **Regions:** Boreal forest, Subarctic, Fjords, Alpine, Highlands and moors, Continental, Mediterranean,
  Subtropical (East Asia), Tropical, Australian bush, Desert, Prairie, Dry hills (ranch), or Random. A region
  switches the city to one of the game's climates (seasons, temperature, rain and snow) and ground textures
  (red rock and dry grass for deserts, dry hills and the bush; alpine, Mediterranean and tropical ground), plants
  its own tree species, and steers the sea, land, river and lakes you leave on Random (Fjords tend to be mountainous coast,
  deserts have few lakes). "Base map's own" keeps the base map's climate and trees.
- **Natural forests:** a tree line, woods along rivers and lakes, woods on shaded slopes and open sunny slopes in
  dry regions, scrub on wet flats, palms and pines by the sea, lone trees and cacti in open land, open woodland
  rather than solid forest in dry regions.
- **Resources** in a few large deposits.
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
