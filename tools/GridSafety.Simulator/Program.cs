// GridSafety drone simulator.
//
// Local (no AWS):  dotnet run --project tools/GridSafety.Simulator
//                  creates a mission through the local API and streams telemetry to /api/ingest.
// AWS IoT Core:    dotnet run --project tools/GridSafety.Simulator -- --aws --mission <id> --circuit <id> --drone <id>
//                  publishes MQTT messages to gridsafety/drones/{drone}/{kind} with your AWS credentials.

using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Amazon.IoT;
using Amazon.IoT.Model;
using Amazon.IotData;
using Amazon.IotData.Model;
using GridSafety.Core;
using GridSafety.Core.Simulation;

var opts = Options.Parse(args);
if (opts.Help)
{
    Console.WriteLine("""
        GridSafety drone simulator

          --circuit <id>     Circuit to patrol (default PITT-MART-115). Run --list to see all
          --drone <id>       Drone id (default DRN-07)
          --mission <id>     Existing mission id (required with --aws; locally one is created for you)
          --leg <n>          Which flight of the line to fly (long lines take several ~20 min flights; default: the one due next)
          --api <url>        Local API base URL (default http://localhost:5080)
          --aws              Publish to AWS IoT Core instead of the local API
          --speed <x>        Playback speed multiplier (default 1)
          --seed <n>         Random seed for a reproducible flight
          --no-incidents     Skip the scripted corridor breach / altitude excursion
          --list             List the circuits (real OpenStreetMap lines) and exit

        Stress test (one continuous ramp, one mission per drone, no findings):
          --swarm <n,n,...>  Drones flying at once in each step, e.g. --swarm 10,50,100
          --step-seconds <s> Length of each step (default 120)
          --viewers <n>      Simulated browsers reading the guest API once a second (default 5 locally, 2 on AWS)
          --aws              Write missions to --table and publish to IoT Core (needs LoadTestPolicyArn); viewers read --site
          --table <name>     The stack's TableName output (with --aws)
          --site <url>       The live site, e.g. https://gridsafety.example.com (with --aws)
          --drain-seconds <s> Keep measuring after landing (default 60 on AWS, 5 locally)
          --keep             On AWS, keep the load-test flights (by default they delete themselves a day later)
          --out <dir>        Where to write the results (default artifacts/stress/<time>)
          --clear-drones <n> After a run: remove LOAD-001..n from the map (their missions stay). With --aws and --table
          --clear-missions   Delete every LOAD-* mission for good, with its telemetry and S3 report. With --aws, --table
                             and --bucket <ReportsBucket output>; add --dry-run to only count them
        """);
    return 0;
}

if (args.Contains("--list"))
{
    foreach (var c in StaticCircuitCatalog.Instance.All)
        Console.WriteLine($"{c.Id,-18} {c.Name,-52} {(c.VoltageKv > 0 ? $"{c.VoltageKv,4} kV" : "   ? kV")}  {c.Structures.Count,3} structures  {c.LengthMeters / 1000:0.0} km");
    return 0;
}

if (args.Contains("--clear-missions")) return await Swarm.ClearMissionsAsync(args, opts);
if (args.Contains("--clear-drones")) return await Swarm.ClearDronesAsync(args, opts);
if (args.Contains("--swarm")) return await Swarm.RunAsync(args, opts);

var circuit = StaticCircuitCatalog.Instance.Find(opts.Circuit)
              ?? throw new ArgumentException($"Unknown circuit {opts.Circuit}");
var rng = opts.Seed is { } seed ? new Random(seed) : new Random();

await using ISimulatorLink link = opts.Aws ? await IotCoreLink.CreateAsync(opts.Drone) : new LocalApiLink(opts.Api);
var (missionId, leg) = opts.Mission is { } given ? (given, opts.Leg) : await link.PlanMissionAsync(circuit.Id, opts.Drone, opts.Leg);
if (missionId is null)
{
    Console.Error.WriteLine("--mission is required with --aws (plan the mission in the console first).");
    return 1;
}

var flight = circuit.Leg(leg);
var stretch = circuit.Stretch(leg);
Console.WriteLine($"✈  {opts.Drone} patrolling {circuit.Name}{(flight is { Of: > 1 } f ? $", flight {f.Number} of {f.Of} ({f.FromLabel} to {f.ToLabel})" : "")} " +
    $"({stretch.Structures.Count} structures, {stretch.LengthMeters / 1000:0.0} km), mission {missionId}");

