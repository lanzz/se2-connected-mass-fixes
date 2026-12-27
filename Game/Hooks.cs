using SE2Core;

namespace SE2ConnectedMassFix.Game;

/// <summary>
/// The plugin's features and every game hook/member each one needs. SE2Core checks that everything
/// exists before patching, and switches the feature off if a game update removes something.
/// Each is one feature on purpose: its parts only make sense together. If one switches off after an error,
/// the others keep working.
/// </summary>
[FeatureDeclarations]
internal static class Hooks
{
    public static Feature Fix = null!;
    public static Feature Restore = null!;
    public static Feature Subgrids = null!;
    public static Feature NewTop = null!;
    public static Feature Marker = null!;
    public static Feature List = null!;
    public static Feature Control = null!;
    public static Feature HingeTarget = null!;

    public static void Declare()
    {
        Fix = Feature.Define("Connected mass fix", MassFix.Declare);
        Restore = Feature.Define("Restore gravity after an error", MassFix.DeclareRestore);
        Subgrids = Feature.Define("Subgrid projections", SubgridHolograms.Declare);
        NewTop = Feature.Define("New piston, rotor and hinge tops", NewTops.Declare);
        Marker = Feature.Define("Aiming marker for gyros on other grids", AimMarker.Declare);
        List = Feature.Define("Subgrids under their main grid in the Control Panel", SubgridList.Declare);
        Control = Feature.Define("Toolbar control of a single rotor, hinge or piston", SingleBlockControl.Declare);
        HingeTarget = Feature.Define("Hinges and rotors keep their angle on loading", HingeTargets.Declare);
        Feature.Define("Speedometer of joined ships", Speedometer.Declare);
    }

    /// <summary>Engine thread, 1 Hz (called by the plugin's pump).</summary>
    public static void Tick()
    {
        Fix.Run(MassFix.Detach);
        Marker.Run(AimMarker.Tick);
        // If an error switched the projections off, put the game's own setting back: subgrids must not
        // get through without the linking.
        if (!Subgrids.On)
            SubgridHolograms.LetSubgridsThrough(false);
    }
}
