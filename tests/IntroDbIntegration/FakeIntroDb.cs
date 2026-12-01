using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

/// <summary>One scripted answer: a status, a JSON body, headers, and how long to wait before answering.</summary>
internal sealed record FakeAnswer(int Status, string Body, IReadOnlyDictionary<string, string>? Headers = null, int DelayMs = 0)
{
    public static FakeAnswer NoSubmissions { get; } = new(404, """{"error":"no submissions for this media","code":"no_submissions"}""");
    public static FakeAnswer ServerError { get; } = new(500, """{"error":"Failed to retrieve submissions"}""");

    public static FakeAnswer Times(string json) => new(200, json);
}

/// <summary>One lookup as the fake saw it: its query, its User-Agent and a short fingerprint of its key (never the key).</summary>
internal sealed record FakeCall(string Target, IReadOnlyDictionary<string, string> Query, string UserAgent, string? KeyPrint);

/// <summary>
/// A real HTTP stand-in for TheIntroDB's <c>GET /v4/media</c> (written from its OpenAPI spec): answers are scripted per media
/// target (<c>tvdb_id=71656 s1e1</c>, <c>tmdb_id=1266701</c>), an <see cref="Override"/> answers everything, and any other
/// target gets 404 <c>no_submissions</c>. It listens on every interface so a Jellyfin in Docker reaches it through
/// <c>host.docker.internal</c>.
/// </summary>
internal sealed class FakeIntroDb : IAsyncDisposable
{
    private readonly WebApplication _app;

    private FakeIntroDb(WebApplication app, int port)
    {
        _app = app;
        Port = port;
    }

    public int Port { get; }

    public ConcurrentDictionary<string, FakeAnswer> Answers { get; } = new();

    public FakeAnswer? Override { get; set; }

    /// <summary>The key a request must carry when it carries one; any other key is answered 401.</summary>
    public string? AcceptedKey { get; set; }

    public ConcurrentQueue<FakeCall> Calls { get; } = new();

    public static string Print(string key) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)))[..8];

    /// <summary>The target key of a lookup: its id and, for an episode, its season and number.</summary>
    public static string TargetOf(IReadOnlyDictionary<string, string> query)
    {
        var id = new[] { "tvdb_id", "tmdb_id", "imdb_id" }.Select(name => query.TryGetValue(name, out var value) ? $"{name}={value}" : null)
            .FirstOrDefault(value => value is not null) ?? "none";
        return query.TryGetValue("season", out var season) && query.TryGetValue("episode", out var episode) ? $"{id} s{season}e{episode}" : id;
    }

    public static async Task<FakeIntroDb> StartAsync(int port = 0)
    {
        var builder = WebApplication.CreateEmptyBuilder(new WebApplicationOptions());
        builder.WebHost.UseKestrel().UseUrls($"http://0.0.0.0:{port}");
        builder.Services.AddRouting();
        builder.Logging.ClearProviders();
        var app = builder.Build();
        FakeIntroDb? self = null;
        app.MapGet("/v4/media", async (HttpContext context) =>
        {
            var fake = self!;
            var query = context.Request.Query.ToDictionary(pair => pair.Key, pair => pair.Value.ToString());
            var auth = context.Request.Headers.Authorization.ToString();
            var key = auth.StartsWith("Bearer ", StringComparison.Ordinal) ? auth[7..] : null;
            var target = TargetOf(query);
            fake.Calls.Enqueue(new FakeCall(target, query, context.Request.Headers.UserAgent.ToString(), key is null ? null : Print(key)));
            var answer = key is not null && fake.AcceptedKey is not null && key != fake.AcceptedKey
                ? new FakeAnswer(401, """{"error":"invalid api key"}""")
                : fake.Override ?? (fake.Answers.TryGetValue(target, out var scripted) ? scripted : FakeAnswer.NoSubmissions);
            if (answer.DelayMs > 0) await Task.Delay(answer.DelayMs, context.RequestAborted);
            context.Response.StatusCode = answer.Status;
            context.Response.ContentType = "application/json";
            foreach (var (name, value) in answer.Headers ?? new Dictionary<string, string>()) context.Response.Headers[name] = value;
            await context.Response.WriteAsync(answer.Body);
        });
        await app.StartAsync();
        var address = new Uri(app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First()
            .Replace("0.0.0.0", "127.0.0.1", StringComparison.Ordinal));
        self = new FakeIntroDb(app, address.Port);
        return self;
    }

    public int CallsFor(string target) => Calls.Count(call => call.Target == target);

    public async ValueTask DisposeAsync()
    {
        await _app.StopAsync();
        await _app.DisposeAsync();
    }
}
