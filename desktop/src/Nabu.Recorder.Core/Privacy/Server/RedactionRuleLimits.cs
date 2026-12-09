namespace Nabu.Core.Privacy;

/// <summary>
/// The one member of the server's <c>Nabu.Core.Privacy.RedactionRule</c> that the linked detectors use
/// (<c>SensitiveText.TryCompile</c>). Keep it equal to the server's: Nabu.Recorder.Core.Tests checks the value.
/// </summary>
internal static class RedactionRule
{
    public const int ValueMaxLength = 500;
}
