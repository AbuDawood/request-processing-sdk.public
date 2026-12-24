using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text;
using RequestProcessing.Core.Workflow.Capabilities;
using RequestProcessing.Core.Workflow.Definitions;
using RequestProcessing.Core.Workflow.HumanTasks;
using RequestProcessing.Core.Workflow.Releases;
using RequestProcessing.Core.Workflow.Timers;
using RequestProcessing.Core.Workflow.UnitTests.Capabilities;
using Xunit;

namespace RequestProcessing.Core.Workflow.UnitTests.Releases;

/// <summary>Exercises neutral authoring decisions with a private registry and no execution or activation service.</summary>
public sealed class ReleaseAuthoringTests
{
    private static readonly ReleaseScope Scope = new("test", "portal");
    private static readonly ReleaseKey Article = new("editorial.article", 1);
    private static readonly ReleaseKey Timed = new("example.timed-review", 3);
    private static readonly ExecutableRef Executable = new("native", "version-A", new string('e', 64));

    /// <summary>Separates incomplete edits, graph preview, installation readiness and immutable publication.</summary>
    /// <param name="format">Source syntax of the retained article.</param>
    /// <returns>Completion after replaying the exact reviewed publication.</returns>
    [Theory]
    [InlineData("yaml")]
    [InlineData("json")]
    public async Task EditAndReviewAreIndependentOfInstallation(string format)
    {
        var host = new Host();
        var editor = host.Editor;
        var incomplete = Edit(Article, "{", format);
        var first = await editor.SaveAsync(incomplete);
        Assert.Equal(first, await editor.SaveAsync(incomplete));
        Assert.Equal(1, first.Revision);
        Assert.Equal(TimeSpan.Zero, first.AtUtc.Offset);
        var invalid = await editor.PreviewAsync(Scope, Article, "editor");
        Assert.False(invalid.CanSimulate);
        Assert.NotEmpty(invalid.Diagnostics);
        Assert.Empty(invalid.Edges);
        Assert.Null(invalid.ReviewDigest);
        await Failure("review-mismatch", () => editor.PublishReviewedAsync(Scope, Article, 1, "unknown", Guid.NewGuid(), "editor", "test"));

        var source = ArticleSources.Example("publication", format);
        var next = await editor.SaveAsync(Edit(Article, source, format, 1));
        Assert.Equal(2, next.Revision);
        Assert.Equal(first, await editor.ReadAsync(Scope, Article, "editor", 1));
        Assert.Equal(next, await editor.ReadAsync(Scope, Article, "editor"));
        var linked = await editor.PreviewAsync(Scope, Article, "editor");
        Assert.True(linked.CanSimulate);
        Assert.Empty(linked.Diagnostics);
        Assert.Null(linked.ReviewDigest);
        Assert.Null(linked.Deployment);
        Assert.Equal("draft", linked.Graph!.Start);
        Assert.Contains(new PreviewEdge("review", "accept", "published", "/machine/states/review/when/accept"), linked.Edges);
        Assert.Null(await editor.StatusAsync(Scope, Article, "editor"));

        var install = ArticleInstallation();
        var pin = install.Deployment;
        foreach (var bad in new[]
        {
            pin with { Target = null! },
            pin with { Manifest = null! },
            pin with { Executable = null! },
            pin with { Target = new(Article.Id, 2) },
            pin with { ReleaseDigest = new string('a', 64) },
            pin with { Manifest = pin.Manifest with { Scope = new("test", "other") } },
            pin with { Manifest = pin.Manifest with { Id = "" } },
            pin with { Manifest = pin.Manifest with { Version = 0 } },
            pin with { Manifest = pin.Manifest with { Digest = "" } }
        })
        {
            host.Installation = new(bad, null);
            Assert.Null((await editor.PreviewAsync(Scope, Article, "editor")).ReviewDigest);
        }
        host.Installation = install;
        var ready = await editor.PreviewAsync(Scope, Article, "editor");
        Assert.Matches("^[0-9a-f]{64}$", ready.ReviewDigest!);
        Assert.Null(host.Published);
        var change = Guid.NewGuid();
        Task<ReleaseArtifact> Publish() =>
            editor.PublishReviewedAsync(Scope, Article, 2, ready.ReviewDigest!, change, "editor", "reviewed");
        var published = await Publish();
        Assert.Equal(source, published.Source);
        Assert.Equal(next.SourceDigest, published.SourceDigest);
        Assert.Equal(ready.Graph!.Digest, published.Digest);
        Assert.Equal("editor", published.Publisher);
        Assert.Equal("reviewed", published.Reason);
        host.Installation = null;
        Assert.Equal(published, await Publish());
        await Failure("change-conflict", () => editor.PublishReviewedAsync(Scope, Article, 2,
            ready.ReviewDigest!, change, "editor", "changed"));
        await Failure("change-conflict", () => editor.PublishReviewedAsync(Scope, Article, 2,
            new string('a', 64), change, "editor", "reviewed"));
        host.Revoked = "publish";
        await Failure("forbidden", Publish);
    }

