using System.Reflection;
using System.Text.Json;
using Amazon.Lambda.CloudWatchEvents;
using Amazon.Lambda.TestUtilities;
using Amazon.S3;
using Amazon.S3.Model;
using GridSafety.Core;
using GridSafety.Functions;

namespace GridSafety.Tests;

/// <summary>What the 1,000-drone stress test found: counts capped by a list's length, and reports that read every finding.</summary>
public class StressFixTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 15, 18, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task Every_flying_drone_counts_however_many_there_are()
    {
        var repo = new InMemoryGridRepository();
        for (var i = 0; i < 600; i++)
        {
            var m = Mission.Plan(TestCircuits.Line, $"LOAD-{i}", "Pat", null, Now.AddSeconds(i));
            m.MoveTo(MissionStatus.InFlight, Now.AddSeconds(i));
            await repo.SaveMissionAsync(m);
            await repo.SaveDroneAsync(new DroneState { DroneId = m.DroneId, MissionId = m.Id, Status = DroneStatus.Flying, LastSeen = Now });
        }

        var drones = await DroneState.ListSettledAsync(repo);
        var stats = OpsStats.Compute(await repo.ListMissionsSinceAsync(Now - OpsStats.MissionWindow), [], drones, Now);

        Assert.Equal(600, stats.DronesFlying);
        Assert.Equal(600, stats.ActiveMissions);
        Assert.Equal(600, stats.MissionsLast7Days);
    }

    [Fact]
    public async Task A_report_reads_only_its_own_missions_findings()
    {
        var (repo, mission) = await FlownAsync(findings: 2);
        var s3 = FakeS3.Create();

        await ReportAsync(NoFindingList.Wrap(repo), s3, mission.Id);

        Assert.Contains("Findings<b>2</b>", s3.Body);
        Assert.NotNull((await repo.GetMissionAsync(mission.Id))!.ReportKey);
    }

    [Fact]
    public async Task A_mission_from_before_finding_ids_still_gets_them_in_its_report()
    {
        var (repo, mission) = await FlownAsync(findings: 2);
        var old = (await repo.GetMissionAsync(mission.Id))!;
        old.FindingIds.Clear();
        await repo.SaveMissionAsync(old);
        var s3 = FakeS3.Create();

        await ReportAsync(repo, s3, mission.Id);

        Assert.Contains("Findings<b>2</b>", s3.Body);
    }

    private static async Task<(InMemoryGridRepository Repo, Mission Mission)> FlownAsync(int findings)
    {
        var repo = new InMemoryGridRepository();
        var mission = Mission.Plan(TestCircuits.Line, "DRN-1", "Pat", null, Now);
        await repo.SaveMissionAsync(mission);
        var ingest = new DroneIngestService(repo, TestCircuits.Catalog, new InMemoryEventPublisher(), TimeProvider.System);
        for (var i = 0; i < findings; i++)
            await ingest.HandleAsync(new DroneMessage
            {
                Kind = MessageKinds.Finding, DroneId = "DRN-1", MissionId = mission.Id,
                Finding = new FindingReport(TestCircuits.Line.Structures[i].Id, FindingType.VegetationEncroachment, 3, 0.9, null),
            });
        return (repo, mission);
    }

    private static Task ReportAsync(IGridRepository repo, FakeS3 s3, string missionId)
    {
        var e = new GridEvent { DetailType = EventNames.MissionStatusChanged, EntityType = "Mission", EntityId = missionId, Summary = "", OccurredAt = Now };
        return new MissionReportGenerator(repo, TestCircuits.Catalog, (IAmazonS3)(object)s3, "reports", TimeProvider.System)
            .HandleAsync(new CloudWatchEvent<JsonElement> { Detail = JsonSerializer.SerializeToElement(e, Json.Options) }, new TestLambdaContext());
    }

    /// <summary>The real repository, except that listing every finding fails.</summary>
    public class NoFindingList : DispatchProxy
    {
        private IGridRepository _inner = null!;

        public static IGridRepository Wrap(IGridRepository inner)
        {
            var proxy = Create<IGridRepository, NoFindingList>();
            ((NoFindingList)(object)proxy)._inner = inner;
            return proxy;
        }

        protected override object? Invoke(MethodInfo? method, object?[]? args) =>
            method!.Name == nameof(IGridRepository.ListFindingsAsync)
                ? throw new InvalidOperationException("A report must not read the whole findings list.")
                : method.Invoke(_inner, args);
    }

    public class FakeS3 : DispatchProxy
    {
        public string Body { get; private set; } = "";

        public static FakeS3 Create() => (FakeS3)(object)Create<IAmazonS3, FakeS3>();

        protected override object? Invoke(MethodInfo? method, object?[]? args)
        {
            if (method?.Name != nameof(IAmazonS3.PutObjectAsync) || args![0] is not PutObjectRequest put) throw new NotSupportedException(method?.Name);
            Body = put.ContentBody;
            return Task.FromResult(new PutObjectResponse());
        }
    }
}
