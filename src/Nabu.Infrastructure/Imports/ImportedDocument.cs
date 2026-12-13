using Nabu.Core.Imports;

namespace Nabu.Infrastructure.Imports;

/// <summary>EXP-10: what was read from a file: the guide, and the title the file's properties give (for when its text has none).</summary>
internal sealed record ImportedDocument(ImportedGuide Guide, string? PropertiesTitle);

/// <summary>EXP-10: why a file could not be imported.</summary>
public enum ImportFileProblem
{
    /// <summary>Neither a PDF nor a Word document.</summary>
    UnknownFormat,

    /// <summary>A PDF or Word document that cannot be read (damaged, or not what its name says).</summary>
    Unreadable,

    /// <summary>A PDF protected with a password.</summary>
    Encrypted,

    /// <summary>More pages than any guide could fill.</summary>
    TooManyPages,
}

/// <summary>EXP-10: a file that cannot be imported, and why (shown to the person importing it, in their language).</summary>
public sealed class ImportFileException : Exception
{
    public ImportFileException()
    {
    }

    public ImportFileException(string message)
        : base(message)
    {
    }

    public ImportFileException(string message, Exception innerException)
        : base(message, innerException)
    {
    }

    public ImportFileException(ImportFileProblem problem, Exception? innerException = null)
        : base("The file cannot be imported: " + problem + ".", innerException)
    {
        Problem = problem;
    }

    public ImportFileProblem Problem { get; } = ImportFileProblem.Unreadable;
}
