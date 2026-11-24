using System;

namespace Core.Goals;

// A target clear can be delayed or the addon state can lag behind the client.
// Keep the session recoverable instead of terminating the GOAP worker.
public sealed class TargetClearFailedException(string message) : InvalidOperationException(message);
