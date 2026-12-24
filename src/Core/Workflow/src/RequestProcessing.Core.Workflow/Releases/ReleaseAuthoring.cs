using System.Security.Cryptography;
using System.Text;
using RequestProcessing.Core.Workflow.Definitions;

namespace RequestProcessing.Core.Workflow.Releases;

/// <summary>Coordinates trusted edits and approval of a scoped release without activating a route.</summary>
/// <param name="store">Catalog implementation with atomic edit and lifecycle checks.</param>
/// <param name="authority">Server-owned grants, independent deployment and current coverage verifier.</param>
/// <param name="clock">Trusted UTC clock for publication provenance.</param>
public sealed class ReleaseAuthoring(IReleaseAuthoringStore store, IAuthoringAuthority authority, TimeProvider clock)
{
    /// <summary>Appends a complete draft, even when the text is unfinished. Copy by saving under a fresh key at edit zero.</summary>
    /// <param name="edit">Trusted edit identity, expected revision and source up to one MiB in UTF-8.</param>
    /// <param name="cancellationToken">Cancels the save.</param>
    /// <returns>The committed replacement or the first receipt on replay.</returns>
    public async Task<DraftRecord> SaveAsync(DraftEdit edit, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(edit);
        Demand(edit.Scope, edit.Key, "save", edit.Actor);
        ValidateCommand(edit.ChangeId, edit.Reason);
        if (edit.Format is not ("json" or "yaml") || edit.Source == null || edit.ExpectedRevision is < 0 or long.MaxValue ||
            !ValidSource(edit.Source))
        {
            throw new ReleaseFailure("invalid-draft");
        }
        var saved = await store.SaveAsync(edit, cancellationToken);
        if (saved.Edit != edit)
        {
            throw new ReleaseFailure("change-conflict");
        }
        VerifyEdit(saved);
        return saved;
    }

    /// <summary>Retrieves the original text of a saved edit under current read authority.</summary>
    /// <param name="scope">Trusted catalog.</param>
    /// <param name="key">Exact release version.</param>
    /// <param name="actor">Authenticated reader.</param>
    /// <param name="revision">Positive edit number, or null for the latest edit.</param>
    /// <param name="cancellationToken">Cancels the query.</param>
    /// <returns>The verified stored edit, or null when absent.</returns>
    public Task<DraftRecord?> ReadAsync(ReleaseScope scope, ReleaseKey key, string actor,
        long? revision = null, CancellationToken cancellationToken = default)
    {
        Demand(scope, key, "read", actor);
        return LoadAsync(scope, key, revision, cancellationToken);
    }

    /// <summary>Links a saved revision and checks current installation readiness without publication or execution.</summary>
    /// <param name="scope">Trusted catalog.</param>
    /// <param name="key">Exact release version.</param>
    /// <param name="actor">Authenticated reviewer.</param>
    /// <param name="revision">Positive historical edit number, or null for the latest edit.</param>
    /// <param name="cancellationToken">Cancels the query.</param>
    /// <returns>Linked source evidence, or diagnostics for the proposed source.</returns>
    public async Task<ReleasePreview> PreviewAsync(ReleaseScope scope, ReleaseKey key, string actor,
        long? revision = null, CancellationToken cancellationToken = default)
    {
        Demand(scope, key, "review", actor);
        var draft = await LoadAsync(scope, key, revision, cancellationToken) ?? throw new ReleaseFailure("missing-draft");
        return ReleasePreview.Compile(draft, authority.Resolve(scope, key));
    }

