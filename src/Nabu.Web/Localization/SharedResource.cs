namespace Nabu.Web;

/// <summary>
/// L10N-01 (ADR 0029): the resource for every piece of text the server shows: pages, page models, endpoints, emails
/// and the messages services return. The key is the English text itself, so a missing translation falls back to
/// English; <c>Resources/SharedResource.resx</c> lists every key and a test keeps it complete.
/// </summary>
public sealed class SharedResource
{
    private SharedResource()
    {
    }
}

/// <summary>
/// L10N-01 (ADR 0029): the resource for text that JavaScript shows (<c>nabu.t('…')</c>), served to the browser as one
/// cached script per language by <c>/i18n/{culture}.js</c>. Kept apart from <see cref="SharedResource"/> so pages
/// download only what scripts use.
/// </summary>
public sealed class ClientResource
{
    private ClientResource()
    {
    }
}
