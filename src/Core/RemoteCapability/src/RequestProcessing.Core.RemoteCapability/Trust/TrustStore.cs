using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;

namespace RequestProcessing.Core.RemoteCapability;

public sealed partial class RemoteTrust
{
    // Only this side's presenting keys contain recoverable credentials. All incoming values are verifiers.
    private sealed record Key(Guid Id, string Value, DateTimeOffset Expires);
    private sealed record Change(Guid Id, string Actor, TimeSpan Overlap, TimeSpan Life);
    private sealed record Handover(Change Command, Key Next, DateTimeOffset Until, bool Offered = false);
    private sealed record Outcome(Change Command, Guid KeyId, string Status);

    private sealed class Relationship
    {
        /// <summary>Records the enrollment phase. Only active permits dispatch.</summary>
        public string Phase { get; set; } = "new";
        /// <summary>Binds both directional keys to the one consumed invitation.</summary>
        public Guid Enrollment
        {
            get; set;
        }
        /// <summary>Retains the host-side invitation or private callback verifier during pairing.</summary>
        public Key? Invitation
        {
            get; set;
        }
        /// <summary>Specifies the approved initial credential lifetime.</summary>
        public TimeSpan Life
        {
            get; set;
        }
        /// <summary>Holds the current protected presenting credential.</summary>
        public Key? Outgoing
        {
            get; set;
        }
        /// <summary>Holds the current verifier for the opposite direction.</summary>
        public Key? Incoming
        {
            get; set;
        }
        /// <summary>Tracks this side’s unconfirmed successor and proof status.</summary>
        public Handover? Sending
        {
            get; set;
        }
        /// <summary>Tracks the incoming verifier during the bounded handover.</summary>
        public Handover? Receiving
        {
            get; set;
        }
        /// <summary>Indexes this host’s original handover decisions for retry.</summary>
        public Dictionary<Guid, Outcome> Sent { get; init; } = [];
        /// <summary>Retains receipt identities after each incoming handover.</summary>
        public Dictionary<Guid, Outcome> Received { get; init; } = [];
        /// <summary>Identifies applications whose grants this authority withdrew.</summary>
        public HashSet<string> Disabled { get; init; } = [];
        /// <summary>Retains the ordered operator changes without credentials.</summary>
        public List<RemoteTrustEvent> Events { get; init; } = [];

        /// <summary>Archives one exact handover and promotes only a confirmed key.</summary>
        /// <param name="sender">Selects the presenting direction.</param>
        /// <param name="now">Time of the serialized decision.</param>
        /// <param name="status">Final disposition of this credential.</param>
        public void Retire(bool sender, DateTimeOffset now, string status)
        {
            var promoted = status == "confirmed";
            var rotation = sender ? Sending! : Receiving!;
            var history = sender ? Sent : Received;
            var command = rotation.Command;
            history.Add(command.Id, new(command, rotation.Next.Id, status));
            if (sender)
            {
                Outgoing = promoted ? rotation.Next : Outgoing;
                Sending = null;
            }
            else
            {
                Incoming = promoted ? rotation.Next : Incoming;
                Receiving = null;
            }
            Events.Add(new(now, command.Actor, sender ? "outbound" : "inbound", command.Id,
                rotation.Next.Id, status));
        }

        /// <summary>Discards invitations and candidates whose persisted deadlines have passed.</summary>
        /// <param name="now">Trusted authority time.</param>
        /// <returns>Whether an expiration must be saved before continuing.</returns>
        public bool Expire(DateTimeOffset now)
        {
            var count = Events.Count;
            if (Invitation is { } invitation && now >= invitation.Expires)
            {
                Invitation = null;
                Outgoing = Incoming = null;
                Phase = "revoked";
                Events.Add(new(now, "system", "invitation", Enrollment, null, "expired"));
            }
            if (Receiving is { } incoming && now >= incoming.Until)
            {
                Retire(false, now, "expired");
            }
            // Once offered we may have missed an acknowledgement of promotion. Only the original
            // confirmation can recover it. A retained candidate cannot be used to dispatch work.
            if (Sending is { } outgoing && now >= (outgoing.Offered ? outgoing.Next.Expires : outgoing.Until))
            {
                Retire(true, now, "expired");
            }
            return count != Events.Count;
        }
    }