    /// <summary>Revalidates a reviewed revision before claiming both immutable keys. Never changes the active route.</summary>
    /// <param name="scope">Trusted catalog.</param>
    /// <param name="key">Exact reviewed release version.</param>
    /// <param name="revision">Positive edit number explicitly reviewed.</param>
    /// <param name="reviewDigest">Expected fingerprint from the reviewed preview.</param>
    /// <param name="changeId">Stable command identifier, reused on retry.</param>
    /// <param name="actor">Authenticated publisher.</param>
    /// <param name="reason">Justification retained with the publication.</param>
    /// <param name="cancellationToken">Cancels publication before commit.</param>
    /// <returns>The original release artifact including its first publisher and UTC time.</returns>
    public async Task<ReleaseArtifact> PublishReviewedAsync(ReleaseScope scope, ReleaseKey key, long revision,
        string reviewDigest, Guid changeId, string actor, string reason, CancellationToken cancellationToken = default)
    {
        Demand(scope, key, "publish", actor);
        ValidateCommand(changeId, reason);
        var draft = await LoadAsync(scope, key, revision, cancellationToken) ?? throw new ReleaseFailure("missing-draft");
        var review = new DraftReview(scope, key, revision, changeId, draft.SourceDigest, reviewDigest, actor, reason);
        ReleaseArtifact? candidate = null;
        ReleaseArtifact Create()
        {
            var preview = ReleasePreview.Compile(draft, authority.Resolve(scope, key));
            if (preview.ReviewDigest == null || preview.ReviewDigest != reviewDigest)
            {
                throw new ReleaseFailure("review-mismatch");
            }
            return candidate = Artifact(preview, actor, reason, clock.GetUtcNow().ToUniversalTime());
        }

        var winner = await store.PublishAsync(review, Create, cancellationToken);
        if (winner.Scope != scope || winner.Key != key || winner.Publisher != actor || winner.Reason != reason ||
            winner.AtUtc.Offset != TimeSpan.Zero || winner.Source != draft.Edit.Source || winner.Format != draft.Edit.Format ||
            winner.SourceDigest != draft.SourceDigest || candidate != null && winner != candidate with
            {
                AtUtc = winner.AtUtc
            })
        {
            throw new ReleaseFailure("release-conflict");
        }
        if (candidate == null)
        {
            VerifyReceipt(winner);
        }
        return winner;
    }

    private static void VerifyReceipt(ReleaseArtifact artifact)
    {
        if (artifact.Reader == 1)
        {
            artifact.Verify(new WorkflowCompiler(), artifact.Scope, artifact.Key);
            return;
        }
        // Confirm the original machine identity without substituting today's timed policy or starting a worker.
        var document = new WorkflowDocumentReader().Read(artifact.Source, artifact.Format);
        var machine = document.GetProperty("machine");
        if (artifact.Reader != 3 || machine.GetProperty("id").GetString() != artifact.MachineId ||
            machine.GetProperty("version").GetInt32() != artifact.MachineVersion ||
            ReleaseDigest.Compute(document).Machine != artifact.MachineDigest)
        {
            throw new ReleaseFailure("corrupt-artifact");
        }
    }

    /// <summary>Checks trusted pins and stored source again inside a publication transaction. Performs no I/O.</summary>
    /// <param name="draft">Latest locked draft revision.</param>
    /// <param name="review">Exact command and reviewed identities.</param>
    /// <param name="candidate">Proposed artifact and its authenticated provenance.</param>
    /// <param name="installation">Current installation resolved independently by the host.</param>
    /// <exception cref="ReleaseFailure">The draft, release, executable or review evidence no longer agrees.</exception>
    public static void VerifyReview(DraftRecord draft, DraftReview review, ReleaseArtifact candidate,
        ReviewInstallation? installation)
    {
        VerifyEdit(draft);
        var preview = ReleasePreview.Compile(draft, installation);
        if (review.Scope != draft.Edit.Scope || review.Key != draft.Edit.Key || review.Revision != draft.Revision ||
            review.SourceDigest != draft.SourceDigest || preview.ReviewDigest == null || review.ReviewDigest != preview.ReviewDigest ||
            candidate.AtUtc.Offset != TimeSpan.Zero || candidate != Artifact(preview, review.Publisher,
                review.Reason, candidate.AtUtc))
        {
            throw new ReleaseFailure("review-mismatch");
        }
    }