    /// <summary>Refuses non-UTF-8 strings, an excessive byte count and a release key belonging to another graph.</summary>
    /// <returns>Completion after rejected commands have been excluded from draft history.</returns>
    [Fact]
    public async Task MalformedSourceAndWrongKeyCannotBecomeReviewedDrafts()
    {
        var editor = new Host().Editor;
        await Failure("invalid-draft", () => editor.SaveAsync(Edit(Article, "\ud800")));
        await Failure("invalid-draft", () => editor.SaveAsync(Edit(Article, new string('\u00e9', 524289))));
        await Failure("invalid-draft", () => editor.SaveAsync(Edit(Article, "{}", "toml")));
        Assert.Null(await editor.ReadAsync(Scope, Article, "editor"));
        var wrong = Edit(Article, ArticleSources.Article(1, 2));
        await editor.SaveAsync(wrong);
        await Failure("change-conflict", () => editor.SaveAsync(wrong with { Source = ArticleSources.Article(1, 1) }));
        await Failure("draft-key-mismatch", () => editor.PreviewAsync(Scope, Article, "editor"));
    }

    /// <summary>Changes source bytes, edit number and executable independently while preserving the same linked machine.</summary>
    /// <returns>Completion after lock-time verification rejects a changed draft or installation.</returns>
    [Fact]
    public async Task EarlierReviewCannotAuthorizeAReplacement()
    {
        var installed = ArticleInstallation();
        var host = new Host { Installation = installed };
        var editor = host.Editor;
        var source = ArticleSources.Example("publication", "json");
        await editor.SaveAsync(Edit(Article, source));
        var first = await editor.PreviewAsync(Scope, Article, "editor");
        await editor.SaveAsync(Edit(Article, source + "\n", revision: 1));
        var second = await editor.PreviewAsync(Scope, Article, "editor");
        Assert.Equal(first.Graph!.Digest, second.Graph!.Digest);
        Assert.NotEqual(first.ReviewDigest, second.ReviewDigest);
        Assert.NotEqual(first.Draft.SourceDigest, second.Draft.SourceDigest);
        Task<ReleaseArtifact> Publish(long revision, ReleasePreview preview) =>
            editor.PublishReviewedAsync(Scope, Article, revision, preview.ReviewDigest!, Guid.NewGuid(), "editor", "issue");
        await Failure("review-mismatch", () => Publish(1, first));
        await Failure("review-mismatch", () => Publish(2, first));
        var replacement = installed with
        {
            Deployment = installed.Deployment with
            {
                Executable = new("native", "version-B", Executable.Digest)
            }
        };
        host.Installation = replacement;
        await Failure("review-mismatch", () => Publish(2, second));
        host.Installation = installed;
        host.AtCommit = replacement;
        await Failure("review-mismatch", () => Publish(2, second));
        Assert.Null(host.Published);
    }

