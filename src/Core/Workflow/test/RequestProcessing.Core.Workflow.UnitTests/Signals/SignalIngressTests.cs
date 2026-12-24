using System.Text;
using System.Text.Json;
using RequestProcessing.Core.Workflow.Admissions;
using RequestProcessing.Core.Workflow.Data;
using RequestProcessing.Core.Workflow.Ingress;
using RequestProcessing.Core.Workflow.Releases;
using RequestProcessing.Core.Workflow.Signals;
using RequestProcessing.Core.Workflow.UnitTests.Ingress;
using Xunit;
using static RequestProcessing.Core.Workflow.UnitTests.Ingress.IngressFixtures;

namespace RequestProcessing.Core.Workflow.UnitTests.Signals;

/// <summary>Verifies protected result admission through the same host session as C1 callbacks.</summary>
public sealed class SignalIngressTests
{
    private static readonly WorkflowDataContract<string> Reader = new("answer", 1, WorkflowDataRole.OperationResult,
        [new WorkflowField("value", WorkflowFieldType.String)],
        text => new Dictionary<string, object?> { ["value"] = text }, fields => (string)fields["value"]!);

    private static byte[] Control(string message = "m1") =>
        JsonSerializer.SerializeToUtf8Bytes(new
        {
            reference = "protected",
            messageId = message
        });

    private static byte[] Result(string outcome = "submit", string value = "private") =>
        new OperationResult<string>(outcome, Reader, value).Payload.ToArray();

    private readonly IngressFixtures _host = new();
    private readonly SignalProbe _store = new();
    private readonly ReplyAssociation<string> _binding;

    /// <summary>Creates a synthetic trusted reply with a pending Start prerequisite.</summary>
    public SignalIngressTests()
    {
        var identity = _host.Identity;
        _host.Identity = identity with
        {
            Cause = "parent",
            CauseScope = identity.Scope
        };
        var target = new ReplyTarget(Guid.NewGuid(), $"start/{Guid.NewGuid():N}", "operation", "key",
            new string('a', 64), new("group", 1), new("approval", 1, new string('b', 64)), 1);
        _binding = new("protected", identity.Scope, identity.Tenant, identity.Owner, identity.Producer,
            target, "trusted", "parent", "submit", new(Reader.Id, Reader.Version, Reader.Digest), Reader);
        _host.History = [_binding];
    }

    private DurableSignalIngress<string> Ingress => new(_host, Scopes, _host, _store);

    /// <summary>Verifies that message aliases retain the first acceptance and each call requires current rights.</summary>
    /// <returns>Completion after comparing stable fact digests and revoking replay permission.</returns>
    [Fact]
    public async Task AliasesKeepTheOriginalFactAndRequireAuthorization()
    {
        var body = Result();
        var original = await Ingress.ReceiveAsync(Control(), body);
        var alias = await Ingress.ReceiveAsync(Control("m2"), body);
        Assert.Equal(original, alias);
        Assert.Equal("parked", original.Disposition);
        Assert.Equal(new[] { "m1", "m2" }, _store.Inputs.Select(input => input.MessageId));
        var first = _store.Inputs[0];
        Assert.Equal(SignalWaitSpec.From(_binding), first.Wait);
        Assert.True(first.Wait.IsInitial);
        Assert.Equal("parent", first.Wait.Cause);
        Assert.Equal(Encoding.UTF8.GetString(body), first.CanonicalResult);
        Assert.Equal(AdmissionAction.Reply, first.Grant.Action);
        Assert.Equal(first.Digest(), _store.Inputs[1].Digest());
        await Deny(() => Ingress.ReceiveAsync(Control("m3"), Result(value: "different")), "signal-conflict");
        Assert.NotEqual(first.Digest(), _store.Inputs[2].Digest());

        _host.Revoked = true;
        await Deny(() => Ingress.ReceiveAsync(Control(), body));
        Assert.Equal(3, _store.Inputs.Count);
    }

    /// <summary>Requires the exact authenticated namespace on both initial acceptance and receipt replay.</summary>
    /// <param name="grantNamespace">Omitted or unrelated namespace from a misbound reply authority.</param>
    /// <returns>Completion after proving denials precede history and receipt reads.</returns>
    [Theory]
    [InlineData(null)]
    [InlineData("foreign")]
    public async Task DurableSubmissionRequiresTheAuthenticatedNamespace(string? grantNamespace)
    {
        var grants = new IngressFixtures
        {
            Identity = _host.Identity with { SubjectNamespace = grantNamespace },
            History = [_binding]
        };
        var ingress = new DurableSignalIngress<string>(_host, Scopes, grants, _store);
        await Deny(() => ingress.ReceiveAsync(Control(), Result()));
        Assert.Empty(_store.Inputs);

        var receipt = await Ingress.ReceiveAsync(Control(), Result());
        Assert.Equal("articles", Assert.Single(_store.Inputs).Grant.SubjectNamespace);
        await Deny(() => ingress.ReceiveAsync(Control(), Result()));
        Assert.DoesNotContain("history", grants.Calls);
        Assert.Single(_store.Inputs);
        Assert.Equal(receipt, await Ingress.ReceiveAsync(Control(), Result()));
    }

