using System.Transactions;
using RequestProcessing.Core.Workflow.Capabilities;
using RequestProcessing.Core.Workflow.Definitions;

namespace RequestProcessing.Core.Workflow.Operations;

/// <summary>Composes an approved local operation with host-owned typed services and disposable delivery scopes.</summary>
/// <typeparam name="TInput">Original invocation argument type.</typeparam>
/// <typeparam name="TResult">Original response type.</typeparam>
public static class LocalEntryRegistration<TInput, TResult>
{
    /// <summary>Validates the approved registration and both service roles without submitting a business operation.</summary>
    /// <typeparam name="THandler">Unique service type for the installed handler revision.</typeparam>
    /// <typeparam name="TQuery">Unique service type for the installed receipt reader revision.</typeparam>
    /// <param name="registry">Single registry installed in every scope from the same host.</param>
    /// <param name="registration">Approved code or configuration declaration added to this registry.</param>
    /// <param name="profile">Checked direct installation with an exact deployment.</param>
    /// <param name="plan">Historical plan for that deployment.</param>
    /// <param name="open">Opens a fresh DI scope and transfers disposal to the wrapper.</param>
    /// <param name="observe">Optional metadata-only sink for automatic and intentional events.</param>
    /// <returns>A verified wrapper for the durable entry coordinator.</returns>
    public static async Task<LocalEntryWrapper<TInput, TResult>> CreateAsync<THandler, TQuery>(
        ServiceRegistry registry, EntryRegistration registration, LocalEntryProfile profile, VerifiedEntryPlan plan,
        Func<(IServiceProvider Services, IAsyncDisposable Lifetime)> open, Action<LocalEntryObservation>? observe = null)
        where THandler : class, ILocalEntryHandler<TInput, TResult>
        where TQuery : class, ILocalReceiptQuery<TResult>
    {
        ArgumentNullException.ThrowIfNull(registry);
        ArgumentNullException.ThrowIfNull(registration);
        ArgumentNullException.ThrowIfNull(profile);
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(open);
        var descriptor = registration.Descriptor;
        if (registry.Scope != profile.Manifest.Reference.Scope || !ReferenceEquals(descriptor, profile.Descriptor) ||
            !ReferenceEquals(descriptor, plan.Descriptor) ||
            !profile.Manifest.Slots.TryGetValue(descriptor.Slot, out var link) ||
            !ReferenceEquals(registry.Find(link), registration.Binding))
        {
            throw new BindingFailure("wrong-host", "/services");
        }

        Scope<THandler, TQuery> Resolve()
        {
            if (Transaction.Current != null)
            {
                throw new BindingFailure("unsupported-execution", "/services");
            }
            var (services, lifetime) = open();
            return new(registry, descriptor, services, lifetime ?? throw new BindingFailure("missing-scope", "/services"));
        }

        var wrapper = new LocalEntryWrapper<TInput, TResult>(profile, plan, Resolve, observe);
        await using var validation = Resolve();
        validation.Validate();
        return wrapper;
    }

    private sealed class Scope<THandler, TQuery>(ServiceRegistry registry, EntryBindingDescriptor descriptor,
        IServiceProvider services, IAsyncDisposable lifetime) : ILocalEntryScope<TInput, TResult>
        where THandler : class, ILocalEntryHandler<TInput, TResult>
        where TQuery : class, ILocalReceiptQuery<TResult>
    {
        /// <summary>Checks the live provider before exposing this delivery's binding.</summary>
        public CapabilityRef Binding
        {
            get
            {
                registry.VerifyHost(services);
                return descriptor.Reference;
            }
        }

        /// <summary>Checks both roles during startup without retaining scoped instances.</summary>
        internal void Validate()
        {
            _ = Binding;
            _ = Handler();
            _ = Query();
        }

        /// <summary>Resolves only the installed handler for a committed send.</summary>
        /// <param name="context">Original operation context.</param>
        /// <param name="input">Typed input.</param>
        /// <param name="cancellationToken">Owner call deadline.</param>
        /// <returns>Owner evidence when available.</returns>
        public Task<LocalEntryReceipt<TResult>?> InvokeAsync(LocalEntryInvocation context, TInput input,
            CancellationToken cancellationToken)
        {
            var handler = Handler();
            Check(context, false, cancellationToken);
            return handler.InvokeAsync(context, input, cancellationToken);
        }

        /// <summary>Resolves only the installed receipt reader during recovery.</summary>
        /// <param name="context">Original operation in a fresh delivery.</param>
        /// <param name="cancellationToken">Lookup deadline.</param>
        /// <returns>Original evidence when available.</returns>
        public Task<LocalEntryReceipt<TResult>?> LookupAsync(LocalEntryInvocation context, CancellationToken cancellationToken)
        {
            var query = Query();
            Check(context, true, cancellationToken);
            return query.LookupAsync(context, cancellationToken);
        }

        /// <summary>Closes this role's DI lifetime even when resolution or invocation failed.</summary>
        /// <returns>Completion after disposing all scoped dependencies.</returns>
        public ValueTask DisposeAsync() => lifetime.DisposeAsync();

        private static void Check(LocalEntryInvocation context, bool lookup, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (context.IsLookup != lookup || Transaction.Current != null)
            {
                throw new BindingFailure("unsupported-execution", "/services");
            }
        }

        private THandler Handler()
        {
            var service = ServiceBinding.Unique<THandler>(services);
            return service is not ILocalReceiptQuery<TResult> &&
                service.Handler == descriptor.Delivery.Handler && service.Connector == descriptor.Delivery.Connector
                ? service : throw new BindingFailure("binding-mismatch", "/handler");
        }

        private TQuery Query()
        {
            var reader = ServiceBinding.Unique<TQuery>(services);
            return reader is not ILocalEntryHandler<TInput, TResult> &&
                reader.Reader == descriptor.Evidence.ReceiptQuery
                ? reader : throw new BindingFailure("binding-mismatch", "/receiptQuery");
        }
    }
}
