using RequestProcessing.Core.Workflow.Admissions;
using RequestProcessing.Core.Workflow.Ingress;
using RequestProcessing.Core.Workflow.Releases;
using RequestProcessing.Core.Workflow.UnitTests.Ingress;
using Xunit;
using static RequestProcessing.Core.Workflow.UnitTests.Ingress.IngressFixtures;

namespace RequestProcessing.Core.Workflow.UnitTests.Admissions;

/// <summary>Verifies independent evidence locators and revocation through asynchronous boundaries.</summary>
public sealed class AdmissionPermissionTests
{
    /// <summary>Exercises all three actions against present and absent evidence and a closed route.</summary>
    /// <returns>Completion after checking the observed effects.</returns>
    [Fact]
    public async Task IndependentPermissions()
    {
        var host = await Create();
        host.Allowed = [AdmissionAction.Submit];
        var client = host.Open();
        var receipt = await host.Submit();
        Assert.Equal(receipt, await host.Submit());
        Assert.Equal(new[] { "AcceptedUtc", "RunId" }, typeof(AdmissionReceipt).GetProperties().Select(p => p.Name).Order());
        host.Closed = true;
        host.Calls.Clear();
        var missing = """{"subject":"other","purpose":"review"}"""u8.ToArray();
        foreach (var query in new[] { Case, missing })
        {
            await Deny(() => client.ReadCaseAsync(query));
        }
        foreach (var query in new[] { Run(receipt.RunId), Run(Guid.NewGuid()) })
        {
            await Deny(() => client.ReadRunAsync(query));
        }
        Assert.DoesNotContain("case", host.Calls);
        Assert.DoesNotContain("run", host.Calls);
        host.Allowed = [AdmissionAction.ReadCase];
        var record = (await client.ReadCaseAsync(Case))!;
        Assert.Equal("one", record.ReadInput(WorkflowCaseTests.Input().Contract).Read());
        Assert.Equal("articles", record.Identity.SubjectNamespace);
        Assert.Null(await client.ReadCaseAsync(missing));
        await Deny(() => client.ReadRunAsync(Run(receipt.RunId)));
        await Deny(() => host.Submit());
        host.Substitute = record;
        await Deny(() => client.ReadCaseAsync(missing));
        host.Allowed = [AdmissionAction.ReadRun];
        Assert.Equal(receipt, (await client.ReadRunAsync(Run(receipt.RunId)))!.Receipt);
        Assert.Null(await client.ReadRunAsync(Run(Guid.NewGuid())));
        await Deny(() => client.ReadCaseAsync(Case));
        await Deny(() => host.Submit());
        host.Identity = host.Identity with
        {
            SubjectNamespace = "unrelated"
        };
        Assert.Null(await client.ReadRunAsync(Run(receipt.RunId)));
        Assert.Null(await host.Client.FindAsync(receipt.RunId));
        host.Identity = host.Identity with
        {
            Owner = "other",
            SubjectNamespace = "articles"
        };
        Assert.Null(await client.ReadRunAsync(Run(receipt.RunId)));
        host.Identity = host.Identity with
        {
            Owner = "editor",
            Scope = new("test", "west"),
            Tenant = "tenantB"
        };
        Assert.Null(await client.ReadRunAsync(Run(receipt.RunId)));
        Assert.DoesNotContain("route", host.Calls);
    }

    /// <summary>Denies swapped actions, revoked grants and changed revisions before effects or disclosure.</summary>
    /// <returns>Completion after checking the observed effects.</returns>
    [Fact]
    public async Task StaleOrSwappedGrant()
    {
        var host = await Create();
        host.Swap = AdmissionAction.ReadRun;
        await Deny(() => host.Submit());
        await Deny(() => host.Open().ReadCaseAsync(Case));
        Assert.DoesNotContain("lookup", host.Calls);
        host.Swap = null;
        host.Pause = async stage =>
        {
            await Task.Yield();
            if (stage == "policy")
            {
                host.Identity = host.Identity with
                {
                    Revision = 8
                };
            }
        };
        await Deny(() => host.Submit());
        Assert.Empty(host.Candidates);
        var receipt = await host.Submit();
        host.Pause = async stage =>
        {
            await Task.Yield();
            host.Revoked = true;
        };
        await Deny(() => host.Open().ReadRunAsync(Run(receipt.RunId)));
        host.Revoked = false;
        await Deny(() => host.Open().ReadCaseAsync(Case));
        host.Revoked = false;
        await Deny(() => host.Submit());
        Assert.Single(host.Winners);
        Assert.DoesNotContain("alias", host.Calls);
    }