await DemoFlight.FlyAsync(stretch, opts.Drone, missionId, link, TimeSpan.FromMilliseconds(400 / opts.Speed), rng, TimeProvider.System,
    scriptedIncidents: !opts.NoIncidents,
    onPoint: (i, n, p) => Console.Write($"\r   {i + 1,4}/{n}  {p.Lat:0.00000},{p.Lon:0.00000}  alt {p.AltitudeM,5:0} m  batt {p.BatteryPct,3:0}%  rssi {p.RssiDbm,4:0} dBm   "),
    onFinding: (s, f) => Console.WriteLine($"\n   ⚠ sev {f.Severity} {f.Type} at {s.Label}"));

Console.WriteLine($"\n🛬 Landed. Mission {missionId} complete.");
return 0;

internal sealed record Options(string Circuit, string Drone, string? Mission, string Api, bool Aws, double Speed, int? Seed, bool NoIncidents, bool Help, int? Leg)
{
    public static Options Parse(string[] args)
    {
        string? Val(string name) => Array.IndexOf(args, name) is var i and >= 0 && i + 1 < args.Length ? args[i + 1] : null;
        return new Options(
            Val("--circuit") ?? "PITT-MART-115",
            Val("--drone") ?? "DRN-07",
            Val("--mission"),
            (Val("--api") ?? "http://localhost:5080").TrimEnd('/'),
            args.Contains("--aws"),
            double.TryParse(Val("--speed"), System.Globalization.CultureInfo.InvariantCulture, out var sp) && sp > 0 ? sp : 1,
            int.TryParse(Val("--seed"), out var sd) ? sd : null,
            args.Contains("--no-incidents"),
            args.Contains("--help") || args.Contains("-h"),
            int.TryParse(Val("--leg"), out var lg) && lg > 0 ? lg : null);
    }
}

internal interface ISimulatorLink : IDroneLink, IAsyncDisposable
{
    /// <summary>Plans a mission (locally); returns its id and which flight of the line it is, or a null id with AWS.</summary>
    Task<(string? Id, int? Leg)> PlanMissionAsync(string circuitId, string droneId, int? leg);
}

/// <summary>Local dev: talks to the API's dev-only /api/ingest endpoint.</summary>
internal sealed class LocalApiLink : ISimulatorLink
{
    private readonly HttpClient _http;

    public LocalApiLink(string baseUrl)
    {
        _http = new HttpClient { BaseAddress = new Uri(baseUrl + "/") };
        _http.DefaultRequestHeaders.Add("X-Dev-User", "simulator");
    }

    public async Task<(string? Id, int? Leg)> PlanMissionAsync(string circuitId, string droneId, int? leg)
    {
        var res = await _http.PostAsJsonAsync("api/missions", new { circuitId, droneId, pilot = "Sim Pilot", leg }, Json.Options);
        if (!res.IsSuccessStatusCode) throw new InvalidOperationException($"Could not plan mission: {(int)res.StatusCode} {await res.Content.ReadAsStringAsync()}");
        using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
        var mission = doc.RootElement.GetProperty("mission");
        return (mission.GetProperty("id").GetString(), mission.TryGetProperty("leg", out var l) && l.ValueKind == JsonValueKind.Number ? l.GetInt32() : null);
    }

    public async Task SendAsync(DroneMessage message, CancellationToken ct = default)
    {
        var res = await _http.PostAsJsonAsync("api/ingest", message, Json.Options, ct);
        if (!res.IsSuccessStatusCode) throw new InvalidOperationException($"Ingest failed: {(int)res.StatusCode} {await res.Content.ReadAsStringAsync(ct)}");
    }

    public ValueTask DisposeAsync()
    {
        _http.Dispose();
        return ValueTask.CompletedTask;
    }
}

/// <summary>AWS: publishes to IoT Core over HTTPS (SigV4). The IoT rule routes messages to the ingest Lambda.</summary>
internal sealed class IotCoreLink(AmazonIotDataClient data, string droneId) : ISimulatorLink
{
    public static async Task<IotCoreLink> CreateAsync(string droneId)
    {
        using var iot = new AmazonIoTClient();
        var endpoint = await iot.DescribeEndpointAsync(new DescribeEndpointRequest { EndpointType = "iot:Data-ATS" });
        Console.WriteLine($"   IoT Core endpoint: {endpoint.EndpointAddress}");
        return new IotCoreLink(new AmazonIotDataClient($"https://{endpoint.EndpointAddress}"), droneId);
    }

    public Task<(string? Id, int? Leg)> PlanMissionAsync(string circuitId, string droneId, int? leg) => Task.FromResult<(string?, int?)>((null, leg));

    public async Task SendAsync(DroneMessage message, CancellationToken ct = default)
    {
        await data.PublishAsync(new PublishRequest
        {
            Topic = $"gridsafety/drones/{droneId}/{message.Kind}",
            Qos = 1,
            Payload = new MemoryStream(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(message, Json.Options))),
        }, ct);
    }

    public ValueTask DisposeAsync()
    {
        data.Dispose();
        return ValueTask.CompletedTask;
    }
}