    /// <summary>Checks source-backed timed edges, exact active dependencies and selected profile publication.</summary>
    /// <returns>Completion after restoring the reviewed installation and verifying its artifact.</returns>
    [Fact]
    public async Task OnlyTheSelectedTimedDependenciesCanPublish()
    {
        var original = TimedInstallation();
        var host = new Host { Installation = original };
        var editor = host.Editor;
        await editor.SaveAsync(Edit(Timed, ArticleSources.Example("review", "yaml"), "yaml"));
        var preview = await editor.PreviewAsync(Scope, Timed, "editor");
        Assert.Empty(preview.Diagnostics);
        Assert.NotNull(preview.ReviewDigest);
        Assert.Equal(original.Deployment, preview.Timed!.Deployment);
        Assert.Equal(Timed, preview.Timed.Manifest.Target);
        Assert.Equal("routing", preview.Graph!.Start);
        Assert.Equal(4, preview.Timed.Task.Bindings.Links.Count);
        var timer = Assert.Single(preview.Timed.Task.Timers).Value;
        var anchor = DateTimeOffset.UnixEpoch.AddDays(42);
        Assert.Equal(anchor.AddHours(24), timer.Due(anchor));
        Assert.Contains(new PreviewEdge("primary", "deadline", "transferring", "/machine/states/primary/timers/deadline"), preview.Edges);
        Assert.DoesNotContain(preview.Edges, x => x.Input == "reminder");
        Assert.Contains(new PreviewEdge("primary", "ownerCancelled", "cancelled", "/machine/interrupts/1/when/ownerCancelled"), preview.Edges);
        var command = Guid.NewGuid();
        Task<ReleaseArtifact> Publish() =>
            editor.PublishReviewedAsync(Scope, Timed, 1, preview.ReviewDigest!, command, "editor", "release");
        host.Installation = original with
        {
            Deployment = original.Deployment with
            {
                ProviderVersion = 0
            }
        };
        var invalidPin = await editor.PreviewAsync(Scope, Timed, "editor");
        Assert.True(invalidPin.CanSimulate);
        Assert.Null(invalidPin.Deployment);
        Assert.Null(invalidPin.Timed!.Deployment);
        Assert.Null(invalidPin.ReviewDigest);
        await Failure("review-mismatch", Publish);
        var dependencies = original.Timing!;
        foreach (var changed in new[]
        {
            original with { Timing = dependencies with { Owner = "another-owner" } },
            original with { Timing = dependencies with { Producer = "another-producer" } },
            TimedInstallation('d')
        })
        {
            host.Installation = changed;
            var newer = await editor.PreviewAsync(Scope, Timed, "editor");
            Assert.NotNull(newer.ReviewDigest);
            Assert.NotEqual(preview.ReviewDigest, newer.ReviewDigest);
            await Failure("review-mismatch", () => Publish());
        }
        var disabled = dependencies.Policy with
        {
            Enabled = ["approve", "reject"]
        };
        host.Installation = original with
        {
            Timing = dependencies with
            {
                Policy = disabled
            }
        };
        var prohibited = await editor.PreviewAsync(Scope, Timed, "editor");
        Assert.NotEmpty(prohibited.Diagnostics);
        Assert.Null(prohibited.ReviewDigest);
        await Failure("review-mismatch", () => Publish());
        host.Installation = original with
        {
            Timing = dependencies with
            {
                Registry = new(Scope, [])
            }
        };
        var missing = await editor.PreviewAsync(Scope, Timed, "editor");
        Assert.False(missing.CanSimulate);
        var diagnostic = Assert.Single(missing.Diagnostics);
        Assert.Equal("missing-binding", diagnostic.Code);
        Assert.StartsWith("/releases/3/bind", diagnostic.Path);
        await Failure("review-mismatch", () => Publish());
        Assert.Null(host.Published);
        host.Installation = original;
        var artifact = await Publish();
        Assert.Equal(3, artifact.Reader);
        Assert.Equal(preview.Graph.Digest, preview.Timed.Verify(artifact).Graph.Digest);
        host.Installation = null;
        Assert.Equal(artifact, await Publish());
    }

