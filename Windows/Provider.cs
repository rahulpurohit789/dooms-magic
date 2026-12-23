namespace DoomsMagic;

// The Windows half of the client: saved keys come from Credential Manager.
sealed partial class Provider
{
    static Provider() { ReadKey = Vault.Read; }
}

#if DEBUG
static partial class ProviderChecks
{
    /// A tiny HTTP server on the loopback interface, so the real network stack is exercised without leaving the machine.
    sealed class Loopback : IDisposable
    {
        readonly System.Net.Sockets.TcpListener listener = new(System.Net.IPAddress.Loopback,0);
        readonly Func<string,Dictionary<string,string>,(int Status,string Body,string? Location,int DelayMs)> answer;
        int hits;
        public int Hits => Volatile.Read(ref hits);
        public readonly List<string> Targets = new();
        /// Each request's body, in order, recorded before it is answered.
        public readonly List<string> Bodies = new();
        public string Origin => "http://127.0.0.1:"+((System.Net.IPEndPoint)listener.LocalEndpoint).Port;

        public Loopback(Func<string,Dictionary<string,string>,(int Status,string Body,string? Location,int DelayMs)> answer)
        {
            this.answer = answer;
            listener.Start();
            _ = Accept();
        }

        async Task Accept()
        {
            try { while (true) _ = Serve(await listener.AcceptTcpClientAsync()); }
            catch (Exception) { }
        }

        async Task Serve(System.Net.Sockets.TcpClient client)
        {
            using (client)
            {
                try
                {
                    var stream = client.GetStream();
                    var buffer = new byte[65536];
                    int length = 0, head = -1;
                    while (head < 0 && length < buffer.Length)
                    {
                        int read = await stream.ReadAsync(buffer.AsMemory(length));
                        if (read == 0) return;
                        length += read;
                        head = Encoding.ASCII.GetString(buffer,0,length).IndexOf("\r\n\r\n",StringComparison.Ordinal);
                    }
                    if (head < 0) return;
                    string[] lines = Encoding.ASCII.GetString(buffer,0,head).Split("\r\n");
                    string target = lines[0].Split(' ')[1];
                    var headers = new Dictionary<string,string>();
                    foreach (string line in lines.Skip(1))
                    {
                        string[] pair = line.Split(':',2);
                        if (pair.Length == 2) headers[pair[0].Trim().ToLowerInvariant()] = pair[1].Trim();
                    }
                    // Read the whole request before answering, or closing would reset the connection.
                    int want = headers.TryGetValue("content-length",out var size) ? int.Parse(size) : 0;
                    var received = new MemoryStream();
                    received.Write(buffer,head+4,length-(head+4));
                    while (received.Length < want)
                    {
                        int read = await stream.ReadAsync(buffer);
                        if (read == 0) break;
                        received.Write(buffer,0,read);
                    }
                    Interlocked.Increment(ref hits);
                    lock (Targets)
                    {
                        Targets.Add(target);
                        Bodies.Add(Encoding.UTF8.GetString(received.ToArray()));
                    }
                    var (status,body,location,delay) = answer(target,headers);
                    if (delay > 0) await Task.Delay(delay);
                    byte[] payload = Encoding.UTF8.GetBytes(body);
                    string start = $"HTTP/1.1 {status} Fixture\r\nContent-Type: application/json\r\nContent-Length: {payload.Length}\r\n"+
                        "Connection: close\r\n"+(location == null ? "" : "Location: "+location+"\r\n")+"\r\n";
                    await stream.WriteAsync(Encoding.ASCII.GetBytes(start));
                    await stream.WriteAsync(payload);
                    await stream.FlushAsync();
                }
                catch (Exception) { }
            }
        }

        public void Dispose() => listener.Stop();
    }

    // No check may hang the run, whatever the network stack does.
    static async Task<T> Within<T>(Task<T> work,double seconds = 20)
    {
        if (await Task.WhenAny(work,Task.Delay(TimeSpan.FromSeconds(seconds))) != work) throw new Exception("Timed out after "+seconds+" s");
        return await work;
    }

    const string Done = """{"choices":[{"finish_reason":"stop","message":{"content":"{\"action\":\"done\",\"message\":\"ok\"}"}}]}""";

