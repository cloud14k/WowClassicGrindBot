using System;

namespace Core.Goals;

// A route failure is recoverable after the player moves or the route changes.
// Keep the GOAP worker alive so an explicit resume can query again.
public sealed class NavigationBlockedException(string message) : InvalidOperationException(message);
