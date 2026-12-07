using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Amazon.DynamoDBv2;
using Amazon.DynamoDBv2.Model;
using Amazon.IoT;
using Amazon.IoT.Model;
using Amazon.IotData;
using Amazon.IotData.Model;
using Amazon.S3;
using Amazon.S3.Model;
using GridSafety.Core;
using GridSafety.Core.Simulation;

/// <summary>
/// Stress test: one continuous ramp of drones flying at once, measuring what the system does under the load.
///
///   Local:  dotnet run --project tools/GridSafety.Simulator -- --swarm 10,50,100 --api http://localhost:5090
///   AWS:    dotnet run --project tools/GridSafety.Simulator -- --swarm 10,50,100 --aws --table GridSafety-prod-... --site https://...
///
/// The ramp: with --swarm 10,50,100 and --step-seconds 120, drones 1–10 take off at once, 11–50 join after two minutes,
/// 51–100 after four, and all of them land after six. Each drone flies ONE mission (so a run adds as many missions as
/// its largest step), back and forth along its line, one telemetry point every 400 ms like the demo flights, with no
/// findings, so nothing pages on-call. Locally missions are planned through the API; on AWS they are written to the
/// table directly and telemetry is published to IoT Core, exactly like a real drone (see LoadTestPolicyArn).
///
/// Meanwhile a few "viewers" read the guest API the way open browsers do. Per step it reports:
///   - send: how long each telemetry message takes to be accepted (local: ingest done; AWS: IoT Core accepted it)
///   - reads: how long the drone list and stats take while the drones fly, and how many fail
///   - position age: how old each flying drone's position is when a viewer sees it (includes up to one 400 ms tick);
///     on AWS this is the end-to-end lag from the drone through IoT Core and the ingest Lambda to the API
/// and writes summary.csv and timeline.csv (one row a second) to the output folder.
/// </summary>
internal static class Swarm
{
    public static async Task<int> RunAsync(string[] args, Options opts)
    {
        string? Val(string name) => Array.IndexOf(args, name) is var i and >= 0 && i + 1 < args.Length ? args[i + 1] : null;
        var steps = (Val("--swarm") ?? "10").Split(',', StringSplitOptions.RemoveEmptyEntries).Select(s => int.Parse(s, CultureInfo.InvariantCulture)).ToList();
        var stepSeconds = int.TryParse(Val("--step-seconds"), out var ss) && ss > 0 ? ss : 120;
        var viewers = int.TryParse(Val("--viewers"), out var v) && v >= 0 ? v : opts.Aws ? 2 : 5;
        var prefix = Val("--prefix") ?? "LOAD";
        var outDir = Val("--out") ?? Path.Combine("artifacts", "stress", DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture));
        var tick = TimeSpan.FromMilliseconds(400 / opts.Speed);
        var table = Val("--table");
        var site = (Val("--site") ?? opts.Api).TrimEnd('/');

        if (steps.Count == 0 || steps.Any(n => n is < 1 or > 1000) || steps.Zip(steps.Skip(1)).Any(p => p.Second <= p.First))
        {
            Console.Error.WriteLine("--swarm takes rising drone counts between 1 and 1000, e.g. --swarm 10,50,100");
            return 1;
        }
        if (opts.Aws && (table is null || Val("--site") is null))
        {
            Console.Error.WriteLine("--swarm --aws needs --table <TableName output> and --site <site URL, for the viewers>.");
            return 1;
        }

        Directory.CreateDirectory(outDir);
        var rng = opts.Seed is { } seed ? new Random(seed) : new Random();
        // Lines with at least a few minutes of flying, so a drone sweeps back and forth rather than hopping between ends.
        var circuits = StaticCircuitCatalog.Instance.All.Where(c => c.Structures.Count >= 8).ToList();
        var clock = Stopwatch.StartNew();
        var stats = new RunStats(clock);

