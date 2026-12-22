namespace Desktop.Services.Display;

/// <summary>A candidate display backend that has not been opened yet.</summary>
public interface IDisplayBackendProvider
{
    /// <summary>Short identifier for logs.</summary>
    string Name { get; }

    /// <summary>Whether this backend suits the current session. Must not open anything.</summary>
    DisplayPartStatus CheckSession();

    /// <summary>Opens the backend. Parts that fail to open are reported through its statuses.</summary>
    IDisplayBackend Open(LogService log);
}