    /// <summary>Checks early cancellation and lost acknowledgement without issuing a fresh command.</summary>
    /// <returns>Completion after checking the observed effects.</returns>
    [Fact]
    public async Task CancelledObserverReconciles()
    {
        foreach (var phase in new[] { "before", "lookup", "policy", "commit", "committed" })
        {
            var host = await Create();
            using var cancel = new CancellationTokenSource();
            host.Pause = stage =>
            {
                if (stage == phase)
                {
                    cancel.Cancel();
                }
                return Task.CompletedTask;
            };
            await host.Pause("before");
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => host.Submit(token: cancel.Token));
            if (phase == "before")
            {
                Assert.Empty(host.Calls);
            }
            Assert.Equal(phase == "committed" ? 1 : 0, host.Winners.Count);
            host.Revoked = true;
            await Deny(() => host.Submit());
            host.Revoked = false;
            var receipt = await host.Submit();
            Assert.Equal(receipt.RunId, Assert.Single(host.Winners).Key);
        }
    }

    /// <summary>Refuses expiry and misbound actors before allowing a new alias or returning an existing receipt.</summary>
    /// <returns>Completion after checking the authorized control and the rejected calls.</returns>
    [Fact]
    public async Task LiveGrantOwnsAliasAndReceipt()
    {
        var host = await Create();
        var receipt = await host.Submit();
        var alias = """{"subject":"42","purpose":"review","key":"alias"}"""u8.ToArray();
        host.Calls.Clear();
        host.GrantActor = "someoneElse";
        await Deny(() => host.Open().SubmitAsync(alias, WorkflowCaseTests.Input()));
        Assert.DoesNotContain("lookup", host.Calls);
        host.GrantActor = null;
        host.ExpiresUtc = DateTimeOffset.UnixEpoch;
        await Deny(() => host.Open().SubmitAsync(alias, WorkflowCaseTests.Input()));
        Assert.DoesNotContain("alias", host.Calls);
        host.ExpiresUtc = DateTimeOffset.MaxValue;
        Assert.Equal(receipt, await host.Open().SubmitAsync(alias, WorkflowCaseTests.Input()));
        Assert.Single(host.Calls, phase => phase == "alias");
        host.Pause = async phase =>
        {
            await Task.Yield();
            host.ExpiresUtc = DateTimeOffset.UnixEpoch;
        };
        await Deny(() => host.Submit());
        await Deny(() => host.Open().ReadRunAsync(Run(receipt.RunId)));
        Assert.DoesNotContain("run", host.Calls);
    }

    /// <summary>Requires a live, unchanged submit grant at the instant the directory records an alias or a new run.</summary>
    /// <param name="phase">The directory wait immediately before the protected write.</param>
    /// <param name="change">The permission change applied while that write is suspended.</param>
    /// <returns>Completes after a denied write and a successful retry with restored authority.</returns>
    [Theory]
    [InlineData("lookup", "expired")]
    [InlineData("commit", "expired")]
    [InlineData("lookup", "revoked")]
    [InlineData("commit", "revoked")]
    [InlineData("lookup", "revision")]
    [InlineData("commit", "revision")]
    [InlineData("lookup", "action")]
    [InlineData("commit", "action")]
    [InlineData("lookup", "actor")]
    [InlineData("commit", "actor")]
    public async Task GrantMustRemainValidUntilWrite(string phase, string change)
    {
        var host = await Create();
        var identity = host.Identity;
        var original = phase == "lookup" ? await host.Submit() : null;
        var control = original == null ? Start : """{"subject":"42","purpose":"review","key":"alias"}"""u8.ToArray();
        var client = host.Open();
        var paused = false;
        host.Pause = async step =>
        {
            if (step != phase)
            {
                return;
            }
            await Task.Yield();
            paused = true;
            switch (change)
            {
                case "expired":
                    host.ExpiresUtc = DateTimeOffset.UnixEpoch;
                    break;
                case "revoked":
                    host.Revoked = true;
                    break;
                case "revision":
                    host.Identity = identity with
                    {
                        Revision = identity.Revision + 1
                    };
                    break;
                case "action":
                    host.Swap = AdmissionAction.ReadCase;
                    break;
                case "actor":
                    host.GrantActor = "replacement";
                    break;
                default:
                    throw new ArgumentOutOfRangeException(nameof(change));
            }
        };

        await Deny(() => client.SubmitAsync(control, WorkflowCaseTests.Input()));
        Assert.True(paused);
        Assert.DoesNotContain("alias", host.Calls);
        Assert.Equal(original == null ? 0 : 1, host.Winners.Count);

        host.Pause = _ => Task.CompletedTask;
        host.Identity = identity;
        host.ExpiresUtc = DateTimeOffset.MaxValue;
        host.Revoked = false;
        host.Swap = null;
        host.GrantActor = null;
        var recovered = await client.SubmitAsync(control, WorkflowCaseTests.Input());
        Assert.Equal(recovered, await client.SubmitAsync(control, WorkflowCaseTests.Input()));
        Assert.Equal(recovered.RunId, Assert.Single(host.Winners).Key);
        if (original != null)
        {
            Assert.Equal(original, recovered);
            Assert.Single(host.Calls, step => step == "alias");
        }
    }
}