        await using IPlanAndSend link = opts.Aws ? await AwsLink.CreateAsync(table!, stats, clock) : new LocalLink(opts.Api, stats, clock);
        using var reader = new HttpClient { BaseAddress = new Uri(site + "/"), Timeout = TimeSpan.FromSeconds(30) };
        reader.DefaultRequestHeaders.UserAgent.ParseAdd("GridSafety-demo/1.0 (load test)");

        Console.WriteLine($"Swarm: {string.Join(" → ", steps)} drones, {stepSeconds} s a step, {viewers} viewers, " +
                          (opts.Aws ? $"AWS IoT Core + table {table}, reading {site}" : $"local API {opts.Api}"));
        Console.WriteLine($"Results: {Path.GetFullPath(outDir)}");

        var total = TimeSpan.FromSeconds(stepSeconds * steps.Count);
        bool Flying() => clock.Elapsed < total;
        int StepAt(TimeSpan t) => Math.Min(steps.Count - 1, (int)(t.TotalSeconds / stepSeconds));
        using var stop = new CancellationTokenSource();

        var drones = Enumerable.Range(1, steps[^1]).Select(i => (Id: $"{prefix}-{i:000}", Step: steps.FindIndex(n => n >= i))).ToList();
        var flights = drones.Select(async d =>
        {
            var droneRng = new Random(rng.Next());
            // Join at the start of this drone's step, spread over two seconds so drones don't report in lockstep.
            var joinAt = TimeSpan.FromSeconds(d.Step * stepSeconds) + TimeSpan.FromMilliseconds(droneRng.Next(0, 2000));
            if (joinAt > clock.Elapsed) await Task.Delay(joinAt - clock.Elapsed);
            if (!Flying()) return;

            string? missionId = null;
            Circuit? circuit = null;
            for (var attempt = 0; missionId is null && attempt < 5 && Flying(); attempt++)
            {
                circuit = circuits[droneRng.Next(circuits.Count)];
                missionId = await link.PlanAsync(circuit, d.Id);
                if (missionId is null) await Task.Delay(1000);
            }
            if (missionId is null || circuit is null) return;
            stats.Missions.Increment();

            // Back and forth along the first flight of the line until the run ends, then land.
            var plan = FlightPlan.Build(circuit.Stretch(1), droneRng, scriptedIncidents: false, DateTimeOffset.UtcNow).Points;
            var path = plan.Concat(plan.Reverse().Skip(1).SkipLast(1)).ToList();
            for (var i = 0; Flying(); i++)
            {
                var p = path[i % path.Count] with { Timestamp = DateTimeOffset.UtcNow };
                await link.SendAsync(new DroneMessage { Kind = MessageKinds.Telemetry, DroneId = d.Id, MissionId = missionId, Points = [p] });
                await Task.Delay(tick);
            }
            await link.SendAsync(new DroneMessage { Kind = MessageKinds.Landed, DroneId = d.Id, MissionId = missionId });
        }).ToList();

        var viewerTasks = Enumerable.Range(0, viewers).Select(async i =>
        {
            await Task.Delay(TimeSpan.FromMilliseconds(i * 1000.0 / Math.Max(1, viewers)));
            while (!stop.IsCancellationRequested)
            {
                await ReadAsync(reader, "api/public/drones", stats, json => RecordPositionAges(json, prefix, stats));
                await ReadAsync(reader, "api/public/stats", stats, null);
                try { await Task.Delay(1000, stop.Token); } catch (OperationCanceledException) { }
            }
        }).ToList();

