namespace FoundryConnector.Runtime.Native;

/// <summary>The Foundry server has no download for a runtime: no bundle is published, or the links it gave leave out a layer. A try later may succeed.</summary>
public sealed class RuntimeNotAvailableException(string message) : InvalidOperationException(message);