    /// <summary>Locates invalid binding, policy, deadline and outcome declarations in the selected release.</summary>
    /// <param name="field">Text to change in the synthetic fixture.</param>
    /// <param name="replacement">Unauthorized replacement or missing outcome.</param>
    /// <param name="code">Expected stable diagnostic.</param>
    /// <param name="path">Expected source pointer or offending subtree.</param>
    /// <returns>Completion after publication has been withheld.</returns>
    [Theory]
    [InlineData("example.transfer-overdue@2", "example.another@2", "contract-mismatch", "/releases/3/bind/escalate")]
    [InlineData("example.example-admins@1", "example.other@1", "policy-violation", "/releases/3/with/route/poolPolicy")]
    [InlineData("PT24H", "PT96H", "policy-violation", "/releases/3/timers/deadline/elapsed")]
    [InlineData("PT24H", "PT0H", "invalid-shape", "/releases/3/timers/deadline/elapsed")]
    [InlineData("roundStartedAt", "assignedAt", "invalid-timer", "/releases/3/timers/deadline")]
    [InlineData("transferDeferred", "unknownOutcome", "missing-outcome", "/machine/states/transferring")]
    [InlineData("transferApplied", "unsupported", "invalid-transition", "/machine/states/transferring/when/unsupported")]
    public async Task RejectedDraftCannotReceiveReviewDigest(string field, string replacement, string code, string path)
    {
        var host = new Host { Installation = TimedInstallation() };
        var source = ArticleSources.Example("review", "json").Replace(field, replacement);
        await host.Editor.SaveAsync(Edit(Timed, source));
        var preview = await host.Editor.PreviewAsync(Scope, Timed, "editor");
        Assert.False(preview.CanSimulate);
        Assert.Null(preview.ReviewDigest);
        Assert.Contains(preview.Diagnostics, error =>
            error.Code == code && error.Path == path && error.Line > 0 && error.Column > 0);
        Assert.Null(host.Published);
    }

    /// <summary>Verifies current grants on every operation, including replays and historical reads.</summary>
    /// <returns>Completion after each access path refuses independently revoked authority.</returns>
    [Fact]
    public async Task EachOperationRequiresItsOwnCurrentGrant()
    {
        var host = new Host { Installation = ArticleInstallation() };
        var editor = host.Editor;
        var draft = Edit(Article, ArticleSources.Article(1, 1));
        await editor.SaveAsync(draft);
        var preview = await editor.PreviewAsync(Scope, Article, "editor");
        var change = new LifecycleChange(Scope, Article, Guid.NewGuid(), "Retired", preview.Graph!.Digest, "editor", "drained", null);
        var archive = change with
        {
            Stage = "Archived",
            Coverage = new(new string('b', 64), 1, DateTimeOffset.MaxValue, true, true, true)
        };
        host.Revoked = "save";
        await Failure("forbidden", () => editor.SaveAsync(draft));
        host.Revoked = "read";
        await Failure("forbidden", () => editor.ReadAsync(Scope, Article, "editor", 1));
        await Failure("forbidden", () => editor.StatusAsync(Scope, Article, "editor"));
        host.Revoked = "review";
        await Failure("forbidden", () => editor.PreviewAsync(Scope, Article, "editor"));
        host.Revoked = "publish";
        await Failure("forbidden", () => editor.PublishReviewedAsync(Scope, Article, 1, preview.ReviewDigest!, Guid.NewGuid(), "editor", "retry"));
        host.Revoked = "retire";
        await Failure("forbidden", () => editor.ChangeAsync(change));
        host.Revoked = "archive";
        await Failure("forbidden", () => editor.ChangeAsync(archive));
        await Failure("forbidden", () => editor.ReadAsync(new("test", "elsewhere"), Article, "editor"));
        await Failure("forbidden", () => editor.ReadAsync(Scope, Article, "other"));
        await Failure("invalid-lifecycle", () => editor.ChangeAsync(change with { Coverage = archive.Coverage }));
        await Failure("invalid-lifecycle", () => editor.ChangeAsync(archive with { Coverage = null }));
        await Failure("invalid-lifecycle", () => editor.ChangeAsync(change with { Stage = "Published" }));
        await Failure("invalid-lifecycle", () => editor.ChangeAsync(change with { PlanDigest = "unknown" }));
        await Failure("invalid-change", () => editor.ChangeAsync(change with { Reason = " " }));
        Assert.Null(host.Published);
    }

    private static async Task Failure(string code, Func<Task> operation) =>
        Assert.Equal(code, (await Assert.ThrowsAsync<ReleaseFailure>(operation)).Code);

    private static DraftEdit Edit(ReleaseKey key, string source, string format = "json", long revision = 0) =>
        new(Scope, key, revision, Guid.NewGuid(), format, source, "editor", "draft");

    private static ReviewInstallation ArticleInstallation()
    {
        var graph = new WorkflowCompiler().Compile(ArticleSources.Article(1, 1), "json").Plan!;
        return new(new(Article, graph.Digest, new(Scope, "host", 1, new string('f', 64)), "native", 1, Executable), null);
    }

