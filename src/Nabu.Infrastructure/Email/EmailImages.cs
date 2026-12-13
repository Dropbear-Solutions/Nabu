namespace Nabu.Infrastructure.Email;

/// <summary>A logo sent inline with an email, which its HTML shows with <see cref="Source"/> (<c>cid:</c>).</summary>
internal sealed record EmailImage(string ContentId, string FileName, byte[] Content, int Width, int Height)
{
    public const string MediaType = "image";

    public const string MediaSubtype = "png";

    public const string ContentType = MediaType + "/" + MediaSubtype;

    public string Source => "cid:" + ContentId;
}

/// <summary>
/// The logos in every email's header and footer (<see cref="EmailLayout"/>). The senders attach the ones an email's
/// HTML refers to as inline parts, so they show without the recipient's mail app fetching anything from this server
/// (which it may not reach, and which many mail apps block until asked). The queued email carries only the HTML. Each
/// PNG is twice the size it is shown at, for sharp high-density screens.
/// </summary>
internal static class EmailImages
{
    public static EmailImage NabuLogo { get; } = Load("nabu-logo@nabu", "nabu-logo.png", 117, 40);

    public static EmailImage DropbearSolutionsLogo { get; } = Load("dropbear-solutions-logo@nabu", "dropbear-solutions-logo.png", 180, 71);

    public static IReadOnlyList<EmailImage> All { get; } = [NabuLogo, DropbearSolutionsLogo];

    /// <summary>The images <paramref name="html"/> shows, which go with it as inline parts.</summary>
    public static IReadOnlyList<EmailImage> In(string html) =>
        [.. All.Where(image => html.Contains(image.Source, StringComparison.Ordinal))];

    private static EmailImage Load(string contentId, string fileName, int width, int height)
    {
        using var stream = typeof(EmailImages).Assembly.GetManifestResourceStream("Nabu.Email." + fileName)
            ?? throw new InvalidOperationException($"The email image {fileName} is not embedded in Nabu.Infrastructure.");
        using var copy = new MemoryStream();
        stream.CopyTo(copy);
        return new EmailImage(contentId, fileName, copy.ToArray(), width, height);
    }
}
