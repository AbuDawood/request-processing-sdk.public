# Register a service

Start with one read operation. The Attendance application will own a service called `movements`. Give it an operation called `movement.read` at contract version `1`. This exercise checks registration before you configure any listeners, certificates or peer grants.

## Build a catalogue

Use a .NET SDK with .NET 10 targeting support and the ASP.NET Core 10 runtime. From a new directory run

```sh
dotnet new web -n FirstService --framework net10.0
cd FirstService
dotnet add package RequestProcessing.Core.RemoteCapability --version "[1.0.0]"
```

Replace `Program.cs` with this program.

```csharp
using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using RequestProcessing.Core.RemoteCapability;

var services = new ServiceCollection();
var catalogue = services.AddRemoteCapability("sample", "timekeeping", server =>
    server.AddApplication("attendance", app =>
        app.AddService("movements", service =>
            service.Query<Lookup, Movement, Reader>("movement.read", 1, RestOperation.Selected))));

Console.WriteLine($"Catalogue digest = {catalogue.Digest}");

public sealed record Lookup(string Id);
public sealed record Movement(string Id, string Status);

public sealed class Reader : IRemoteHandler<Lookup, Movement>
{
    public Task<Movement> HandleAsync(
        Lookup input, RemoteInvocation call, CancellationToken cancellationToken)
        => Task.FromResult(new Movement(input.Id, "pending"));
}
```

Run `dotnet run --no-launch-profile`. Expect one `Catalogue digest =` line with a nonempty fingerprint. Run it again without changing anything and compare the values. This program exits after registration. Its handler returns synthetic data and is never exposed to callers.

## What you just named

| Value | Meaning |
| --- | --- |
| `sample` / `timekeeping` | Environment and server used for registration |
| `attendance` | Application or miniapp on that server |
| `movements` | Required service ID, unique inside this application |
| `movement.read` / `1` | Operation and contract version on this service |
| `RestOperation.Selected` | The kind of read declared by this example |

**Try a change.** Rename only the service to `entries` and run again. The catalogue changes. Restore the original name before comparing with the code above. A duplicate service ID in the same application is a registration error. Put that service's operations and versions together under one declaration.

## Make a real call

For a real query, authorize the caller and resource before reading data. Give each side its own trust state, enroll the peers, verify the published contract, and use a client with the selected application, service, operation and version. A command that changes data also needs a receipt reader.

Start [Attendance](https://github.com/AbuDawood/request-processing-sdk.samples/tree/main/samples/attendance-review) to see a real exchange. Its full catalogue includes more operations and different payloads, so its digest will differ. See [peer configuration and gateways](guides/remote-capability.md) for host wiring and [the registration contract](../src/Core/RemoteCapability/README.md) for the full declaration.