    private static ReviewInstallation TimedInstallation(char digest = 'c')
    {
        CapabilityRef Pin(string name, int version = 1) => new(name, version, new string(digest, 64));
        var route = new ReleaseRouteKey(Scope, Timed.Id, "review", "standard");
        var pool = Pin("example.example-admins");
        List<SlotApproval> approvals = [];
        void Slot(string slot, string name, string mode, params string[] outcomes)
        {
            var contract = new ServiceContract("review." + slot, 2, mode, BindingExamples.Contract().Input,
                outcomes.ToDictionary(x => x, _ => BindingExamples.Result()));
            approvals.Add(new(contract, new(slot, Pin(name, 2), slot == "route" ? [new("poolPolicy", pool)] : [])));
        }
        Slot("route", "example.route-example", "entry", "primaryAssigned", "fallbackAssigned");
        Slot("access", "example.authorize-example", "authorize", "allowed", "denied", "unavailable");
        Slot("decide", "example-owner.decide-example", "interactive", "ownerApproved", "ownerRejected", "ownerReturned");
        Slot("escalate", "example.transfer-overdue", "background", "transferDeferred", "transferApplied", "transferSuperseded");
        var profile = new BindingProfile("review", 1, route, approvals);
        var selection = new SelectionRule("review", 1, route, Timed, profile.Reference);
        var bindings = BindingExamples.Plan(profile, selection, approvals.ToDictionary(x => x.Allowed.Slot, x => x.Contract),
            approvals.Select(x => x.Allowed));
        var services = approvals.Select(x => ServiceBinding.For<object>(x.Allowed.Binding, x.Contract)).ToArray();
        var manifest = BindingExamples.Validate(bindings, services);
        var rules = new[] { "routing", "primary", "transferring", "deferred", "fallback" };
        var inbound = rules.Select(x => new FactRule(x, "assignmentChanged", Pin("assignment"), FactKind.Reassignment))
            .Concat(rules.Append("correction").Select(x => new FactRule(x, "ownerCancelled", Pin("owner"), FactKind.Cancellation)))
            .Append(new FactRule("correction", "ownerResubmitted", Pin("owner"), FactKind.External));
        var timer = new WorkflowTimer("deadline", "roundStartedAt", "escalate", "transferring", TimeSpan.FromHours(24));
        var policy = new TaskPolicy(manifest.Reference, [new("primaryAssigned", "User"), new("fallbackAssigned", "CandidatePool")],
            [new("approve", "ownerApproved"), new("reject", "ownerRejected"), new("return", "ownerReturned")],
            ["approve", "reject", "return"], inbound.ToImmutableArray(), pool)
        {
            Timing = new([timer], 300, true)
        };
        var registry = new ServiceRegistry(Scope, services);
        Assert.Empty(TaskSimulationPlan.Prepare(ArticleSources.Example("review", "json"), "json", bindings, policy, registry, out var plan));
        var pin = new DeploymentPin(Timed, plan!.Digest, manifest.Reference, "native", 1, Executable);
        return new(pin, new(bindings, policy, registry, "owner", "source"));
    }

    private sealed class Host : IAuthoringAuthority, IReleaseAuthoringStore
    {
        private readonly List<DraftRecord> _history = [];
        private DraftReview? _receipt;

        /// <summary>Creates a coordinator over this fixture without changing its stored history.</summary>
        internal ReleaseAuthoring Editor => new(this, this, TimeProvider.System);

        /// <summary>Provides independently replaceable host metadata.</summary>
        internal ReviewInstallation? Installation
        {
            get; set;
        }

        /// <summary>Supplies a different installation solely at the atomic publication check.</summary>
        internal ReviewInstallation? AtCommit
        {
            get; set;
        }

        /// <summary>Denies exactly one named operation.</summary>
        internal string? Revoked
        {
            get; set;
        }

        /// <summary>Retains the first accepted artifact.</summary>
        internal ReleaseArtifact? Published
        {
            get; private set;
        }

        /// <summary>Authenticates the synthetic principal and the active operation.</summary>
        /// <param name="scope">Requested test partition.</param>
        /// <param name="key">Requested release.</param>
        /// <param name="action">Requested privilege.</param>
        /// <param name="actor">Test principal.</param>
        public void Demand(ReleaseScope scope, ReleaseKey key, string action, string actor)
        {
            if (action == Revoked || scope != Scope || actor != "editor")
            {
                throw new ReleaseFailure("forbidden");
            }
        }

