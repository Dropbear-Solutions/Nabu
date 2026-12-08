namespace Nabu.Core.Accounts;

/// <summary>BRD-06 (ADR 0030): how the app and viewer look for a person.</summary>
public enum ColourMode
{
    /// <summary>Follow the device's light or dark setting, and change with it.</summary>
    System = 0,

    Light = 1,

    Dark = 2,
}
