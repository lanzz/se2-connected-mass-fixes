# Connected Mass Fixes (SE2ConnectedMassFix)

Space Engineers 2 prototype plugin. Ships with pistons, rotors, hinges and other subgrids fly like
one ship: they hover without sinking, arms no longer stretch and spring back, and any seat flies the whole ship.
In survival, blueprints keep their subgrids when placed as projections, and you can build on a piston or rotor
before welding it. The Control Panel lists subgrids under their ship, and a toolbar slot can control a single
rotor, hinge or piston.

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

- **One ship:** everything joined by pistons, rotors and hinges hovers and brakes as one ship, whether or not anyone is
  flying it. It doesn't matter which grid has the thrusters, or which grid gets pushed.
- **Empty seats:** while nobody flies, the dampener setting of the main grid counts for the whole ship. The main grid
  is the one that isn't mounted on another grid, or else the heaviest.
- **Gyros:** turning is planned for the whole ship, so it doesn't overshoot and swing back.
- **Flying from any seat:** a cockpit or control seat controls the thrusters on all the ship's grids, whether
  the seat is on the main grid or on a piston, rotor or hinge.
  While you fly, all of them follow the dampener switch and speed limit of the seat's grid.
- **Straight thrust:** forward is forward from your seat, even if the seat or a thruster pod is turned and the
  thrusters aren't equally strong. The plugin uses whatever thrusters help at that moment and lets others cancel the
  sideways part. Where too little can cancel it, strong thrusters run at less than full power. Matching thrusters
  fire alike. Braking and the speed limit follow the seat's directions too.
- **One dampener switch:** switching dampeners from any seat switches them on every grid of the ship, so they
  stay that way when you leave or change seats. A new piston, rotor or hinge top starts with the setting of
  the grid it's mounted on. Docked ships keep their own setting.
- **All gyros together:** while you fly, the ship turns with the torque of all its gyros, whichever grid
  they're on.
- **Docked ships:** while you fly one ship, the ships docked to it stop braking and stop resisting your turns,
  and your dampeners brake the whole group. Their own dampener setting doesn't change, and they use it again
  when you leave the cockpit. In gravity they still hold up their own weight while your dampeners are on.
- **Turning while docked:** docked ships turn around their common centre. The normal game mistakes that swing for
  movement and brakes it, so the ships drift. Here dampeners brake only the movement of the common centre.
- **Speedometer:** with something joined to the ship, it shows the speed of that common centre. The game shows the swing
  of the ship's origin instead, so it reads several m/s while a docked ship turns on the spot.
- **Pistons and rotors:** each push moves all grids together, so the joints don't have to drag them.
- **Loading a world:** hinges, and rotors with limits, stay at their angle. In the normal game their motor can start
  out aiming for 0 degrees, and swing them there at full force.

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

## Control Panel list

The game lists every grid of a ship side by side. With the plugin, subgrids are listed under their ship's main grid:

- **Subgrids are marked:** amber name and a small hinge icon, so they don't look like groups. Expand, rename and
  search them as before.
- **One level only:** a subgrid at the end of a chain is also listed right under the main grid.
- **Docked ships stay separate,** each with its own subgrids.
- **Groups aren't affected.** Each subgrid can still have groups and subgroups of its own.
- **The main grid** is the one that isn't mounted on another grid. If that isn't clear, it's the heaviest.
- If a search finds nothing in the main grid, the game hides it, and matching subgrids move to the top level.
- Works with or without the Control Panel Fixes plugin. Its batch rename still numbers blocks grid by grid in
  A-Z order, not in the order shown.
- Made for single player. When you join someone else's game, the list stays as the game makes it.

## Controlling a single rotor, hinge or piston

When you put one block on a seat's toolbar with the "control" action, the game makes the slot control every block of
that type on the ship. With the plugin, a rotor, hinge or piston gets a slot of its own:

- **Drag the block onto a slot and pick "control".** The slot moves only that block. Groups work as before.
- **Slots you already have don't change.** To make one single, drag the block onto it again.
- **To move all of them at once,** use a group.
- Drills, welders, grinders and weapons still go by type, so one slot runs all of them.
- The slot is an ordinary one in your save, so it should keep working without the plugin.

## Known limits

- Flying and projections are single player only: they switch themselves off when the game runs with multiplayer enabled.
- A ship connected to a station or locked to terrain is left to the game.
- Docked means joined by a connector or a magnet. Passenger seats don't count as flying. If several
  docked ships have a player at the controls, all of those keep dampening.
- If the ship you fly has no working thrusters, the docked ships keep braking, because nothing else could.
  The same goes for gyros. Any working thruster is enough to take over, so a tug that can't brake in some
  direction lets the group drift that way.
- A seat controls its own ship, not docked ships. With several pilots on one ship, only one of them controls the
  thrusters.
- Balance comes before strength: matching thrusters at slightly different angles share the work, even if using mostly
  the better-angled one would push a little harder. This can cost up to a quarter of the thrust, usually far less.
- Straight thrust can be weaker than all thrusters firing at once. If there's nothing to cancel the sideways part
  (a single thruster on a turned pod), the ship still moves, but not straight.
- "Forward" is where the seat faces, so from a seat on a turned rotor the ship flies the way you look.
- Thrusters push the ship as a whole wherever they sit, so an off-centre one doesn't turn it.
- If a ship's grids already have different dampener settings, the ship follows the grid of the seat you're in
  until you press the dampener key once. That sets them all.
- Ships docked together are separate ships, and each holds up its own weight. What one can't hold (no thrusters, or
  too weak) or doesn't (dampeners off) is held up by the others, as far as they have thrust to spare.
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
