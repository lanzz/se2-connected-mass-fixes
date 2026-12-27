# Connected Mass Fixes (SE2ConnectedMassFix)

Space Engineers 2 prototype plugin. Ships with pistons, rotors, hinges and other subgrids fly like
one ship: they hover without sinking, and arms no longer stretch and spring back. In survival, blueprints
keep their subgrids when placed as projections, and you can build on a piston or rotor before welding it.

## Before you run it

This is a prototype plugin, not part of the game. A plugin is code that runs inside Space
Engineers 2 with the same access to your PC as any program you start, and it is not signed or
checked by anyone. Only run it if you trust the person who gave you this zip, and back up any
save you care about first.

## Try it

1. Unzip anywhere.
2. Double-click `launch.cmd`. It finds Space Engineers 2 through Steam and starts it with the plugin.
   If it can't find Steam, run `.\find-game.ps1 -SteamDir "<folder containing steam.exe>"` once in PowerShell.
3. Load a world, fly a ship with a subgrid (for example a drill on a piston) in gravity, dampeners
   on, and let go of the controls. It should hold its height.

Prefer starting from Steam? Add this to the game's Launch Options instead:
`-plugins:"C:\full\path\to\SE2ConnectedMassFix.dll"`

## What it does

The game works out hovering, dampeners and gyro torque from the mass of the grid that has the
thrusters, and pushes only that grid. Everything attached to it hangs off the joints. With the plugin:

- **Hover:** spare thrust also holds up the attached grids.
- **Dampeners:** braking accounts for the whole ship's mass. While you turn, the ship and anything docked to it
  swing around their common centre. Dampeners leave that swing alone, so the ship doesn't drift when the turn ends.
- **Speedometer:** with something joined to the ship, it shows the speed of that common centre. The game shows the swing
  of the ship's origin instead, so it reads several m/s while a docked ship turns on the spot.
- **Gyros:** turning is planned for the whole ship, so it doesn't overshoot and swing back.
- **Docked ships:** while you fly one ship, the ships docked to it stop braking and stop resisting your turns,
  and your dampeners brake the whole group. Their own dampener setting doesn't change, and they use it again
  when you leave the cockpit. In gravity they still hold up their own weight while your dampeners are on.
- **Pistons and rotors:** each push moves all grids together, so the joints don't have to drag them.

Nothing gets free power. Thrust and torque limits stay the same, and carrying uses fuel. A ship too
weak to lift its whole weight still sinks.

## Subgrid projections

In survival, the game drops every subgrid when you place something as a projection. With the plugin:

- **Blueprints and pastes keep their subgrids.** Each one appears as its own projection, in place.
- **You can build on a projected piston, rotor or hinge before welding it.** Its top part is projected too.
- **Subgrids join up as you weld.** Weld the piston, rotor or hinge first: the game makes the real top part,
  and the subgrid's projection attaches to it. Then weld the subgrid like any other grid.

This works in single player survival. Creative mode already keeps subgrids.

- A subgrid can't be welded before the block that holds it. Until then the welder refuses it.
- Rotors and hinges start at the angle they're projected at, so a folded arm stays folded while you weld it.
- A subgrid held by two pistons or rotors attaches to whichever is welded first. The other one makes its own
  top part, so the second joint may need fixing by hand.
- Undoing a paste also removes its subgrids. Redo brings back only the main grid, with plain top parts.
- New pistons, rotors and hinges hold their position while you weld them, and the top part starts with the
  ship's motion. Once finished, they can move without power, as in the normal game.
- An automatic top part you deleted comes back after reloading the world.
- Copying a projection copies only the grid you aim at.
- Grids joined only by connectors are placed as separate projections and aren't linked.
- Nothing extra is stored in the save. Without the plugin, the subgrids are ordinary separate projections.

## Known limits

- Single player only: it switches itself off when the game runs with multiplayer enabled.
- A ship connected to a station or locked to terrain is left to the game.
- Docked means joined by a connector or a magnet. Passenger seats don't count as flying. If several
  docked ships have a player at the controls, all of those keep dampening.
- If the ship you fly has no working thrusters, the docked ships keep braking, because nothing else could.
  The same goes for gyros. Any working thruster is enough to take over, so a tug that can't brake in some
  direction lets the group drift that way.
- Docked ships count as one ship. A docked ship without working thrusters is carried by the other one.
- Contact forces (a drill pushing against rock) still flex the piston as usual.
- Built against Space Engineers 2 4.1.1.97 (Steam). A game update can break it.

## Logs

- Plugin: `%APPDATA%\SpaceEngineers2\ConnectedMassFix\`. Shows which parts of the plugin are on, and any errors.
- Game: `%APPDATA%\SpaceEngineers2\Temp\Logs\` (search for "Plugin NOT loaded" if nothing happens)

## Third-party

Uses [Harmony](https://github.com/pardeike/Harmony) (`0Harmony.dll`), MIT licence - see
`0Harmony-LICENSE.txt`.

## Build from source

`run-game.ps1` builds, deploys a copy to `bin\Deploy` and launches the game.
`package.ps1` makes the shareable zip in `dist\`.