        // Keep watching for a while after landing on AWS: throttled messages are retried, so positions can still be catching up.
        var drainSeconds = int.TryParse(Val("--drain-seconds"), out var ds) && ds >= 0 ? ds : opts.Aws ? 60 : 5;
        var timeline = new StringBuilder("second,drones,sent_ok,send_errors,send_p50_ms,send_p95_ms,reads_ok,read_errors,read_p95_ms,position_age_p50_ms,position_age_p95_ms\n");
        var progress = Task.Run(async () =>
        {
            for (var s = 1; !stop.IsCancellationRequested; s++)
            {
                var due = TimeSpan.FromSeconds(s) - clock.Elapsed;
                if (due > TimeSpan.Zero) { try { await Task.Delay(due, stop.Token); } catch (OperationCanceledException) { } }
                var t = TimeSpan.FromSeconds(s - 1);
                var flyingNow = t < total ? steps[StepAt(t)] : 0;
                var row = stats.Second(s - 1);
                timeline.AppendLine(CultureInfo.InvariantCulture,
                    $"{s - 1},{flyingNow},{row.SentOk},{row.SendErrors},{row.SendP50:0},{row.SendP95:0},{row.ReadsOk},{row.ReadErrors},{row.ReadP95:0},{row.AgeP50:0},{row.AgeP95:0}");
                Console.Write($"\r  {s,4} s  {flyingNow,4} drones  {row.SentOk,4} msg/s  send p95 {row.SendP95,6:0} ms  read p95 {row.ReadP95,6:0} ms  " +
                              $"age p50 {row.AgeP50,7:0} ms  errors {row.SendErrors + row.ReadErrors,4}   ");
            }
        });

        await Task.WhenAll(flights);
        var landed = clock.Elapsed;
        if (drainSeconds > 0) await Task.Delay(TimeSpan.FromSeconds(drainSeconds));
        await stop.CancelAsync();
        await Task.WhenAll(viewerTasks);
        await progress;
        Console.WriteLine();

        var phases = steps.Select((n, i) => (Name: $"{n} drones", From: i * (double)stepSeconds, To: (i + 1) * (double)stepSeconds))
            .Append((Name: "after landing", From: landed.TotalSeconds, To: clock.Elapsed.TotalSeconds)).ToList();
        var csv = new StringBuilder(PhaseResult.CsvHeader + "\n");
        foreach (var (name, from, to) in phases)
        {
            var r = stats.Phase(name, from, to);
            Console.WriteLine(r.Describe());
            csv.AppendLine(r.ToCsv());
        }
        Console.WriteLine($"   missions {stats.Missions.Value}, errors: {stats.DescribeErrors()}");
        Console.WriteLine($"   ran {DateTimeOffset.UtcNow - clock.Elapsed:yyyy-MM-ddTHH:mm:ssZ} to {DateTimeOffset.UtcNow:yyyy-MM-ddTHH:mm:ssZ} (UTC)");