        /// <summary>Returns the current synthetic host registration.</summary>
        /// <param name="scope">Test scope.</param>
        /// <param name="key">Test key.</param>
        /// <returns>The configured policy or null before installation.</returns>
        public ReviewInstallation? Resolve(ReleaseScope scope, ReleaseKey key) => Installation;

        /// <summary>Declines all archive evidence in a host without placement coverage.</summary>
        /// <param name="scope">Test scope.</param>
        /// <param name="key">Test key.</param>
        /// <param name="digest">Expected release plan.</param>
        /// <param name="coverage">Submitted report.</param>
        /// <param name="now">Trusted verification time.</param>
        /// <returns>False for every report.</returns>
        public bool VerifyArchive(ReleaseScope scope, ReleaseKey key, string digest, ArchiveCoverage coverage, DateTimeOffset now) => false;

        /// <summary>Retains the accepted source bytes for the single draft under test.</summary>
        /// <param name="edit">Complete source revision.</param>
        /// <param name="cancellationToken">Unused local cancellation.</param>
        /// <returns>Original edit or newly accepted receipt.</returns>
        public Task<DraftRecord> SaveAsync(DraftEdit edit, CancellationToken cancellationToken)
        {
            var row = _history.SingleOrDefault(x => x.Edit.ChangeId == edit.ChangeId);
            if (row == null)
            {
                row = new(edit, _history.Count + 1, Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(edit.Source))),
                    DateTimeOffset.UtcNow);
                _history.Add(row);
            }
            return Task.FromResult(row);
        }

        /// <summary>Retrieves the original proof for one exact edit.</summary>
        /// <param name="scope">Test scope.</param>
        /// <param name="key">Test key.</param>
        /// <param name="revision">Requested revision or latest.</param>
        /// <param name="cancellationToken">Unused local cancellation.</param>
        /// <returns>One matching row, or null.</returns>
        public Task<DraftRecord?> ReadAsync(ReleaseScope scope, ReleaseKey key, long? revision, CancellationToken cancellationToken) =>
            Task.FromResult(_history.LastOrDefault(x => x.Edit.Scope == scope && x.Edit.Key == key &&
                (revision == null || revision == x.Revision)));

        /// <summary>Rechecks the current revision against independent metadata at claim time.</summary>
        /// <param name="review">Requested publication.</param>
        /// <param name="create">Candidate factory for an unpublished review.</param>
        /// <param name="cancellationToken">Unused local cancellation.</param>
        /// <returns>First verified claim.</returns>
        public Task<ReleaseArtifact> PublishAsync(DraftReview review, Func<ReleaseArtifact> create, CancellationToken cancellationToken)
        {
            if (_receipt?.ChangeId == review.ChangeId)
            {
                return _receipt == review ? Task.FromResult(Published!) : throw new ReleaseFailure("change-conflict");
            }
            var candidate = create();
            ReleaseAuthoring.VerifyReview(_history[^1], review, candidate, AtCommit ?? Installation);
            if (Published != null)
            {
                throw new ReleaseFailure("release-conflict");
            }
            _receipt = review;
            Published = candidate;
            return Task.FromResult(candidate);
        }

        /// <summary>Fails if an unauthorized lifecycle operation reaches storage.</summary>
        /// <param name="change">Attempted change.</param>
        /// <param name="cancellationToken">Unused local cancellation.</param>
        /// <returns>No receipt should be produced.</returns>
        public Task<ReleaseDisposition> ChangeAsync(LifecycleChange change, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("Lifecycle demand was bypassed.");

        /// <summary>Exposes the lack of status for an unpublished draft.</summary>
        /// <param name="scope">Test scope.</param>
        /// <param name="key">Test key.</param>
        /// <param name="cancellationToken">Unused local cancellation.</param>
        /// <returns>Null before publication.</returns>
        public Task<ReleaseDisposition?> StatusAsync(ReleaseScope scope, ReleaseKey key, CancellationToken cancellationToken) =>
            Task.FromResult<ReleaseDisposition?>(null);
    }
}
