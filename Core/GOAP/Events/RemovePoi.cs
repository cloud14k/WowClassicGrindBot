using System.Numerics;

namespace Core.GOAP;

/// <summary>Removes the POI belonging to a completed transaction, even after the player moved.</summary>
public sealed class RemovePoi(string name, Vector3 mapLocation) : GoapEventArgs
{
    public string Name { get; } = name;
    public Vector3 MapLocation { get; } = mapLocation;
}
