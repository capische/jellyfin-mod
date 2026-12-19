// TheIntroDB (IDB1). Two modes:
//   dotnet run -- serve <port>   the stand-in TheIntroDB alone, for a first look: Peep Show S01E01 has times, nothing else does
//   dotnet run                   the suite, against the local environment named by INTRODB_ENV (see Suite.cs)
//   dotnet run -- first-install  the first start on a server that ran the real stock plugin (IDB4, see FirstInstall.cs)
//   dotnet run -- other-provider another skip-time provider is turned off once and said so (IDB5, see OtherProvider.cs)
//   dotnet run -- arrival        a new file is looked up once its length is known (idb.r2, see Arrival.cs)
if (args is ["serve", var portText, ..] && int.TryParse(portText, out var port))
{
    await using var fake = await FakeIntroDb.StartAsync(port);
    Scripts.FirstLook(fake);
    Console.WriteLine($"Stand-in TheIntroDB at http://127.0.0.1:{fake.Port}/v4/media (Peep Show S01E01 has an intro at 10-40 s and credits)");
    var stop = new TaskCompletionSource();
    Console.CancelKeyPress += (_, e) => { e.Cancel = true; stop.TrySetResult(); };
    AppDomain.CurrentDomain.ProcessExit += (_, _) => stop.TrySetResult();
    await stop.Task;
    return 0;
}

if (args is ["first-install", ..]) return await Suite.FirstInstallAsync();
if (args is ["other-provider", ..]) return await Suite.OtherProviderAsync();
if (args is ["arrival", ..]) return await Suite.ArrivalAsync();

return await Suite.RunAsync();

/// <summary>The scripted answers the suite and the first look share.</summary>
internal static class Scripts
{
    /// <summary>Peep Show, TVDB 71656.</summary>
    public const string PeepShow = "tvdb_id=71656";

    public const string Episode1 = PeepShow + " s1e1";
    public const string Episode2 = PeepShow + " s1e2";

    /// <summary>Hack Your Health (2024): TMDB 1266701, no TVDB id.</summary>
    public const string Movie = "tmdb_id=1266701";

    public static void FirstLook(FakeIntroDb fake)
    {
        // Credits start 50 s before the episode's end and run to the end (a null end).
        fake.Answers[Episode1] = FakeAnswer.Times("""
            {"tvdb_id":71656,"type":"tv","season":1,"episode":1,
             "intro":[{"start_ms":10000,"end_ms":40000}],"credits":[{"start_ms":1440000,"end_ms":null}]}
            """);
    }
}
