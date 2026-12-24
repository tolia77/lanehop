using System;

namespace Desktop.Services.Display;

/// <summary>Knows whether the monitor sleeps.</summary>
public interface IDisplayPower : IDisposable
{
    /// <summary>False when the state is not known. Can be read for every picture.</summary>
    bool IsAsleep { get; }
}