    [Check]
    static async Task SavedKeysFollowTheKeyScope()
    {
        var scope = Guid.NewGuid();
        var one = new Profile {Model="vision",KeyScope=scope};
        var two = new Profile {Model="vision",KeyScope=scope};
        var apart = new Profile {Model="vision"};
        try
        {
            Vault.Save(one.Account,"  fixture-key\n");
            using var shared = new Provider(two).Request("hello",Array.Empty<byte>());
            Checks.Check(shared.Headers.GetValues("Authorization").Single() == "Bearer fixture-key",
                "Profiles that share a key scope read the same Credential Manager entry, trimmed");
            using var alone = new Provider(apart).Request("hello",Array.Empty<byte>());
            Checks.Check(!alone.Headers.Contains("Authorization") &&
                !new Provider(two with {Endpoint="https://example.org/v1/chat/completions"}).Request("hello",Array.Empty<byte>()).Headers.Contains("Authorization"),
                "A key is never offered to another profile or another destination");
            var loaded = await Within(Provider.Load(one));
            using var later = loaded.Request("hello",Array.Empty<byte>());
            Checks.Check(later.Headers.Contains("Authorization"),"Keys load off the interface thread");
        }
        finally { Vault.Save(one.Account,""); }
        Checks.Check(Vault.Read(two.Account) == "","Removing a scoped key removes it for every profile in the scope");
    }

    [Check]
    static async Task DiscoveryPagesOverRealSockets()
    {
        string? seenKey = null;
        using var server = new Loopback((target,headers) =>
        {
            headers.TryGetValue("authorization",out seenKey);
            if (target == "/v1/models")
                return (200,"""{"data":[{"id":"gpt-4o"},{"id":"whisper-1"}],"has_more":true,"last_id":"gpt-4o"}""",null,0);
            if (target == "/v1/models?after=gpt-4o")
                return (200,"""{"data":[{"id":"gpt-4o"},{"id":"gpt-4.1","capabilities":{"vision":true}}],"has_more":false}""",null,0);
            return (404,"{}",null,0);
        });
        var settings = new Profile {Kind=Profile.Chat,Endpoint=server.Origin+"/v1/chat/completions"};
        var catalog = await Within(ProviderCatalog.Discover(settings,"loopback-key",maxRetries:0));
        Checks.Check(catalog.Status == CatalogDiscoveryStatus.Listed && server.Hits == 2 &&
            catalog.Candidates.Select(c=>c.Id).SequenceEqual(new[]{"gpt-4.1","gpt-4o"}),
            "Model listing follows pages, drops duplicates and skips models that cannot chat");
        Checks.Check(seenKey == "Bearer loopback-key" && catalog.Recommendation is {ModelID:"gpt-4.1",ScreenContext:true,AllowActions:true},
            "The key reaches the entered endpoint and the best listed model is recommended");

        using var denied = new Loopback((_,_) => (401,"""{"error":"unauthorized"}""",null,0));
        var refused = await Within(ProviderCatalog.Discover(settings with {Endpoint=denied.Origin+"/v1/chat/completions"},"wrong-key",
            maxRetries:2,retryDelay:TimeSpan.FromMilliseconds(10)));
        Checks.Check(refused.Status == CatalogDiscoveryStatus.AccessDenied && denied.Hits == 1 && !refused.Retryable &&
            !Provider.Json(refused).Contains("wrong-key"),"An invalid key is reported once, without retries or leaking the key");

        string gone;
        using (var closed = new Loopback((_,_) => (200,"{}",null,0))) gone = closed.Origin;
        var offline = await Within(ProviderCatalog.Discover(settings with {Endpoint=gone+"/v1/chat/completions"},"key",
            maxRetries:1,retryDelay:TimeSpan.FromMilliseconds(10)));
        Checks.Check(offline.Status == CatalogDiscoveryStatus.ConnectionFailed && offline.Retryable && offline.Error != null,
            "An unreachable endpoint is a retryable connection failure");
    }

    [Check]
    static async Task RedirectsNeverCarryAKeyElsewhere()
    {
        using var elsewhere = new Loopback((_,_) => (200,"""{"data":[{"id":"gpt-4o"}]}""",null,0));
        using var server = new Loopback((target,_) => (302,"",elsewhere.Origin+target,0));
        var settings = new Profile {Kind=Profile.Chat,Endpoint=server.Origin+"/v1/chat/completions",Model="gpt-4o"};
        var catalog = await Within(ProviderCatalog.Discover(settings,"redirect-key",maxRetries:0));
        var probe = await Within(ProviderCatalog.Probe(settings,"redirect-key"));
        Checks.Check(catalog.Status == CatalogDiscoveryStatus.ConnectionFailed && catalog.Summary == "Model listing failed with HTTP 302." &&
            probe.Status == ProbeStatus.ConnectionFailed && probe.HttpStatus == 302,"Redirects are reported instead of followed");
        string failure = "";
        try { await Within(Provider.Next(settings with {KeyScope=Guid.NewGuid()},"hello","",default)); }
        catch (UserIssue issue) { failure = issue.Message; }
        Checks.Check(failure.Contains("HTTP 302") && server.Hits == 3 && elsewhere.Hits == 0,
            "No request and no key ever reaches the redirect target");
    }