    private sealed class TrustStore
    {
        private readonly string _path;
        private readonly IDataProtector _protector;
        private readonly TimeProvider _clock;

        /// <summary>Checks directory ownership boundaries and the original encrypted registration.</summary>
        /// <param name="directory">Host-provided private storage root.</param>
        /// <param name="protection">Independent key-ring provider.</param>
        /// <param name="purpose">Registration and direction fingerprint.</param>
        /// <param name="clock">Trusted host time source.</param>
        public TrustStore(string directory, IDataProtectionProvider protection, string purpose, TimeProvider clock)
        {
            if (string.IsNullOrWhiteSpace(directory) || !Path.IsPathFullyQualified(directory)
                || directory.StartsWith(@"\\", StringComparison.Ordinal) || protection == null)
            {
                throw new RemoteTrustException("trust-configuration");
            }
            // The composition root owns the enclosing private directory and the separate durable key ring.
            var root = new DirectoryInfo(directory);
            if (root.Parent == null)
            {
                throw new RemoteTrustException("trust-configuration");
            }
            for (var ancestor = root; ancestor != null; ancestor = ancestor.Parent)
            {
                if (ancestor.LinkTarget != null || ancestor.Exists && (ancestor.Attributes & FileAttributes.ReparsePoint) != 0)
                {
                    throw new RemoteTrustException("trust-configuration");
                }
            }
            if (OperatingSystem.IsWindows())
            {
                root.Create();
            }
            else
            {
                Directory.CreateDirectory(root.FullName, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }
            _path = Path.Combine(root.FullName, "relationship.bin");
            _protector = protection.CreateProtector("RequestProcessing.RemoteCapability.Trust.v1", purpose);
            _clock = clock;
            Access((_, _) => true, initialize: true);
        }

        /// <summary>Serializes reads and updates against the current protected state across processes.</summary>
        /// <typeparam name="T">Detached result of this decision.</typeparam>
        /// <param name="operation">Decision without network or remote callbacks.</param>
        /// <param name="update">Replace the file only after successful changes.</param>
        /// <param name="initialize">Permit first creation in a fresh directory.</param>
        /// <returns>The result after any required replacement.</returns>
        public T Access<T>(Func<Relationship, DateTimeOffset, T> operation, bool update = false, bool initialize = false)
        {
            try
            {
                if (new FileInfo(_path + ".lock").LinkTarget != null || new FileInfo(_path).LinkTarget != null
                    || new FileInfo(_path + ".pending").LinkTarget != null)
                {
                    throw new RemoteTrustException("trust-unavailable");
                }
                using var handle = Lock();
                if (!File.Exists(_path))
                {
                    if (!initialize || handle.Length != 0)
                    {
                        throw new RemoteTrustException("trust-unavailable");
                    }
                    Save(new Relationship());
                }
                if (handle.Length == 0)
                {
                    handle.WriteByte(1);
                    handle.Flush(true);
                }
                var bytes = _protector.Unprotect(File.ReadAllBytes(_path));
                Relationship state;
                try
                {
                    state = JsonSerializer.Deserialize<Relationship>(bytes) ?? throw new RemoteTrustException("trust-unavailable");
                }
                finally
                {
                    CryptographicOperations.ZeroMemory(bytes);
                }
                var now = _clock.GetUtcNow();
                if (state.Expire(now))
                {
                    Save(state);
                }
                var result = operation(state, now);
                if (update)
                {
                    Save(state);
                }
                return result;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or CryptographicException)
            {
                throw new RemoteTrustException("trust-unavailable");
            }
        }

        private FileStream Lock()
        {
            var start = Stopwatch.GetTimestamp();
            while (true)
            {
                try
                {
                    return new FileStream(_path + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
                }
                catch (IOException) when (Stopwatch.GetElapsedTime(start) < TimeSpan.FromSeconds(5))
                {
                    Thread.Sleep(8);
                }
            }
        }

        private void Save(Relationship state)
        {
            var bytes = JsonSerializer.SerializeToUtf8Bytes(state);
            try
            {
                var envelope = _protector.Protect(bytes);
                var temp = _path + ".pending";
                using (var stream = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None))
                {
                    stream.Write(envelope);
                    stream.Flush(true);
                }
                File.Move(temp, _path, overwrite: true);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(bytes);
            }
        }
    }
}