    /// <summary>Preserves verification-only C1 lookup under a host-authorized namespace omission.</summary>
    /// <returns>The existing historical match without accepting a durable signal.</returns>
    [Fact]
    public async Task VerificationOnlyAllowsAnUnqualifiedGrant()
    {
        var grants = new IngressFixtures
        {
            Identity = _host.Identity with { SubjectNamespace = null },
            History = [_binding]
        };
        var verification = new ReplyAuthorization<string>(_host, Scopes, grants);
        var match = await verification.VerifyAsync("""{"reference":"protected"}"""u8.ToArray(), _binding.Target, Result());
        Assert.Equal(_binding.Target.Run, match.Run);
    }

    /// <summary>Requires a bounded flat control and an exact canonical terminal envelope before any receipt.</summary>
    /// <returns>Completion after checking protected fields, conflicting headers and invalid result bodies.</returns>
    [Fact]
    public async Task InvalidOrProgressInputCannotReachTheStore()
    {
        foreach (var control in new[]
        {
            Control("a b"), Control(new string('m', 65)), Control("m\n"),
            """{"reference":"protected","messageId":"one","messageId":"two"}"""u8.ToArray(),
            """{"reference":"protected","messageId":"one","signal":"submit"}"""u8.ToArray()
        })
        {
            await Deny(() => Ingress.ReceiveAsync(control, Result()), "invalid-ingress");
        }
        await Deny(() => Ingress.ReceiveAsync(Control(), Result(), [new("messageId", "extra")]), "invalid-ingress");
        await Deny(() => Ingress.ReceiveAsync(Control(), Result(), [new("correlation", "foreign")]));
        await Deny(() => Ingress.ReceiveAsync(Control(), Result().Append((byte)' ').ToArray()), "invalid-ingress");
        await Deny(() => Ingress.ReceiveAsync(Control(), new byte[65537]));
        await Deny(() => Ingress.ReceiveAsync(Control(), Result("accept")));
        foreach (var outcome in new[] { "progress", "reserved", "delivered" })
        {
            _host.History = [_binding with { Outcome = outcome, Target = _binding.Target with { Visit = new string('a', 64) } }];
            await Deny(() => Ingress.ReceiveAsync(Control(), Result(outcome)));
        }
        Assert.Empty(_store.Inputs);
    }

    /// <summary>Rejects missing authority and prevents an early result from claiming an unconfirmed later visit.</summary>
    /// <returns>Completion after accepting only a correctly scoped, exact terminal association.</returns>
    [Fact]
    public async Task OnlyAnExactVisitOrFirstSubmitPrerequisiteCanBeAccepted()
    {
        foreach (var row in new[]
        {
            _binding with { Producer = "foreign" }, _binding with { Tenant = "tenantB" },
            _binding with { Cause = "different" }, _binding with { Outcome = "revise" },
            _binding with { Target = _binding.Target with { Visit = $"start/{Guid.Empty:N}" } },
            _binding with { Target = _binding.Target with { Visit = "latest-draft" } },
            _binding with { Target = _binding.Target with { Operation = new string('é', 65) } }
        })
        {
            _host.History = [row];
            await Deny(() => Ingress.ReceiveAsync(Control(), Result(row.Outcome)),
                row.Target.Operation.Length > 64 ? "invalid-ingress" : "admission-forbidden");
        }
        _host.History = [_binding, _binding];
        await Deny(() => Ingress.ReceiveAsync(Control(), Result()));
        Assert.Empty(_store.Inputs);

        _host.History = [_binding with { Outcome = "revise", Target = _binding.Target with { Visit = new string('c', 64) } }];
        Assert.Equal("received", (await Ingress.ReceiveAsync(Control(), Result("revise"))).Disposition);
        Assert.False(Assert.Single(_store.Inputs).Wait.IsInitial);
    }

    /// <summary>Requires an authenticated cancellation for a concrete visit, never a pending Start.</summary>
    /// <returns>Completion after only the exact visit-bound result reaches storage.</returns>
    [Fact]
    public async Task CancelRequiresAnExactVisitAndOutcome()
    {
        var early = _binding with
        {
            Outcome = "cancel"
        };
        _host.History = [early];
        await Deny(() => Ingress.ReceiveAsync(Control(), Result("cancel")));

        var decision = early with
        {
            Target = early.Target with
            {
                Visit = new string('d', 64)
            }
        };
        _host.History = [decision with { Outcome = "cancelled" }];
        await Deny(() => Ingress.ReceiveAsync(Control(), Result("cancelled")));
        _host.History = [decision];
        await Deny(() => Ingress.ReceiveAsync(Control(), Result("accept")));
        Assert.Empty(_store.Inputs);

        Assert.Equal("received", (await Ingress.ReceiveAsync(Control(), Result("cancel"))).Disposition);
        Assert.Equal(SignalWaitSpec.From(decision), Assert.Single(_store.Inputs).Wait);
    }

    /// <summary>Preserves safe storage refusals while discarding arbitrary private exception details.</summary>
    /// <param name="code">Failure reported by the injected store.</param>
    /// <param name="expected">Public classification.</param>
    /// <returns>Completion after verifying the sanitized failure.</returns>
    [Theory]
    [InlineData("signal-conflict", "signal-conflict")]
    [InlineData("parking-limit", "parking-limit")]
    [InlineData("commit-uncertain", "commit-uncertain")]
    [InlineData("private SQL failure", "ingress-unavailable")]
    public async Task OnlySafeReceiptFailuresAreDisclosed(string code, string expected)
    {
        _store.Fault = code;
        await Deny(() => Ingress.ReceiveAsync(Control(), Result()), expected);
    }
}
