using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json.Nodes;

namespace Nabu.IntegrationTests.Infrastructure;

/// <summary>An entry of a list at <see cref="FakeCloudflare"/>.</summary>
public sealed record FakeListItem(string Value, string? Description);

/// <summary>A Zero Trust list at <see cref="FakeCloudflare"/>.</summary>
public sealed class FakeList(string id, string name, string type)
{
    public string Id { get; } = id;

    public string Name { get; } = name;

    public string Type { get; } = type;

    public List<FakeListItem> Items { get; } = [];
}

/// <summary>
/// SEC-20: stands in for Cloudflare's API, for the Zero Trust lists only, as its reference describes them: lists are
/// found and made, entries are read by pages, and a PATCH appends objects and removes values. Like the real one it wants
/// the token and the account, and takes no duplicates and no more than 1,000 entries.
/// </summary>
public sealed class FakeCloudflare : HttpMessageHandler
{
    public const string AccountId = "0123456789abcdef0123456789abcdef";
    public const string Token = "cloudflare-token-sentinel";
    public const int MaxEntries = 1000;

    private readonly Lock _lock = new();

    public List<FakeList> Lists { get; } = [];

    /// <summary>Set to have every request refused with this status.</summary>
    public HttpStatusCode? Refuses { get; set; }

    /// <summary>Whether the lists take IPv6 networks, which the API's reference leaves open.</summary>
    public bool TakesIPv6 { get; set; } = true;

    /// <summary>Whether the token may only read.</summary>
    public bool ReadOnly { get; set; }

    /// <summary>The most entries in one page, however many are asked for.</summary>
    public int PageLimit { get; set; } = 1000;

    /// <summary>Whether entries come as an array of arrays, as the API's reference once had it.</summary>
    public bool NestsItems { get; set; }

    /// <summary>The requests so far, as <c>PATCH accounts/…/gateway/lists/…</c>.</summary>
    public ConcurrentQueue<string> Requests { get; } = new();

    /// <summary>The values on the list of that name.</summary>
    public IReadOnlyList<string> On(string name)
    {
        lock (_lock)
        {
            return [.. Lists.Single(l => l.Name == name).Items.Select(i => i.Value)];
        }
    }

    public FakeList Add(string name, string type = "IP", params FakeListItem[] items)
    {
        var list = new FakeList(Guid.NewGuid().ToString(), name, type);
        list.Items.AddRange(items);
        Lists.Add(list);
        return list;
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var path = request.RequestUri!.AbsolutePath["/client/v4/".Length..];
        Requests.Enqueue($"{request.Method} {path}");
        var body = request.Content is null ? null : JsonNode.Parse(await request.Content.ReadAsStringAsync(cancellationToken));
        var query = Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(request.RequestUri.Query);
        lock (_lock)
        {
            if (Refuses is { } status)
            {
                return Refuse(status, 10000, "Authentication error");
            }

            if (request.Headers.Authorization?.ToString() != "Bearer " + Token)
            {
                return Refuse(HttpStatusCode.Forbidden, 10000, "Authentication error");
            }

            if (ReadOnly && request.Method != HttpMethod.Get)
            {
                return Refuse(HttpStatusCode.Forbidden, 10000, "Authentication error");
            }

            var segments = path.Split('/');
            if (segments.Length < 4 || segments[0] != "accounts" || segments[1] != AccountId || segments[2] != "gateway" || segments[3] != "lists")
            {
                return Refuse(HttpStatusCode.NotFound, 7003, "Could not route to " + path);
            }

            if (segments.Length == 4)
            {
                return request.Method == HttpMethod.Post
                    ? Answer(Describe(Add((string)body!["name"]!, (string)body["type"]!)))
                    : Answer(new JsonArray([.. Lists.Where(l => !query.TryGetValue("search", out var text) || l.Name.Contains(text.ToString(), StringComparison.OrdinalIgnoreCase)).Select(Describe)]), Lists.Count);
            }

            var list = Lists.SingleOrDefault(l => l.Id == segments[4]);
            if (list is null)
            {
                return Refuse(HttpStatusCode.NotFound, 2021, "List not found");
            }

            return request.Method == HttpMethod.Patch ? Change(list, body!) : Items(list, int.Parse(query["page"].ToString(), null), int.Parse(query["per_page"].ToString(), null));
        }
    }

    private HttpResponseMessage Change(FakeList list, JsonNode body)
    {
        // Nothing is changed for a request with an entry in it that is refused.
        if (!TakesIPv6 && body["append"]?.AsArray().Any(i => ((string)i!["value"]!).Contains(':', StringComparison.Ordinal)) == true)
        {
            return Refuse(HttpStatusCode.BadRequest, 2026, "Not an IP address");
        }

        foreach (var value in body["remove"]?.AsArray().Select(v => (string)v!) ?? [])
        {
            if (list.Items.RemoveAll(i => i.Value == value) == 0)
            {
                return Refuse(HttpStatusCode.BadRequest, 2024, "Not on the list: " + value);
            }
        }

        foreach (var item in body["append"]?.AsArray() ?? [])
        {
            var value = (string)item!["value"]!;
            if (list.Items.Any(i => i.Value == value) || list.Items.Count >= MaxEntries)
            {
                return Refuse(HttpStatusCode.BadRequest, 2025, "Duplicate or too many entries: " + value);
            }

            list.Items.Add(new FakeListItem(value, (string?)item["description"]));
        }

        return Answer(Describe(list));
    }

    private HttpResponseMessage Items(FakeList list, int page, int perPage)
    {
        var size = Math.Min(perPage, PageLimit);
        var items = new JsonArray([.. list.Items.Skip((page - 1) * size).Take(size).Select(i => new JsonObject { ["value"] = i.Value, ["description"] = i.Description, ["created_at"] = "2026-12-22T09:00:00Z" })]);
        return Answer(NestsItems ? new JsonArray(items) : items, list.Items.Count);
    }

    private static JsonObject Describe(FakeList list) => new() { ["id"] = list.Id, ["name"] = list.Name, ["type"] = list.Type, ["count"] = list.Items.Count };

    private static HttpResponseMessage Answer(JsonNode result, int? total = null)
    {
        var envelope = new JsonObject { ["success"] = true, ["errors"] = new JsonArray(), ["messages"] = new JsonArray(), ["result"] = result };
        if (total is { } count)
        {
            envelope["result_info"] = new JsonObject { ["total_count"] = count };
        }

        return Send(HttpStatusCode.OK, envelope);
    }

    private static HttpResponseMessage Refuse(HttpStatusCode status, int code, string message) => Send(
        status,
        new JsonObject { ["success"] = false, ["errors"] = new JsonArray(new JsonObject { ["code"] = code, ["message"] = message }), ["messages"] = new JsonArray(), ["result"] = null });

    private static HttpResponseMessage Send(HttpStatusCode status, JsonObject envelope) =>
        new(status) { Content = new StringContent(envelope.ToJsonString(), Encoding.UTF8, "application/json") };
}
