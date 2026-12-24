using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Security.Cryptography;
using RequestProcessing.Core.Workflow.Releases;

namespace RequestProcessing.Core.Workflow.Http;

/// <summary>Pins separate HTTPS operations and owner credentials outside the workflow and incoming request.</summary>
public sealed class OwnerHttpDestination
{
    private readonly Func<AuthenticationHeaderValue> _credentials;
    private readonly string? _pin;

    /// <summary>Installs two distinct canonical paths on one HTTPS origin.</summary>
    /// <param name="submit">Fixed absolute mutation address.</param>
    /// <param name="lookup">Fixed absolute receipt address on the same origin.</param>
    /// <param name="credentials">Provides a fresh owner bearer credential at the guarded send boundary.</param>
    /// <param name="timeout">Finite positive request deadline within the caller's budget.</param>
    /// <param name="loopbackCertificateSha256">Optional uppercase SHA-256 of a test certificate on numeric loopback only.</param>
    public OwnerHttpDestination(Uri submit, Uri lookup, Func<AuthenticationHeaderValue> credentials, TimeSpan timeout,
        string? loopbackCertificateSha256 = null)
    {
        Submit = Check(submit);
        Lookup = Check(lookup);
        if (Submit.Authority != Lookup.Authority ||
            string.Equals(Submit.AbsolutePath, Lookup.AbsolutePath, StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException("Expected distinct paths on one owner origin.");
        }
        if (timeout.TotalMilliseconds is < 1 or > int.MaxValue)
        {
            throw new ArgumentOutOfRangeException(nameof(timeout));
        }
        if (loopbackCertificateSha256 != null && (loopbackCertificateSha256.Length != 64 ||
            !loopbackCertificateSha256.All(char.IsAsciiHexDigitUpper) ||
            !IPAddress.TryParse(Submit.IdnHost, out var address) || !IPAddress.IsLoopback(address)))
        {
            throw new ArgumentException("Expected a test certificate pin on numeric loopback.");
        }
        _credentials = credentials ?? throw new ArgumentNullException(nameof(credentials));
        _pin = loopbackCertificateSha256;
        Timeout = timeout;
    }

    /// <summary>Supplies the installed mutation endpoint.</summary>
    internal Uri Submit
    {
        get;
    }

    /// <summary>Supplies the installed read-only receipt endpoint.</summary>
    internal Uri Lookup
    {
        get;
    }

    /// <summary>Bounds the whole exchange including host handlers and response buffering.</summary>
    internal TimeSpan Timeout
    {
        get;
    }

    private static Uri Check(Uri uri)
    {
        if (uri is not { IsAbsoluteUri: true, Scheme: "https", Query: "", Fragment: "", UserInfo: "", Port: > 0 } ||
            uri.GetType() != typeof(Uri) || uri.OriginalString != uri.AbsoluteUri || !uri.IsWellFormedOriginalString() ||
            uri.AbsolutePath.EndsWith('/') || uri.AbsolutePath.Contains("//", StringComparison.Ordinal) ||
            !uri.AbsolutePath.All(c => char.IsAsciiLetterOrDigit(c) || c is '/' or '-' or '_' or '.'))
        {
            throw new ArgumentException("Expected a canonical HTTPS owner path.");
        }
        return uri;
    }

    /// <summary>Supplies only a bounded bearer credential independently of the caller's headers.</summary>
    /// <returns>The validated destination credential for the private request.</returns>
    internal AuthenticationHeaderValue Authenticate()
    {
        var credential = _credentials();
        if (credential?.Scheme != "Bearer" || credential.Parameter is not { Length: > 0 and <= 4096 } value ||
            !value.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '.' or '_' or '~' or '+' or '/' or '='))
        {
            throw new ReleaseFailure("entry-blocked");
        }
        return new AuthenticationHeaderValue("Bearer", value);
    }

    /// <summary>Creates a private single-connection channel without ambient state, forwarding or redirection.</summary>
    /// <returns>A transport for exactly one HTTP/1.1 exchange, owned by the caller.</returns>
    internal HttpClient Open()
    {
        var connections = 0;
        var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            UseProxy = false,
            ActivityHeadersPropagator = null,
            MaxResponseHeadersLength = 16,
            ConnectTimeout = Timeout,
            ConnectCallback = async (context, token) =>
            {
                if (Interlocked.Increment(ref connections) != 1)
                {
                    throw new ReleaseFailure("entry-blocked");
                }
                var socket = new Socket(SocketType.Stream, ProtocolType.Tcp);
                try
                {
                    await socket.ConnectAsync(context.DnsEndPoint, token);
                    return new NetworkStream(socket, ownsSocket: true);
                }
                catch
                {
                    socket.Dispose();
                    throw;
                }
            }
        };
        if (_pin != null)
        {
            handler.SslOptions.RemoteCertificateValidationCallback = (_, certificate, _, _) =>
                certificate?.GetCertHashString(HashAlgorithmName.SHA256) == _pin;
        }
        return new HttpClient(handler)
        {
            Timeout = System.Threading.Timeout.InfiniteTimeSpan,
            MaxResponseContentBufferSize = 128 * 1024
        };
    }
}