        await File.WriteAllTextAsync(Path.Combine(outDir, "summary.csv"), csv.ToString());
        await File.WriteAllTextAsync(Path.Combine(outDir, "timeline.csv"), timeline.ToString());
        await File.WriteAllTextAsync(Path.Combine(outDir, "window.txt"),
            $"{DateTimeOffset.UtcNow - clock.Elapsed:yyyy-MM-ddTHH:mm:ssZ} {DateTimeOffset.UtcNow:yyyy-MM-ddTHH:mm:ssZ}\n");
        Console.WriteLine($"Wrote summary.csv, timeline.csv and window.txt to {outDir}");
        if (opts.Aws)
            Console.WriteLine($"Once the backlog has drained, take the drones off the map with --clear-drones {steps[^1]} --aws --table {table}");
        return 0;
    }

    /// <summary>
    /// Removes the load-test drones' map positions (their DRONE#LOAD-nnn STATE rows) after a run; their missions stay in
    /// the history. Run it once the run's backlog has drained: a late retried message would put a drone back.
    /// </summary>
    public static async Task<int> ClearDronesAsync(string[] args, Options opts)
    {
        string? Val(string name) => Array.IndexOf(args, name) is var i and >= 0 && i + 1 < args.Length ? args[i + 1] : null;
        var prefix = Val("--prefix") ?? "LOAD";
        if (!opts.Aws || Val("--table") is not { } table || !int.TryParse(Val("--clear-drones"), out var n) || n is < 1 or > 1000)
        {
            Console.Error.WriteLine("Usage: --clear-drones <count> --aws --table <TableName output> (locally, restarting the API clears them)");
            return 1;
        }
        using var db = new AmazonDynamoDBClient();
        var removed = 0;
        await Parallel.ForEachAsync(Enumerable.Range(1, n), new ParallelOptions { MaxDegreeOfParallelism = 8 }, async (i, ct) =>
        {
            var res = await db.DeleteItemAsync(new Amazon.DynamoDBv2.Model.DeleteItemRequest
            {
                TableName = table,
                Key = new()
                {
                    ["PK"] = new Amazon.DynamoDBv2.Model.AttributeValue { S = $"DRONE#{prefix}-{i:000}" },
                    ["SK"] = new Amazon.DynamoDBv2.Model.AttributeValue { S = "STATE" },
                },
                ReturnValues = Amazon.DynamoDBv2.ReturnValue.ALL_OLD,
            }, ct);
            if (res.Attributes is { Count: > 0 }) Interlocked.Increment(ref removed);
        });
        Console.WriteLine($"Removed {removed} of {prefix}-001..{prefix}-{n:000} from the map; their missions stay.");
        return 0;
    }

    /// <summary>
    /// Deletes the load-test flights for good: every mission flown by a LOAD-nnn drone, its telemetry points and its S3
    /// report. Other missions are never touched (the drone ID is checked on each one). Deletes the mission's META row last,
    /// so an interrupted run can simply be run again. Use --dry-run first to see what it would delete.
    /// </summary>
    public static async Task<int> ClearMissionsAsync(string[] args, Options opts)
    {
        string? Val(string name) => Array.IndexOf(args, name) is var i and >= 0 && i + 1 < args.Length ? args[i + 1] : null;
        var prefix = (Val("--prefix") ?? "LOAD") + "-";
        var dryRun = args.Contains("--dry-run");
        if (!opts.Aws || Val("--table") is not { } table || Val("--bucket") is not { } bucket)
        {
            Console.Error.WriteLine("Usage: --clear-missions --aws --table <TableName output> --bucket <ReportsBucket output> [--dry-run]");
            return 1;
        }
        static AttributeValue S(string v) => new() { S = v };
        using var db = new AmazonDynamoDBClient();
        using var s3 = new AmazonS3Client();

        var missions = new List<(string Pk, string? Report)>();
        var kept = 0;
        Dictionary<string, AttributeValue>? start = null;
        do
        {
            var page = await db.QueryAsync(new QueryRequest
            {
                TableName = table,
                IndexName = "GSI1",
                KeyConditionExpression = "GSI1PK = :p",
                ExpressionAttributeValues = new() { [":p"] = S("MISSION") },
                ProjectionExpression = "PK, Doc",
                ExclusiveStartKey = start,
            });
            foreach (var item in page.Items ?? [])
            {
                var doc = JsonSerializer.Deserialize<Mission>(item["Doc"].S, Json.Options)!;
                if (doc.DroneId.StartsWith(prefix, StringComparison.Ordinal)) missions.Add((item["PK"].S, doc.ReportKey));
                else kept++;
            }
            start = page.LastEvaluatedKey is { Count: > 0 } ? page.LastEvaluatedKey : null;
        } while (start is not null);

        Console.WriteLine($"{missions.Count} missions flown by {prefix}* drones ({missions.Count(m => m.Report is not null)} with a report); {kept} other missions stay.");
        if (dryRun || missions.Count == 0) return 0;

        long rows = 0, reports = 0, done = 0;
        await Parallel.ForEachAsync(missions, new ParallelOptions { MaxDegreeOfParallelism = 6 }, async (m, ct) =>
        {
            // Telemetry first, the META row last: a mission stays findable until everything under it is gone.
            var keys = new List<Dictionary<string, AttributeValue>>();
            Dictionary<string, AttributeValue>? from = null;
            do
            {
                var page = await db.QueryAsync(new QueryRequest
                {
                    TableName = table,
                    KeyConditionExpression = "PK = :pk",
                    ExpressionAttributeValues = new() { [":pk"] = S(m.Pk) },
                    ProjectionExpression = "PK, SK",
                    ExclusiveStartKey = from,
                }, ct);
                keys.AddRange((page.Items ?? []).Where(i => i["SK"].S != "META"));
                from = page.LastEvaluatedKey is { Count: > 0 } ? page.LastEvaluatedKey : null;
            } while (from is not null);
            keys.Add(new() { ["PK"] = S(m.Pk), ["SK"] = S("META") });

            foreach (var chunk in keys.Chunk(25))
            {
                var pending = chunk.Select(k => new WriteRequest { DeleteRequest = new DeleteRequest { Key = k } }).ToList();
                for (var attempt = 0; pending.Count > 0; attempt++)
                {
                    if (attempt > 0) await Task.Delay(TimeSpan.FromMilliseconds(Math.Min(5000, 100 * (1 << Math.Min(attempt, 6)))), ct);
                    var res = await db.BatchWriteItemAsync(new BatchWriteItemRequest { RequestItems = new() { [table] = pending } }, ct);
                    pending = res.UnprocessedItems is { } u && u.TryGetValue(table, out var left) ? left : [];
                }
            }
            Interlocked.Add(ref rows, keys.Count);
            if (m.Report is { } key)
            {
                await s3.DeleteObjectAsync(new DeleteObjectRequest { BucketName = bucket, Key = key }, ct);
                Interlocked.Increment(ref reports);
            }
            if (Interlocked.Increment(ref done) % 50 == 0) Console.WriteLine($"  {done} of {missions.Count} missions, {Interlocked.Read(ref rows):N0} rows deleted");
        });
        Console.WriteLine($"Deleted {done} missions ({rows:N0} rows including telemetry) and {reports} reports.");
        return 0;
    }

    private static async Task ReadAsync(HttpClient http, string path, RunStats stats, Action<JsonElement>? onBody)
    {
        var started = stats.Now;
        try
        {
            using var res = await http.GetAsync(path);
            var body = await res.Content.ReadAsStringAsync();
            if (!res.IsSuccessStatusCode) { stats.ReadError(started, $"GET {path}: {(int)res.StatusCode}"); return; }
            stats.Read(started, (stats.Now - started).TotalMilliseconds);
            if (onBody is not null)
            {
                using var doc = JsonDocument.Parse(body);
                onBody(doc.RootElement);
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            stats.ReadError(started, $"GET {path}: {ex.GetType().Name}");
        }
    }

    private static void RecordPositionAges(JsonElement drones, string prefix, RunStats stats)
    {
        if (drones.ValueKind != JsonValueKind.Array) return;
        var now = DateTimeOffset.UtcNow;
        foreach (var d in drones.EnumerateArray())
        {
            if (!d.TryGetProperty("droneId", out var id) || id.GetString() is not { } droneId || !droneId.StartsWith(prefix + "-", StringComparison.Ordinal)) continue;
            if (!d.TryGetProperty("status", out var status) || status.GetString() != "Flying") continue;
            if (d.TryGetProperty("lastSeen", out var seen) && seen.TryGetDateTimeOffset(out var at))
                stats.PositionAge(stats.Now, (now - at).TotalMilliseconds);
        }
    }

    private interface IPlanAndSend : IAsyncDisposable
    {
        Task<string?> PlanAsync(Circuit circuit, string droneId);
        Task SendAsync(DroneMessage message);
    }

    /// <summary>Local API: plans through POST /api/missions and sends to the dev-only /api/ingest.</summary>
    private sealed class LocalLink : IPlanAndSend
    {
        private readonly HttpClient _http;
        private readonly RunStats _stats;

        public LocalLink(string api, RunStats stats, Stopwatch clock)
        {
            _stats = stats;
            _http = new HttpClient { BaseAddress = new Uri(api + "/"), Timeout = TimeSpan.FromSeconds(30) };
            _http.DefaultRequestHeaders.Add("X-Dev-User", "simulator");
        }

        public async Task<string?> PlanAsync(Circuit circuit, string droneId)
        {
            try
            {
                using var res = await _http.PostAsJsonAsync("api/missions", new { circuitId = circuit.Id, droneId, pilot = "Load Test", leg = 1 }, Json.Options);
                if (!res.IsSuccessStatusCode) { _stats.SendError(_stats.Now, $"plan: {(int)res.StatusCode}"); return null; }
                using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
                return doc.RootElement.GetProperty("mission").GetProperty("id").GetString();
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException or KeyNotFoundException)
            {
                _stats.SendError(_stats.Now, "plan: " + ex.GetType().Name);
                return null;
            }
        }

        public async Task SendAsync(DroneMessage message)
        {
            var started = _stats.Now;
            try
            {
                using var res = await _http.PostAsJsonAsync("api/ingest", message, Json.Options);
                if (res.IsSuccessStatusCode) _stats.Sent(started, (_stats.Now - started).TotalMilliseconds);
                else _stats.SendError(started, $"ingest: {(int)res.StatusCode}");
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
            {
                _stats.SendError(started, "ingest: " + ex.GetType().Name);
            }
        }

        public ValueTask DisposeAsync()
        {
            _http.Dispose();
            return ValueTask.CompletedTask;
        }
    }

    /// <summary>
    /// AWS: writes each drone's mission to the table (like the API would, minus the fleet checks) and publishes telemetry
    /// to IoT Core over HTTPS, like a real drone. Uses the default AWS credentials (set AWS_PROFILE).
    /// </summary>
    private sealed class AwsLink(AmazonIotDataClient data, AmazonDynamoDBClient db, DynamoGridRepository repo, RunStats stats) : IPlanAndSend
    {
        public static async Task<AwsLink> CreateAsync(string table, RunStats stats, Stopwatch clock)
        {
            using var iot = new AmazonIoTClient();
            var endpoint = await iot.DescribeEndpointAsync(new DescribeEndpointRequest { EndpointType = "iot:Data-ATS" });
            var db = new AmazonDynamoDBClient();
            return new AwsLink(new AmazonIotDataClient($"https://{endpoint.EndpointAddress}"), db, new DynamoGridRepository(db, table), stats);
        }

        public async Task<string?> PlanAsync(Circuit circuit, string droneId)
        {
            try
            {
                var mission = Mission.PlanOuting(circuit, [1], droneId, "Load Test", "load test", DateTimeOffset.UtcNow)[0];
                await repo.SaveMissionAsync(mission);
                return mission.Id;
            }
            catch (AmazonDynamoDBException ex)
            {
                stats.SendError(stats.Now, "plan: " + ex.ErrorCode);
                return null;
            }
        }

        public async Task SendAsync(DroneMessage message)
        {
            var started = stats.Now;
            try
            {
                await data.PublishAsync(new PublishRequest
                {
                    Topic = $"gridsafety/drones/{message.DroneId}/{message.Kind}",
                    Qos = 1,
                    Payload = new MemoryStream(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(message, Json.Options))),
                });
                stats.Sent(started, (stats.Now - started).TotalMilliseconds);
            }
            catch (Exception ex) when (ex is AmazonIotDataException or HttpRequestException or TaskCanceledException)
            {
                stats.SendError(started, "publish: " + (ex is AmazonIotDataException a ? a.ErrorCode : ex.GetType().Name));
            }
        }

        public ValueTask DisposeAsync()
        {
            data.Dispose();
            db.Dispose();
            return ValueTask.CompletedTask;
        }
    }

    private sealed class Counter
    {
        private long _n;
        public void Increment() => Interlocked.Increment(ref _n);
        public long Value => Interlocked.Read(ref _n);
    }

    private sealed class RunStats(Stopwatch clock)
    {
        private readonly ConcurrentBag<(double At, double Ms)> _sent = [];
        private readonly ConcurrentBag<(double At, double Ms)> _reads = [];
        private readonly ConcurrentBag<(double At, double Ms)> _ages = [];
        private readonly ConcurrentBag<(double At, bool Read, string Kind)> _errors = [];
        public Counter Missions { get; } = new();
        public TimeSpan Now => clock.Elapsed;

        public void Sent(TimeSpan at, double ms) => _sent.Add((at.TotalSeconds, ms));
        public void Read(TimeSpan at, double ms) => _reads.Add((at.TotalSeconds, ms));
        public void PositionAge(TimeSpan at, double ms) => _ages.Add((at.TotalSeconds, ms));
        public void SendError(TimeSpan at, string kind) => _errors.Add((at.TotalSeconds, false, kind));
        public void ReadError(TimeSpan at, string kind) => _errors.Add((at.TotalSeconds, true, kind));

        public string DescribeErrors() => _errors.IsEmpty ? "none" : string.Join("; ",
            _errors.GroupBy(e => e.Kind).OrderByDescending(g => g.Count()).Select(g => $"{g.Key} ×{g.Count()}"));

        public (int SentOk, int SendErrors, double SendP50, double SendP95, int ReadsOk, int ReadErrors, double ReadP95, double AgeP50, double AgeP95) Second(int s)
        {
            double[] In(ConcurrentBag<(double At, double Ms)> bag) => bag.Where(x => (int)x.At == s).Select(x => x.Ms).ToArray();
            var sent = In(_sent);
            var reads = In(_reads);
            var ages = In(_ages);
            var errors = _errors.Where(e => (int)e.At == s).ToList();
            return (sent.Length, errors.Count(e => !e.Read), Pct(sent, 50), Pct(sent, 95), reads.Length, errors.Count(e => e.Read), Pct(reads, 95), Pct(ages, 50), Pct(ages, 95));
        }

        public PhaseResult Phase(string name, double from, double to)
        {
            double[] In(ConcurrentBag<(double At, double Ms)> bag) => bag.Where(x => x.At >= from && x.At < to).Select(x => x.Ms).ToArray();
            var sent = In(_sent);
            var reads = In(_reads);
            var ages = In(_ages);
            var errors = _errors.Where(e => e.At >= from && e.At < to).ToList();
            var seconds = Math.Max(1, to - from);
            return new PhaseResult(name, seconds, sent.Length, errors.Count(e => !e.Read), sent.Length / seconds,
                Pct(sent, 50), Pct(sent, 95), Pct(sent, 99), reads.Length, errors.Count(e => e.Read), Pct(reads, 50), Pct(reads, 95),
                ages.Length, Pct(ages, 50), Pct(ages, 95), ages.DefaultIfEmpty().Max());
        }

        private static double Pct(double[] xs, double p)
        {
            if (xs.Length == 0) return 0;
            Array.Sort(xs);
            return xs[Math.Clamp((int)Math.Ceiling(p / 100 * xs.Length) - 1, 0, xs.Length - 1)];
        }
    }

    private sealed record PhaseResult(
        string Name, double Seconds, int SentOk, int SendErrors, double MessagesPerSecond, double SendP50, double SendP95, double SendP99,
        int Reads, int ReadErrors, double ReadP50, double ReadP95, int AgeSamples, double AgeP50, double AgeP95, double AgeMax)
    {
        public const string CsvHeader = "phase,seconds,sent_ok,send_errors,msg_per_s,send_p50_ms,send_p95_ms,send_p99_ms,reads_ok,read_errors,read_p50_ms,read_p95_ms,position_age_p50_ms,position_age_p95_ms,position_age_max_ms";

        public string ToCsv() => string.Create(CultureInfo.InvariantCulture,
            $"{Name},{Seconds:0},{SentOk},{SendErrors},{MessagesPerSecond:0.0},{SendP50:0},{SendP95:0},{SendP99:0},{Reads},{ReadErrors},{ReadP50:0},{ReadP95:0},{AgeP50:0},{AgeP95:0},{AgeMax:0}");

        public string Describe() => string.Create(CultureInfo.InvariantCulture, $"""
            ── {Name} ({Seconds:0} s)
               send   {SentOk:N0} ok ({MessagesPerSecond:0.0}/s), {SendErrors} failed, p50 {SendP50:0} ms, p95 {SendP95:0} ms, p99 {SendP99:0} ms
               reads  {Reads:N0} ok, {ReadErrors} failed, p50 {ReadP50:0} ms, p95 {ReadP95:0} ms
               age    position seen by viewers: p50 {AgeP50:0} ms, p95 {AgeP95:0} ms, max {AgeMax:0} ms ({AgeSamples:N0} samples)
            """);
    }
}
