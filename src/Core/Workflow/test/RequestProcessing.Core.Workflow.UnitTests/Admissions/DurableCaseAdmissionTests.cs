using RequestProcessing.Core.Workflow.Admissions;
using RequestProcessing.Core.Workflow.Data;
using RequestProcessing.Core.Workflow.Placement;
using RequestProcessing.Core.Workflow.Releases;
using Xunit;

namespace RequestProcessing.Core.Workflow.UnitTests.Admissions;

/// <summary>Tests permission ordering, bounded retries and reconciliation without a database.</summary>
public sealed class DurableCaseAdmissionTests
{
    private static readonly ReleaseScope Scope = new("test", "tenant");
    private static readonly AdmissionCommand Request = AdmissionCommand.Create(new(Scope, "editor", "case"),
        "review", "key", WorkflowCaseTests.Input());

    /// <summary>Rechecks the original command before returning a selection failure and reauthorizes each attempt.</summary>
    /// <returns>Completion after inspecting the ordered calls.</returns>
    [Fact]
    public async Task ConcurrentWinnerPrecedesCurrentPolicy()
    {
        var fake = new Directory { WinnerAt = 2 };
        Assert.Equal(fake.Receipt, await fake.Client().AdmitAsync(Request));
        Assert.Equal(new[] { "grant", "lookup", "grant", "select", "grant", "lookup", "grant" }, fake.Calls);
        fake.Revoke = true;
        var failure = await Assert.ThrowsAsync<ReleaseFailure>(() => fake.Client().AdmitAsync(Request));
        Assert.Equal("admission-forbidden", failure.Code);
        Assert.Equal("grant", fake.Calls.Last());
    }

    /// <summary>Limits stale retries and holds an unreachable authority uncertain.</summary>
    /// <returns>Completion after verifying the finite budget.</returns>
    [Fact]
    public async Task NoBlindRetry()
    {
        var fake = new Directory();
        var stale = await Assert.ThrowsAsync<ReleaseFailure>(() => fake.Client().AdmitAsync(Request));
        Assert.Equal("admission-contended", stale.Code);
        Assert.Equal(3, fake.Calls.Count(c => c == "select"));
        Assert.Equal(6, fake.Calls.Count(c => c == "lookup"));
        fake.Calls.Clear();
        fake.Unavailable = true;
        var uncertain = await Assert.ThrowsAsync<ReleaseFailure>(() => fake.Client().AdmitAsync(Request));
        Assert.Equal("commit-uncertain", uncertain.Code);
        Assert.Equal(new[] { "grant", "lookup" }, fake.Calls);
    }

    private sealed class Directory : ICaseAdmissionStore, IAdmissionAuthority
    {
        /// <summary>Records each attempted operation.</summary>
        internal List<string> Calls { get; } = [];
        /// <summary>Specifies the lookup on which a winner becomes visible.</summary>
        internal int WinnerAt
        {
            get; init;
        }
        /// <summary>Represents a committed receipt from another caller.</summary>
        internal AdmissionReceipt Receipt { get; } = new(Guid.NewGuid(), DateTimeOffset.UnixEpoch);
        /// <summary>Denies all subsequent attempts.</summary>
        internal bool Revoke
        {
            get; set;
        }
        /// <summary>Simulates an unreachable store.</summary>
        internal bool Unavailable
        {
            get; set;
        }
        /// <summary>Supplies only the collaborators reachable before a selection succeeds.</summary>
        /// <returns>Coordinator with a failing selection authority.</returns>
        internal DurableCaseAdmission Client() => new(this, this, null!, _ => throw new InvalidOperationException(), null!);

        /// <summary>Records a fresh permission check on each attempt.</summary>
        /// <param name="identity">Requested subject.</param>
        /// <param name="purpose">Requested purpose.</param>
        /// <returns>Permission unless the caller has been revoked.</returns>
        public AdmissionAccess AuthorizeSubmit(CaseIdentity identity, string purpose)
        {
            Calls.Add("grant");
            return Revoke ? throw new ReleaseFailure("admission-forbidden") : new(Scope, "editor", "actor", "producer", 1, AdmissionAction.Submit);
        }
        /// <summary>Rejects inspection on the submit-only fixture.</summary>
        /// <param name="identity">Subject being inspected.</param>
        /// <param name="purpose">Requested purpose.</param>
        /// <returns>No grant in this fixture.</returns>
        public AdmissionAccess AuthorizeCaseRead(CaseIdentity identity, string purpose) => throw new InvalidOperationException();

        /// <summary>Rejects an unexpected run lookup.</summary>
        /// <param name="runId">Public identity.</param>
        /// <returns>No result in this double.</returns>
        public AdmissionAccess AuthorizeRun(Guid runId) => throw new InvalidOperationException();
        /// <summary>Records a stale host decision to force reconciliation.</summary>
        /// <param name="command">Authorized command.</param>
        /// <returns>No proposal while selection remains stale.</returns>
        public AdmissionRoute Select(AdmissionCommand command)
        {
            Calls.Add("select");
            throw new ReleaseFailure("stale-selection");
        }
        /// <summary>Reports a scripted concurrent winner or a directory outage.</summary>
        /// <param name="access">Current permission.</param>
        /// <param name="command">Stable command.</param>
        /// <param name="cancellationToken">Cancellation signal.</param>
        /// <returns>The observed binding and receipt.</returns>
        public Task<AdmissionLookup> LookupAsync(AdmissionAccess access, AdmissionCommand command, CancellationToken cancellationToken)
        {
            Calls.Add("lookup");
            if (Unavailable)
            {
                throw new ReleaseFailure("storage-unavailable");
            }
            return Task.FromResult(new AdmissionLookup(null, Calls.Count(c => c == "lookup") == WinnerAt ? Receipt : null));
        }
        /// <summary>Fails the test if a stale proposal reaches persistence.</summary>
        /// <param name="access">Current permission.</param>
        /// <param name="command">Stable command.</param>
        /// <param name="candidate">Proposed deployment.</param>
        /// <param name="cancellationToken">Cancellation signal.</param>
        /// <returns>No receipt from this double.</returns>
        public Task<AdmissionReceipt> CommitAsync(AdmissionAccess access, AdmissionCommand command,
            AdmissionCandidate candidate, CancellationToken cancellationToken) => throw new InvalidOperationException();
    }
}
