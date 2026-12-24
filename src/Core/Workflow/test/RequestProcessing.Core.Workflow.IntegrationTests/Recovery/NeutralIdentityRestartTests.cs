using System.Security.Cryptography;
using System.Text.Json;
using Xunit;

namespace RequestProcessing.Core.Workflow.IntegrationTests.Recovery;

/// <summary>Verifies two retained graph registrations on each isolated SQL Server store across exits.</summary>
public sealed class NeutralIdentityRestartTests
{
    private sealed class IdentityFactAttribute : FactAttribute
    {
        /// <summary>Skips only when both explicit N1 settings are absent.</summary>
        public IdentityFactAttribute()
        {
            if (Environment.GetEnvironmentVariable("N1_SQL_PROFILE") is null
                && Environment.GetEnvironmentVariable("N1_RECOVERY_DIR") is null)
            {
                Skip = "Opt in using the two fresh N1 native stores and recovered catalog pins.";
            }
        }
    }

    /// <summary>Exercises the exact pinned worker with two article releases on each independent allocation.</summary>
    /// <returns>Completion after migration replay and independent cold verification of the original instances.</returns>
    [IdentityFact]
    public async Task BothReleasesResumeWithRestoredCatalogPins()
    {
        var root = Environment.GetEnvironmentVariable("N1_RECOVERY_DIR")!;
        Assert.True(Path.IsPathFullyQualified(root) && File.Exists(Environment.GetEnvironmentVariable("N1_SQL_PROFILE")));
        var worker = Path.Combine(root, "worker", "RequestProcessing.Core.Workflow.IntegrationTests.Recovery.NativeRestartWorker.dll");
        var hash = Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(worker)));
        var run = Directory.CreateDirectory(Path.Combine(root, Guid.NewGuid().ToString("N"))).FullName;
        string[] slots = ["n1_native_01", "n1_native_02"];
        foreach (var slot in slots)
        {
            var folder = Directory.CreateDirectory(Path.Combine(run, slot)).FullName;
            File.Copy(Path.Combine(root, "recovered.json"), Path.Combine(folder, "recovered.json"));
        }

        async Task<JsonElement[]> Phase(string phase, string? name = null)
        {
            var reports = await Task.WhenAll(slots.Select(async slot =>
            {
                var folder = Path.Combine(run, slot);
                var report = await RecoveryProcess.RunAsync(worker, phase, slot, folder);
                Assert.Equal(hash, report.GetProperty("workerHash").GetString());
                await File.WriteAllTextAsync(Path.Combine(folder, (name ?? phase) + ".json"), report.GetRawText());
                if (phase == "start")
                {
                    await File.WriteAllTextAsync(Path.Combine(folder, "starts.json"), report.GetProperty("result").GetRawText());
                }
                return report;
            }));
            Assert.NotEqual(reports[0].GetProperty("Database").GetString(), reports[1].GetProperty("Database").GetString());
            return reports;
        }

        Assert.All(await Phase("conflict"), r => Assert.True(r.GetProperty("result").GetProperty("rejectedBeforeConnection").GetBoolean()));
        Assert.All(await Phase("prepare"), r => Assert.Equal(10, r.GetProperty("result").GetProperty("expected").GetArrayLength()));
        Assert.All(await Phase("permissions"), r => Assert.Equal(229, r.GetProperty("result").GetProperty("historyWrites").GetInt32()));
        var starts = await Phase("start");
        Assert.True(starts.Max(r => r.GetProperty("started").GetDateTime()) < starts.Min(r => r.GetProperty("finished").GetDateTime()));
        var instances = starts.SelectMany(r => r.GetProperty("result").EnumerateArray()).ToArray();
        Assert.Equal(4, instances.Length);
        Assert.Distinct(instances.Select(r => r.GetProperty("InstanceId").GetString()));
        Assert.Distinct(instances.Select(r => r.GetProperty("Review").GetProperty("Subscription").GetString()));

        foreach (var phase in new[] { "missing", "mismatch" })
        {
            Assert.All(await Phase(phase), r => Assert.Equal(phase, r.GetProperty("result").GetProperty("blocked").GetString()));
        }
        var resume = await Phase("resume");
        foreach (var row in await Phase("prepare", "replay"))
        {
            var migration = row.GetProperty("result");
            Assert.True(JsonElement.DeepEquals(migration.GetProperty("expected"), migration.GetProperty("before")));
        }
        var final = await Phase("verify");
        for (var n = 0; n < 2; n++)
        {
            Assert.NotEqual(starts[n].GetProperty("pid").GetInt32(), resume[n].GetProperty("pid").GetInt32());
            Assert.True(JsonElement.DeepEquals(resume[n].GetProperty("result"), final[n].GetProperty("result")));
        }
    }
}