    [Check]
    static async Task ProbeAndCancellationOverRealSockets()
    {
        using var server = new Loopback((target,_) => target.EndsWith("/models") ? (404,"{}",null,0) : (200,Done,null,0));
        var settings = new Profile {Kind=Profile.Chat,Endpoint=server.Origin+"/v1/chat/completions",Model="local-vision"};
        var catalog = await Within(ProviderCatalog.Discover(settings,"",probeIfUnlisted:true,maxRetries:0));
        Checks.Check(catalog.Status == CatalogDiscoveryStatus.NoListingAPI && catalog.Probe is {Status:ProbeStatus.Verified,LatencyMs:>=0} &&
            catalog.Recommendation is {ModelID:"local-vision",Provenance:CapabilityProvenance.VerifiedProbe},
            "A local service without a listing is verified by the safe text probe");

        using var slow = new Loopback((_,_) => (200,"""{"data":[{"id":"gpt-4o"}]}""",null,4000));
        using var cancel = new CancellationTokenSource();
        var clock = Stopwatch.StartNew();
        var pending = ProviderCatalog.Discover(settings with {Endpoint=slow.Origin+"/v1/chat/completions"},"key",maxRetries:0,token:cancel.Token);
        await Task.Delay(100);
        cancel.Cancel();
        bool cancelled = false;
        try { await Within(pending); }
        catch (OperationCanceledException) { cancelled = true; }
        Checks.Check(cancelled && clock.ElapsedMilliseconds < 3000,"Cancelling a slow discovery stops it at once");

        var timedOut = await Within(new Provider(settings with {Endpoint=slow.Origin+"/v1/chat/completions"},"key").Probe(1));
        Checks.Check(timedOut.Status == ProbeStatus.ConnectionFailed && timedOut.Message == "Could not reach endpoint: The request timed out.",
            "A probe gives up after its time limit");
    }

    [Check]
    static async Task DiscoveryResultsArriveOnTheInterfaceThread()
    {
        using var slow = new Loopback((_,_) => (200,"""{"data":[{"id":"gpt-4o"}]}""",null,600));
        using var fast = new Loopback((_,_) => (200,"""{"data":[{"id":"claude-sonnet-4-20250514"}],"has_more":false}""",null,0));
        var dispatcher = System.Windows.Threading.Dispatcher.CurrentDispatcher;
        var controller = new ProviderDiscoveryController(maxRetries:0);
        int changes = 0, elsewhere = 0;
        controller.Changed += () => { changes++; if (!dispatcher.CheckAccess()) elsewhere++; };
        var stale = controller.StartDiscovery(new Profile {Kind=Profile.Chat,Endpoint=slow.Origin+"/v1/chat/completions"},"first-key");
        await Task.Delay(50);
        // The endpoint and key change while the first request is still in flight.
        var fresh = controller.StartDiscovery(new Profile {Kind=Profile.Anthropic,Endpoint=fast.Origin+"/v1/messages"},"second-key");
        var current = await Within(fresh);
        var late = await Within(stale);
        Checks.Check(late == null && current?.Provider == Profile.Anthropic && controller.Catalog == current && !controller.IsDiscovering &&
            controller.Catalog?.Recommendation?.ModelID == "claude-sonnet-4-20250514","A stale result never replaces the current provider's catalog");
        Checks.Check(changes >= 3 && elsewhere == 0,"Discovery state changes are raised on the interface thread");
    }

    [Check]
    static void SavedProfilesSurviveARestart()
    {
        string file = Path.Combine(AppPaths.Data,"profiles-check-"+Guid.NewGuid().ToString("N")+".json");
        try
        {
            Directory.CreateDirectory(AppPaths.Data);
            string id = Guid.NewGuid().ToString();
            File.WriteAllText(file,"{\"profiles\":[{\"id\":\""+id+"\",\"kind\":\"Gemini\",\"endpoint\":\""+Profile.Endpoints[Profile.Gemini]+
                "\",\"model\":\"gemini-2.5-pro\",\"control\":true}],\"selected\":\""+id+"\"}");
            var saved = Preferences.Load(file);
            Checks.Check(saved.Active is {UsesScreen:true,Control:true,Discovery:null,KeyScope:null} && saved.Active.Account.StartsWith(id+"/"),
                "A profile saved by an earlier version loads with its screen context and key account unchanged");
            var probed = saved.Active!.RecordProbe(new ProbeResult(ProbeStatus.Verified,Profile.Gemini,saved.Active.Endpoint,"gemini-2.5-pro",
                200,12,"Verified",true,CapabilityProvenance.VerifiedProbe));
            saved.Use(probed);
            saved.Save(file);
            var reopened = Preferences.Load(file);
            Checks.Check(reopened.Active == probed && reopened.Active?.Discovery?.LastProbe?.Status == ProbeStatus.Verified,
                "A discovery snapshot is still there after a restart");
        }
        finally { File.Delete(file); }
    }
}
#endif
