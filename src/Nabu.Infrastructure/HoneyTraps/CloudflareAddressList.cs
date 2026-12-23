using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text.Json;
using Microsoft.Extensions.Options;
using Nabu.Core.HoneyTraps;
using Nabu.Infrastructure.Configuration;

namespace Nabu.Infrastructure.HoneyTraps;

/// <summary>
/// SEC-20: Cloudflare could not be reached or refused a request. The message is for the operator (the job's error, the
/// alert, the honey traps page): it says what to check and never holds the API token.
/// </summary>
public sealed class CloudflareException(string message, Exception? innerException = null) : Exception(message, innerException)
{
    /// <summary>The status Cloudflare answered with; null when it did not answer, or not so that it could be read.</summary>
    public HttpStatusCode? Status { get; init; }
}

/// <summary>SEC-20: an address that belongs on Cloudflare's list.</summary>
public sealed record AddressToList(VisitorNetwork Network, DateTime? ExpiresUtc);

/// <summary>SEC-20: what bringing the list up to date came to.</summary>
/// <param name="Listed">The networks asked for that are on the list now.</param>
/// <param name="Refusal">Why Cloudflare did not take some of the others; null when nothing was refused.</param>
public sealed record CloudflareSync(IReadOnlySet<VisitorNetwork> Listed, CloudflareException? Refusal);

/// <summary>SEC-20: the Zero Trust list, as the operator's test finds it.</summary>
/// <param name="Name">Its name.</param>
/// <param name="Entries">The entries on it, whoever made them.</param>
/// <param name="EntriesOfThisServer">Those that this server made.</param>
/// <param name="RefusesIPv6">What Cloudflare answers to an IPv6 network, if it does not take one.</param>
public sealed record CloudflareListSummary(string Name, int Entries, int EntriesOfThisServer, string? RefusesIPv6);

/// <summary>
/// SEC-20 (ADR 0091): the blocked IP addresses as an IP list in Cloudflare Zero Trust, which an Access policy on Nabu's
/// address refuses before they reach this server (docs/honey-traps.md). The list is compared with what should be on
/// it, and only the difference is sent, so a try that failed, a block that ran out and one that was lifted are all put
/// right the same way. Nabu's own entries start with "Nabu at" and this server's address; entries anyone else made, or
/// another Nabu server, are never removed.
/// </summary>
public sealed class CloudflareAddressList(IHttpClientFactory clients, IOptions<HoneyTrapOptions> options, IPublicUrls urls)
{
    /// <summary>The named HTTP client; its requests are not logged.</summary>
    public const string ClientName = "Nabu.Cloudflare";

    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(15);

    private const string ListType = "IP";

    /// <summary>The most entries Cloudflare gives in one answer.</summary>
    private const int PageSize = 1000;

