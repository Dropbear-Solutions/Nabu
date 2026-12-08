using System.Globalization;
using System.Text;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Nabu.Core.Workspaces;
using Nabu.Infrastructure.Data;

namespace Nabu.Infrastructure.Workspaces;

/// <summary>
/// USR-11 (ADR 0034): gives each workspace its slug, its name in library and admin addresses (<c>/w/{slug}</c>). A slug
/// is made from the workspace's name when the workspace is created (workspaces from before get theirs when the server
/// starts, or at their first use), is unique on the server, and never changes afterwards, so addresses keep working
/// when a workspace is renamed. Each slug is written by one statement that only fills an empty slug, and the unique
/// index decides between workspaces that want the same one, so several servers can do this at once.
/// </summary>
public sealed partial class WorkspaceSlugs(NabuDbContext db, ILogger<WorkspaceSlugs> logger)
{
    /// <summary>The slug of a name with nothing usable in it: no letters or digits from the Latin alphabet.</summary>
    public const string Fallback = "workspace";

    /// <summary>The longest slug made from a name, leaving room for a suffix within <see cref="Workspace.SlugMaxLength"/>.</summary>
    public const int StemMaxLength = 48;

    /// <summary>
    /// Words kept free for addresses Nabu may add next to workspaces under <c>/w/</c> (such as <c>/w/new</c>): a name
    /// that gives one of them gets a suffix, as when the slug is taken. Also <c>bin</c>, which IIS refuses to serve in
    /// any address (DEP-02: a hidden segment of its request filtering).
    /// </summary>
    public static IReadOnlySet<string> Reserved { get; } = new HashSet<string>(StringComparer.Ordinal) { "new", "create", "join", "switch", "bin" };

    /// <summary>
    /// The slug a name gives before any suffix: lower-case ASCII letters and digits, with a hyphen for every run of
    /// anything else. Accents are dropped (é is e, ß is ss), apostrophes are left out, letters of other scripts
    /// are dropped, and a name with nothing left gives <see cref="Fallback"/>.
    /// </summary>
    public static string FromName(string? name)
    {
        var slug = new StringBuilder();
        var pendingHyphen = false;
        foreach (var c in (name ?? string.Empty).Normalize(NormalizationForm.FormKD))
        {
            if (CharUnicodeInfo.GetUnicodeCategory(c) == UnicodeCategory.NonSpacingMark || c is '\'' or '’' or 'ʼ')
            {
                continue;
            }

            var ascii = c switch
            {
                'ß' => "ss",
                'æ' or 'Æ' => "ae",
                'œ' or 'Œ' => "oe",
                'ø' or 'Ø' => "o",
                'ł' or 'Ł' => "l",
                'đ' or 'Đ' or 'ð' or 'Ð' => "d",
                'þ' or 'Þ' => "th",
                'ı' => "i",
                _ when char.IsAsciiLetterOrDigit(c) => char.ToLowerInvariant(c).ToString(),
                _ => null,
            };
            if (ascii is null)
            {
                pendingHyphen = slug.Length > 0;
                continue;
            }

            if (pendingHyphen)
            {
                slug.Append('-');
                pendingHyphen = false;
            }

            slug.Append(ascii);
        }

        var stem = slug.ToString();
        if (stem.Length > StemMaxLength)
        {
            // Cut between words where that keeps most of the name.
            var cut = stem[..StemMaxLength];
            var lastHyphen = cut.LastIndexOf('-');
            stem = stem[StemMaxLength] != '-' && lastHyphen >= StemMaxLength / 2 ? cut[..lastHyphen] : cut.TrimEnd('-');
        }

        return stem.Length == 0 ? Fallback : stem;
    }

    /// <summary>The slugs to try for a stem, in order: the stem itself (unless it is reserved), then stem-2, stem-3, ….</summary>
    public static IEnumerable<string> Candidates(string stem)
    {
        ArgumentException.ThrowIfNullOrEmpty(stem);
        if (!Reserved.Contains(stem))
        {
            yield return stem;
        }

        for (var n = 2; n < int.MaxValue; n++)
        {
            var suffix = "-" + n.ToString(CultureInfo.InvariantCulture);
            var room = Workspace.SlugMaxLength - suffix.Length;
            yield return (stem.Length > room ? stem[..room].TrimEnd('-') : stem) + suffix;
        }
    }

    /// <summary>Gives the workspace a slug from its name if it has none yet, and returns its slug.</summary>
    public async Task<string> AssignAsync(Guid workspaceId, CancellationToken cancellationToken)
    {
        var workspace = await db.Workspaces.AsNoTracking().Where(w => w.Id == workspaceId).Select(w => new { w.Name, w.Slug }).SingleOrDefaultAsync(cancellationToken)
            ?? throw new InvalidOperationException($"Workspace {workspaceId} does not exist.");
        if (!string.IsNullOrEmpty(workspace.Slug))
        {
            return workspace.Slug;
        }

        var stem = FromName(workspace.Name);
        var taken = await TakenAsync(stem, cancellationToken);
        foreach (var candidate in Candidates(stem).Where(c => !taken.Contains(c)))
        {
            try
            {
                var updated = await db.Workspaces.Where(w => w.Id == workspaceId && w.Slug == null)
                    .ExecuteUpdateAsync(s => s.SetProperty(w => w.Slug, candidate), cancellationToken);
                if (updated == 1)
                {
                    LogAssigned(workspaceId, candidate);
                    return candidate;
                }

                // Another server gave it a slug in the meantime.
                return await db.Workspaces.AsNoTracking().Where(w => w.Id == workspaceId).Select(w => w.Slug!).SingleAsync(cancellationToken);
            }
            catch (SqlException ex) when (ex.Number is 2601 or 2627)
            {
                // Another workspace took this slug in the meantime: try the next one.
            }
            catch (DbUpdateException ex) when (ex.InnerException is SqlException { Number: 2601 or 2627 })
            {
                // As above, should the provider wrap the error.
            }
        }

        throw new InvalidOperationException($"No free slug was found for workspace {workspaceId}.");
    }

    /// <summary>
    /// Gives every workspace without a slug one, oldest first (so the oldest of several with the same name gets the
    /// slug without a suffix). Runs when the server starts; returns how many it gave.
    /// </summary>
    public async Task<int> AssignMissingAsync(CancellationToken cancellationToken)
    {
        var missing = await db.Workspaces.AsNoTracking().Where(w => w.Slug == null).OrderBy(w => w.CreatedUtc).ThenBy(w => w.Id).Select(w => w.Id).ToListAsync(cancellationToken);
        foreach (var id in missing)
        {
            await AssignAsync(id, cancellationToken);
        }

        if (missing.Count > 0)
        {
            LogBackfilled(missing.Count);
        }

        return missing.Count;
    }

    /// <summary>The slugs in use that start with <paramref name="stem"/>: the stem itself and the stem with suffixes.</summary>
    private async Task<HashSet<string>> TakenAsync(string stem, CancellationToken cancellationToken)
    {
        var slugs = await db.Workspaces.AsNoTracking().Where(w => w.Slug != null && w.Slug.StartsWith(stem)).Select(w => w.Slug!).ToListAsync(cancellationToken);
        return new HashSet<string>(slugs, StringComparer.OrdinalIgnoreCase);
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Workspace {WorkspaceId} has the address /w/{Slug}")]
    private partial void LogAssigned(Guid workspaceId, string slug);

    [LoggerMessage(Level = LogLevel.Information, Message = "Gave {Count} workspace(s) from an earlier version an address under /w/ (USR-11)")]
    private partial void LogBackfilled(int count);
}
