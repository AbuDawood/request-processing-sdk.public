using System.Collections.Concurrent;
using System.Text;
using RequestProcessing.Core.Workflow.Admissions;
using RequestProcessing.Core.Workflow.Capabilities;
using RequestProcessing.Core.Workflow.Data;
using RequestProcessing.Core.Workflow.Definitions;
using RequestProcessing.Core.Workflow.Ingress;
using RequestProcessing.Core.Workflow.Placement;
using RequestProcessing.Core.Workflow.Releases;
using RequestProcessing.Core.Workflow.UnitTests.Admissions;
using RequestProcessing.Core.Workflow.UnitTests.Releases;
using Xunit;
using static RequestProcessing.Core.Workflow.UnitTests.Capabilities.BindingExamples;

namespace RequestProcessing.Core.Workflow.UnitTests.Ingress;

/// <summary>Runs the real admission and release coordinators with per-host permissions and an observable directory.</summary>
internal sealed class IngressFixtures : IIngressAuthority, IAdmissionAuthority, ICaseAdmissionStore, IAdmissionReader,
    IReleaseReader, IConfiguredSelectionStore, IPlacementPolicy, IReplyAuthority<string>
{
    private readonly object gate = new();
    private readonly Dictionary<(CaseIdentity, string), AdmissionRecord> cases = [];
    private readonly Dictionary<(ReleaseScope, string, string), Guid> keys = [];
    private ConfiguredSelection? selection;

    /// <summary>Provides the neutral article control fields.</summary>
    internal static byte[] Start => """{"subject":"42","purpose":"review","key":"k"}"""u8.ToArray();
    /// <summary>Identifies the same article for inspection.</summary>
    internal static byte[] Case => """{"subject":"42","purpose":"review"}"""u8.ToArray();
    /// <summary>Encodes a public run query.</summary>
    /// <param name="id">Public run under test.</param>
    /// <returns>The UTF-8 query.</returns>
    internal static byte[] Run(Guid id) => Encoding.UTF8.GetBytes($"{{\"run\":\"{id:D}\"}}");
    /// <summary>Supplies independently mutable authenticated host facts.</summary>
    internal IngressIdentity Identity { get; set; } = new(new("test", "east"), "editor", "alice", "source", 7, "tenantA", "articles");
    /// <summary>Records all allowed actions independently of host authentication.</summary>
    internal HashSet<AdmissionAction> Allowed { get; set; } = [.. Enum.GetValues<AdmissionAction>()];
    /// <summary>Disables new selection while permitting historical inspection.</summary>
    internal bool Closed
    {
        get; set;
    }
    /// <summary>Models revocation or expiry of an existing permission.</summary>
    internal bool Revoked
    {
        get; set;
    }
    /// <summary>Controls expiry independently of durable directory revisions.</summary>
    internal DateTimeOffset ExpiresUtc { get; set; } = DateTimeOffset.MaxValue;
    /// <summary>Overrides the permission principal to simulate a misbound host service.</summary>
    internal string? GrantActor
    {
        get; set;
    }
    /// <summary>Simulates a host returning the wrong type of grant.</summary>
    internal AdmissionAction? Swap
    {
        get; set;
    }
    /// <summary>Controls the trust of incoming correlations.</summary>
    internal bool AllowCorrelation { get; set; } = true;
    /// <summary>Counts only observed calls through the directory, policy and authority ports.</summary>
    internal ConcurrentQueue<string> Calls { get; } = new();
    /// <summary>Retains the winning origin for each run, without durable persistence.</summary>
    internal Dictionary<Guid, StartOrigin> Winners { get; } = [];
    /// <summary>Exposes commit proposals for comparing retry and deployment evidence.</summary>
    internal ConcurrentQueue<AdmissionCandidate> Candidates { get; } = new();
    /// <summary>Controls asynchronous faults or barriers at a named phase.</summary>
    internal Func<string, Task> Pause { get; set; } = _ => Task.CompletedTask;
    /// <summary>Substitutes an intentionally misdirected reader response.</summary>
    internal AdmissionRecord? Substitute
    {
        get; set;
    }
    /// <summary>Supplies callback evidence independently of the calling principal.</summary>
    internal IReadOnlyList<ReplyAssociation<string>> History { get; set; } = [];
    /// <summary>Composes the trusted entry point.</summary>
    internal DurableCaseAdmission Client => new(this, this, this, key => new(key, this, this, TimeProvider.System), this);
    /// <summary>Identifies the two isolated tenant allocations.</summary>
    internal static IngressScopes Scopes => new([(new("test", "east"), "tenantA"), (new("test", "west"), "tenantB")]);
    /// <summary>Attaches optional instrumentation to the normal synthetic entry point.</summary>
    /// <param name="sink">Test observer.</param>
    /// <returns>The constrained request entry point.</returns>
    internal WorkflowIngress Open(Action<IngressObservation>? sink = null) => new(Client, this, Scopes, sink);

    /// <summary>Creates a configured service-free deployment for this scope.</summary>
    /// <param name="west">Selects the second tenant while keeping command coordinates equal.</param>
    /// <returns>A private scriptable host.</returns>
    internal static async Task<IngressFixtures> Create(bool west = false)
    {
        var host = new IngressFixtures();
        if (west)
        {
            host.Identity = host.Identity with
            {
                Scope = new("test", "west"),
                Tenant = "tenantB"
            };
        }
        await host.Activate();
        return host;
    }

    /// <summary>Changes only the configured selection for the current tenant.</summary>
    /// <returns>Completion after verifying an actual service-free activation.</returns>
    internal async Task Activate()
    {
        var key = new ReleaseRouteKey(Identity.Scope, "article", "review", "standard");
        var route = new DurableReleaseRoute(key, this, this, TimeProvider.System);
        var release = ArticleSources.Publish(new ReleaseCatalog(new WorkflowCompiler()), 1);
        var profile = new BindingProfile("empty", 1, key, []);
        var rule = new SelectionRule("rule", 1, key, release.Key, profile.Reference);
        var manifest = Validate(Plan(profile, rule, [], []));
        var pin = new DeploymentPin(release.Key, release.Plan.Digest, manifest.Reference, "provider", 1,
            new ExecutableRef("graph", "rev-A7", Service.Digest));
        selection = await route.ActivateConfiguredAsync(Guid.NewGuid(), new(null, 0), pin, manifest, "operator", "deploy");
    }

    /// <summary>Exercises the normal external submission path.</summary>
    /// <param name="correlation">Optional correlation header.</param>
    /// <param name="token">Cancels inspection or submission.</param>
    /// <returns>Authorized receipt.</returns>
    internal Task<AdmissionReceipt> Submit(string? correlation = null, CancellationToken token = default) =>
        Open().SubmitAsync(Start, WorkflowCaseTests.Input(), correlation == null ? null : [new("correlation", correlation)], token);

    /// <summary>Checks a stable denial at the public boundary.</summary>
    /// <param name="call">Operation expected to fail.</param>
    /// <param name="code">Expected safe failure classification.</param>
    /// <returns>Completion after checking the sanitized exception.</returns>
    internal static async Task Deny(Func<Task> call, string code = "admission-forbidden")
    {
        var error = await Assert.ThrowsAsync<ReleaseFailure>(call);
        Assert.Equal(code, error.Code);
        Assert.Null(error.InnerException);
    }

    private AdmissionAccess Grant(AdmissionAction action)
    {
        Calls.Enqueue(action.ToString());
        if (Revoked || DateTimeOffset.UtcNow >= ExpiresUtc || !Allowed.Contains(action))
        {
            throw new ReleaseFailure("admission-forbidden");
        }
        return new(Identity.Scope, Identity.Owner, GrantActor ?? Identity.Actor, Identity.Producer, Identity.Revision,
            Swap ?? action, Identity.Tenant, Identity.SubjectNamespace);
    }

    /// <summary>Supplies the current isolated host identity.</summary>
    /// <returns>Configured principal and upstream provenance.</returns>
    IngressIdentity IIngressAuthority.Authenticate() => Identity;
    /// <summary>Simulates the host's correlation trust policy.</summary>
    /// <param name="identity">Trusted subject or caller.</param>
    /// <param name="correlation">Bounded correlation.</param>
    /// <returns>Whether propagation is allowed.</returns>
    bool IIngressAuthority.AcceptCorrelation(IngressIdentity identity, string correlation) => AllowCorrelation;
    /// <summary>Rechecks permission before admission or recovery.</summary>
    /// <param name="identity">Trusted subject or caller.</param>
    /// <param name="purpose">Requested purpose.</param>
    /// <returns>The current submit grant.</returns>
    AdmissionAccess IAdmissionAuthority.AuthorizeSubmit(CaseIdentity identity, string purpose) => Grant(AdmissionAction.Submit);
    /// <summary>Checks inspection of the case and purpose.</summary>
    /// <param name="identity">Trusted subject or caller.</param>
    /// <param name="purpose">Requested purpose.</param>
    /// <returns>The current case grant.</returns>
    AdmissionAccess IAdmissionAuthority.AuthorizeCaseRead(CaseIdentity identity, string purpose) => Grant(AdmissionAction.ReadCase);
    /// <summary>Checks only the public run permission.</summary>
    /// <param name="runId">Public run locator.</param>
    /// <returns>The current run grant.</returns>
    AdmissionAccess IAdmissionAuthority.AuthorizeRun(Guid runId) => Grant(AdmissionAction.ReadRun);
    /// <summary>Checks the callback permission independently of admission.</summary>
    /// <param name="reference">Protected reply reference.</param>
    /// <returns>The current reply grant.</returns>
    AdmissionAccess IReplyAuthority<string>.AuthorizeReply(string reference) => Grant(AdmissionAction.Reply);

    /// <summary>Simulates closure of the editorial route.</summary>
    /// <param name="command">Stable submission.</param>
    /// <returns>The test deployment rule while active.</returns>
    AdmissionRoute IAdmissionAuthority.Select(AdmissionCommand command)
    {
        Calls.Enqueue("route");
        return Closed ? throw new ReleaseFailure("disabled") : new("article", "standard", 1);
    }

    /// <summary>Reads the scripted historical association set.</summary>
    /// <param name="grant">Current callback grant.</param>
    /// <param name="reference">Protected reply reference.</param>
    /// <param name="cancellationToken">Request cancellation, observed by the caller for delayed reads.</param>
    /// <returns>Zero, one or ambiguous matches.</returns>
    async Task<IReadOnlyList<ReplyAssociation<string>>> IReplyAuthority<string>.FindAsync(AdmissionAccess grant,
        string reference, CancellationToken cancellationToken)
    {
        Calls.Enqueue("history");
        await Pause("history");
        return History;
    }

    /// <summary>Returns scoped evidence or the scripted mismatched response.</summary>
    /// <param name="access">Current interaction grant.</param>
    /// <param name="identity">Trusted subject or caller.</param>
    /// <param name="purpose">Requested purpose.</param>
    /// <param name="cancellationToken">Request cancellation, observed by the caller for delayed reads.</param>
    /// <returns>One detached fixture record or absence.</returns>
    async Task<AdmissionRecord?> IAdmissionReader.FindAsync(AdmissionAccess access, CaseIdentity identity,
        string purpose, CancellationToken cancellationToken)
    {
        Calls.Enqueue("case");
        await Pause("case");
        lock (gate)
        {
            return Substitute ?? cases.GetValueOrDefault((identity, purpose));
        }
    }

    /// <summary>Returns scoped evidence or the scripted mismatched response.</summary>
    /// <param name="access">Current interaction grant.</param>
    /// <param name="runId">Public run locator.</param>
    /// <param name="cancellationToken">Request cancellation, observed by the caller for delayed reads.</param>
    /// <returns>One detached fixture record or absence.</returns>
    async Task<AdmissionRecord?> IAdmissionReader.FindAsync(AdmissionAccess access, Guid runId, CancellationToken cancellationToken)
    {
        Calls.Enqueue("run");
        await Pause("run");
        lock (gate)
        {
            return Substitute ?? cases.Values.SingleOrDefault(r => r.Receipt.RunId == runId && r.Identity.Scope == access.Scope);
        }
    }

    private AdmissionLookup Lookup(AdmissionAccess access, AdmissionCommand command)
    {
        if (access != Grant(AdmissionAction.Submit))
        {
            throw new ReleaseFailure("admission-forbidden");
        }
        var row = cases.GetValueOrDefault((command.Identity, command.Purpose));
        var key = (access.Scope, access.Producer, command.Key);
        var root = new WorkflowCase(command, row?.Binding, row);
        var receipt = root.Recover(keys.TryGetValue(key, out var run) ? run : null);
        if (receipt != null && keys.TryAdd(key, receipt.RunId))
        {
            Calls.Enqueue("alias");
        }
        return new(row?.Binding, receipt);
    }

    /// <summary>Reconciles command and case before preflight.</summary>
    /// <param name="access">Current interaction grant.</param>
    /// <param name="command">Stable submission.</param>
    /// <param name="cancellationToken">Request cancellation, observed by the caller for delayed reads.</param>
    /// <returns>The matching receipt or an empty lookup.</returns>
    async Task<AdmissionLookup> ICaseAdmissionStore.LookupAsync(AdmissionAccess access, AdmissionCommand command,
        CancellationToken cancellationToken)
    {
        Calls.Enqueue("lookup");
        await Pause("lookup");
        cancellationToken.ThrowIfCancellationRequested();
        lock (gate)
        {
            return Lookup(access, command);
        }
    }

    /// <summary>Serializes equivalent contenders and permits a fault after acceptance.</summary>
    /// <param name="access">Current interaction grant.</param>
    /// <param name="command">Stable submission.</param>
    /// <param name="candidate">Preflight and proposed origin.</param>
    /// <param name="cancellationToken">Request cancellation, observed by the caller for delayed reads.</param>
    /// <returns>The single winning receipt.</returns>
    async Task<AdmissionReceipt> ICaseAdmissionStore.CommitAsync(AdmissionAccess access, AdmissionCommand command,
        AdmissionCandidate candidate, CancellationToken cancellationToken)
    {
        Candidates.Enqueue(candidate);
        await Pause("commit");
        cancellationToken.ThrowIfCancellationRequested();
        AdmissionReceipt receipt;
        lock (gate)
        {
            if (Lookup(access, command).Receipt is { } existing)
            {
                return existing;
            }
            var row = new WorkflowCase(command, null, null).Admit(candidate, Guid.NewGuid(), DateTimeOffset.UtcNow);
            receipt = row.Receipt;
            cases.Add((command.Identity, command.Purpose), row);
            keys.Add((access.Scope, access.Producer, command.Key), receipt.RunId);
            Winners.Add(receipt.RunId, candidate.Origin);
        }
        await Pause("committed");
        return receipt;
    }

    /// <summary>Provides one exact synthetic placement.</summary>
    /// <param name="request">Placement coordinates.</param>
    /// <param name="cancellationToken">Request cancellation, observed by the caller for delayed reads.</param>
    /// <returns>The available group and revision.</returns>
    Task<IReadOnlyList<PlacementDecision>> IPlacementPolicy.MatchesAsync(PlacementRequest request, CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<PlacementDecision>>([new(new("group", 2), 1)]);

    /// <summary>Pauses preflight to allow changes to the grant.</summary>
    /// <param name="request">Placement coordinates.</param>
    /// <param name="placement">Selected group.</param>
    /// <param name="configurationDigest">Requested deployment digest.</param>
    /// <param name="bound">Whether a case binding exists.</param>
    /// <param name="cancellationToken">Request cancellation, observed by the caller for delayed reads.</param>
    /// <returns>The scripted eligibility revisions.</returns>
    async Task<PlacementEligibility> IPlacementPolicy.CheckAsync(PlacementRequest request, PlacementRef placement,
        string configurationDigest, bool bound, CancellationToken cancellationToken)
    {
        await Pause("policy");
        return new(1, 1);
    }

    /// <summary>Rejects unexpected unconfigured selection.</summary>
    /// <param name="route">Scoped test route.</param>
    /// <param name="proposal">Proposed change.</param>
    /// <param name="cancellationToken">Request cancellation, observed by the caller for delayed reads.</param>
    /// <returns>No unconfigured selection.</returns>
    Task<SelectionReceipt> IRouteSelectionStore.CommitAsync(ReleaseRouteKey route, SelectionReceipt proposal,
        CancellationToken cancellationToken) => throw new InvalidOperationException();

    /// <summary>Rejects unexpected selection inspection.</summary>
    /// <param name="route">Scoped test route.</param>
    /// <param name="cancellationToken">Request cancellation, observed by the caller for delayed reads.</param>
    /// <returns>No snapshot from this fixture.</returns>
    Task<SelectionSnapshot> IRouteSelectionStore.InspectAsync(ReleaseRouteKey route, CancellationToken cancellationToken) =>
        throw new InvalidOperationException();

    /// <summary>Accepts the configured service-free proposal.</summary>
    /// <param name="route">Scoped test route.</param>
    /// <param name="proposal">Proposed change.</param>
    /// <param name="cancellationToken">Request cancellation, observed by the caller for delayed reads.</param>
    /// <returns>The submitted configuration.</returns>
    Task<ConfiguredSelection> IConfiguredSelectionStore.CommitConfiguredAsync(ReleaseRouteKey route, ConfiguredSelection proposal,
        CancellationToken cancellationToken) => Task.FromResult(proposal);

    /// <summary>Reads the selection activated for this tenant.</summary>
    /// <param name="route">Scoped test route.</param>
    /// <param name="generation">Optional generation filter.</param>
    /// <param name="expected">Optional preflight guard.</param>
    /// <param name="cancellationToken">Request cancellation, observed by the caller for delayed reads.</param>
    /// <returns>The current configuration.</returns>
    Task<ConfiguredSelection> IConfiguredSelectionStore.ReadConfiguredAsync(ReleaseRouteKey route, long? generation,
        ConfigurationGuard? expected, CancellationToken cancellationToken) => Task.FromResult(selection!);

    /// <summary>Reconstructs the exact publication for activation checking.</summary>
    /// <param name="scope">Catalog being verified.</param>
    /// <param name="key">Release key.</param>
    /// <param name="digest">Expected release digest.</param>
    /// <param name="cancellationToken">Request cancellation, observed by the caller for delayed reads.</param>
    /// <returns>Verified synthetic release.</returns>
    Task<VerifiedRelease> IReleaseReader.ReadAsync(ReleaseScope scope, ReleaseKey key, string digest,
        CancellationToken cancellationToken)
    {
        var source = ArticleSources.Article(key.Version, key.Version);
        var plan = new WorkflowCompiler().Compile(source, "json").Plan!;
        Assert.Equal(plan.Digest, digest);
        return Task.FromResult(new VerifiedRelease(new(scope, key, digest, plan.MachineId, plan.MachineVersion,
            plan.MachineDigest, 1, "", source, "json", "", "operator", "select", DateTimeOffset.UnixEpoch), plan));
    }
}