    /// <summary>Addresses for documentation (RFC 5737, RFC 3849), which nobody has: the operator's test lists them for a moment.</summary>
    private static readonly VisitorNetwork TestAddress = VisitorNetwork.Of(IPAddress.Parse("192.0.2.1"));
    private static readonly VisitorNetwork TestIPv6 = VisitorNetwork.Of(IPAddress.Parse("2001:db8::1"));

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };

    private HoneyTrapCloudflareOptions Settings => options.Value.Cloudflare;

    private string Owner => "Nabu at " + urls.BaseUri.Authority + ":";

    /// <summary>
    /// Makes the list hold <paramref name="wanted"/> (the latest first; those that do not fit are left out), and none of
    /// this server's other entries.
    /// </summary>
    public async Task<CloudflareSync> SyncAsync(IReadOnlyList<AddressToList> wanted, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(wanted);
        using var client = Client();
        var list = ListPath(await FindOrCreateAsync(client, cancellationToken));
        var items = await ItemsAsync(client, list, cancellationToken);
        var own = items.Where(IsOwn).ToList();
        var others = items.Where(i => !IsOwn(i)).Select(NetworkOf).OfType<VisitorNetwork>().ToHashSet();

        // An address somebody listed by hand stays theirs: Cloudflare takes no duplicates, and it is blocked already.
        var room = Math.Max(0, Settings.MaxEntries - (items.Count - own.Count));
        var mine = wanted.Where(w => !others.Contains(w.Network)).Take(room).ToList();
        var keep = mine.Select(w => w.Network).ToHashSet();
        var present = own.Select(NetworkOf).OfType<VisitorNetwork>().ToHashSet();

        // Removed first, to make room.
        var remove = own.Where(i => NetworkOf(i) is not { } network || !keep.Contains(network)).Select(i => i.Value).ToArray();
        if (remove.Length > 0)
        {
            await SendAsync(client, HttpMethod.Patch, list, new { remove }, cancellationToken);
        }

        // One entry that Cloudflare does not take has it refuse the whole request, and its documentation shows networks on
        // such a list for IPv4 only. So IPv6 goes by itself, and never keeps the others off the list.
        CloudflareException? refusal = null;
        foreach (var family in mine.Where(w => !present.Contains(w.Network)).ToLookup(w => IsIPv6(w.Network)).OrderBy(f => f.Key))
        {
            try
            {
                await AppendAsync(client, list, family.Select(w => (w.Network, Describe(w))), cancellationToken);
            }
            catch (CloudflareException ex)
            {
                refusal = ex;
                keep.ExceptWith(family.Select(w => w.Network));
            }
        }

        return new CloudflareSync(wanted.Select(w => w.Network).Where(n => keep.Contains(n) || others.Contains(n)).ToHashSet(), refusal);
    }

    /// <summary>
    /// Whether the settings work, without blocking anybody: finds the list, or makes it, and lists addresses that nobody has
    /// for a moment, so that a token that may only read, say, does not go unnoticed until the first attack.
    /// </summary>
    public async Task<CloudflareListSummary> TestAsync(CancellationToken cancellationToken)
    {
        using var client = Client();
        var list = ListPath(await FindOrCreateAsync(client, cancellationToken));
        var items = await ItemsAsync(client, list, cancellationToken);
        string? refusesIPv6 = null;
        if (items.Count < Settings.MaxEntries)
        {
            await TryAsync(client, list, items, TestAddress, cancellationToken);
            try
            {
                await TryAsync(client, list, items, TestIPv6, cancellationToken);
            }
            catch (CloudflareException ex) when (ex.Status == HttpStatusCode.BadRequest)
            {
                refusesIPv6 = ex.Message;
            }
        }

        return new CloudflareListSummary(Settings.ListName.Trim(), items.Count, items.Count(IsOwn), refusesIPv6);
    }

    /// <summary>Puts <paramref name="network"/> on the list and takes it off again, unless it is on it (after a test that was cut short, say).</summary>
    private async Task TryAsync(HttpClient client, string list, List<ItemDto> items, VisitorNetwork network, CancellationToken cancellationToken)
    {
        if (items.TrueForAll(i => NetworkOf(i) != network))
        {
            await AppendAsync(client, list, [(network, Owner + " test")], cancellationToken);
            await SendAsync(client, HttpMethod.Patch, list, new { remove = new[] { network.ToString() } }, cancellationToken);
        }
    }

    private static async Task AppendAsync(HttpClient client, string list, IEnumerable<(VisitorNetwork Network, string Description)> entries, CancellationToken cancellationToken) =>
        await SendAsync(client, HttpMethod.Patch, list, new { append = entries.Select(e => new { value = e.Network.ToString(), description = e.Description }).ToArray() }, cancellationToken);

    private static bool IsIPv6(VisitorNetwork network) => network.Address.AddressFamily == AddressFamily.InterNetworkV6;

    private HttpClient Client()
    {
        var client = clients.CreateClient(ClientName);
        client.BaseAddress = new Uri(Settings.ApiBaseUrl);
        client.Timeout = Timeout;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", Settings.ApiToken.Trim());
        client.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("Nabu-Honey-Traps", "1.0"));
        return client;
    }

    private string ListsPath => $"accounts/{Settings.AccountId.Trim()}/gateway/lists";

    private string ListPath(string listId) => ListsPath + "/" + Uri.EscapeDataString(listId);

    private async Task<string> FindOrCreateAsync(HttpClient client, CancellationToken cancellationToken)
    {
        var name = Settings.ListName.Trim();

        // Searched for by name, then among all of them, so that a second list is never made beside the first.
        foreach (var query in new[] { "?search=" + Uri.EscapeDataString(name), string.Empty })
        {
            var answer = await SendAsync(client, HttpMethod.Get, ListsPath + query, null, cancellationToken);
            var found = Read<List<ListDto>>(answer.Result)?.FirstOrDefault(l => string.Equals(l.Name?.Trim(), name, StringComparison.OrdinalIgnoreCase));
            if (found is null)
            {
                continue;
            }

            return string.Equals(found.Type, ListType, StringComparison.OrdinalIgnoreCase) && found.Id is { Length: > 0 } id
                ? id
                : throw new CloudflareException($"The Zero Trust list \"{name}\" is of the type {found.Type}, not {ListType}. Name another one in HoneyTraps:Cloudflare:ListName.");
        }

        var made = await SendAsync(
            client,
            HttpMethod.Post,
            ListsPath,
            new { name, type = ListType, description = "IP addresses blocked by Nabu's honey traps. Refuse them in an Access policy on Nabu's address." },
            cancellationToken);
        return Read<ListDto>(made.Result)?.Id is { Length: > 0 } newId ? newId : throw Unreadable();
    }

    private static async Task<List<ItemDto>> ItemsAsync(HttpClient client, string list, CancellationToken cancellationToken)
    {
        var items = new List<ItemDto>();
        for (var page = 1; ; page++)
        {
            var answer = await SendAsync(client, HttpMethod.Get, string.Create(CultureInfo.InvariantCulture, $"{list}/items?per_page={PageSize}&page={page}"), null, cancellationToken);
            var before = items.Count;
            AddItems(answer.Result, items);
            if (items.Count == before || items.Count >= (answer.ResultInfo?.TotalCount ?? 0))
            {
                return items;
            }
        }
    }

    /// <summary>The entries in an answer: an array of them, or (as Cloudflare documented it before) an array of such arrays.</summary>
    private static void AddItems(JsonElement result, List<ItemDto> items)
    {
        if (result.ValueKind != JsonValueKind.Array)
        {
            return;
        }

        foreach (var element in result.EnumerateArray())
        {
            if (element.ValueKind == JsonValueKind.Array)
            {
                AddItems(element, items);
            }
            else if (Read<ItemDto>(element) is { Value.Length: > 0 } item)
            {
                items.Add(item);
            }
        }
    }

    private static async Task<Envelope> SendAsync(HttpClient client, HttpMethod method, string path, object? body, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(method, new Uri(path, UriKind.Relative));
        if (body is not null)
        {
            request.Content = JsonContent.Create(body, options: Json);
        }

        try
        {
            using var response = await client.SendAsync(request, cancellationToken);
            Envelope? envelope = null;
            try
            {
                envelope = await response.Content.ReadFromJsonAsync<Envelope>(Json, cancellationToken);
            }
            catch (JsonException) when (!response.IsSuccessStatusCode)
            {
                // An error page rather than an answer of the API: its status says enough.
            }

            return response.IsSuccessStatusCode && envelope is { Success: true } ? envelope : throw Refused(response.StatusCode, envelope);
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            throw new CloudflareException("Cloudflare did not answer in time.", ex);
        }
        catch (HttpRequestException ex)
        {
            throw new CloudflareException("Cloudflare could not be reached: " + ex.Message, ex);
        }
        catch (JsonException)
        {
            throw Unreadable();
        }
    }

    private static CloudflareException Refused(HttpStatusCode status, Envelope? envelope)
    {
        var errors = string.Join("; ", (envelope?.Errors ?? []).Take(3).Select(e => string.Create(CultureInfo.InvariantCulture, $"{e.Code}: {e.Message}")));
        errors = errors.Length > 300 ? errors[..300] : errors;
        var hint = status switch
        {
            HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden =>
                " Check that HoneyTraps:Cloudflare:ApiToken is still valid and has the account permission Zero Trust: Edit.",
            HttpStatusCode.NotFound => " Check HoneyTraps:Cloudflare:AccountId.",
            HttpStatusCode.TooManyRequests => " Too many requests; Nabu tries again later.",
            _ => string.Empty,
        };
        return new CloudflareException(string.Create(CultureInfo.InvariantCulture, $"Cloudflare answered HTTP {(int)status}{(errors.Length == 0 ? string.Empty : " (" + errors + ")")}.{hint}")) { Status = status };
    }

    private static CloudflareException Unreadable() => new("Cloudflare's answer could not be read.");

    private static T? Read<T>(JsonElement element)
        where T : class
    {
        try
        {
            return element.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null ? null : element.Deserialize<T>(Json);
        }
        catch (JsonException)
        {
            throw Unreadable();
        }
    }

    private bool IsOwn(ItemDto item) => item.Description?.StartsWith(Owner, StringComparison.OrdinalIgnoreCase) == true;

    private static VisitorNetwork? NetworkOf(ItemDto item) => VisitorNetwork.TryParse(item.Value, out var network) ? network : null;

    private string Describe(AddressToList address) => Owner + (address.ExpiresUtc is { } until
        ? string.Create(CultureInfo.InvariantCulture, $" honey trap, until {until:yyyy-MM-dd HH:mm} UTC")
        : " honey trap");

    private sealed record Envelope(bool Success, JsonElement Result, IReadOnlyList<ErrorDto>? Errors, ResultInfoDto? ResultInfo);

    private sealed record ErrorDto(int Code, string? Message);

    private sealed record ResultInfoDto(int TotalCount);

    private sealed record ListDto(string? Id, string? Name, string? Type);

    private sealed record ItemDto(string Value, string? Description);
}