    /// <summary>Retires an unselected version or archives a drained retirement under current coverage authority.</summary>
    /// <param name="change">Audited command identifying the exact release plan.</param>
    /// <param name="cancellationToken">Cancels the change before commit.</param>
    /// <returns>The committed disposition, including the original result on replay.</returns>
    public Task<ReleaseDisposition> ChangeAsync(LifecycleChange change, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(change);
        var action = change.Stage switch
        {
            "Retired" when change.Coverage == null => "retire",
            "Archived" when change.Coverage != null => "archive",
            _ => throw new ReleaseFailure("invalid-lifecycle")
        };
        Demand(change.Scope, change.Key, action, change.Actor);
        ValidateCommand(change.ChangeId, change.Reason);
        if (change.PlanDigest is not { Length: 64 } || !change.PlanDigest.All(char.IsAsciiHexDigitLower))
        {
            throw new ReleaseFailure("invalid-lifecycle");
        }
        return store.ChangeAsync(change, cancellationToken);
    }

    /// <summary>Reads publication state independently of any active selection.</summary>
    /// <param name="scope">Trusted catalog.</param>
    /// <param name="key">Exact publication key.</param>
    /// <param name="actor">Authenticated reader.</param>
    /// <param name="cancellationToken">Cancels the query.</param>
    /// <returns>The current disposition or null before publication.</returns>
    public Task<ReleaseDisposition?> StatusAsync(ReleaseScope scope, ReleaseKey key, string actor,
        CancellationToken cancellationToken = default)
    {
        Demand(scope, key, "read", actor);
        return store.StatusAsync(scope, key, cancellationToken);
    }

    private static ReleaseArtifact Artifact(ReleasePreview preview, string actor, string reason, DateTimeOffset atUtc) =>
        preview.Timed != null ? TimedPublication.Create(preview.Timed, actor, reason, atUtc) :
            ReleaseArtifact.Create(preview.Draft.Edit.Scope, preview.Graph!, preview.Draft.Edit.Source,
                preview.Draft.Edit.Format, actor, reason, atUtc);

    private void Demand(ReleaseScope scope, ReleaseKey key, string action, string actor)
    {
        ArgumentNullException.ThrowIfNull(scope);
        ReleaseScope.Validate(key);
        if (string.IsNullOrWhiteSpace(actor) || actor.Length > 128)
        {
            throw new ReleaseFailure("invalid-actor");
        }
        authority.Demand(scope, key, action, actor);
    }

    private static bool ValidSource(string source)
    {
        try
        {
            return source.Length <= 1_048_576 && new UTF8Encoding(false, true).GetByteCount(source) <= 1_048_576;
        }
        catch (EncoderFallbackException)
        {
            return false;
        }
    }

    private static void ValidateCommand(Guid changeId, string reason)
    {
        if (changeId == Guid.Empty || string.IsNullOrWhiteSpace(reason) || reason.Length > 512)
        {
            throw new ReleaseFailure("invalid-change");
        }
    }

    private async Task<DraftRecord?> LoadAsync(ReleaseScope scope, ReleaseKey key, long? revision,
        CancellationToken token)
    {
        if (revision <= 0)
        {
            throw new ReleaseFailure("invalid-draft");
        }
        var record = await store.ReadAsync(scope, key, revision, token);
        if (record == null)
        {
            return null;
        }
        if (record.Edit.Scope != scope || record.Edit.Key != key || revision != null && record.Revision != revision)
        {
            throw new ReleaseFailure("corrupt-draft");
        }
        VerifyEdit(record);
        return record;
    }

    private static void VerifyEdit(DraftRecord record)
    {
        if (record.Revision <= 0 || record.Edit.ExpectedRevision != record.Revision - 1 ||
            record.AtUtc.Offset != TimeSpan.Zero ||
            record.SourceDigest != Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(record.Edit.Source))))
        {
            throw new ReleaseFailure("corrupt-draft");
        }
    }
}
