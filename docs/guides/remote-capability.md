# Call a service directly or through a gateway

**Use this when** the system that owns the data runs separately from the caller. Start with `RequestProcessing.Core.RemoteCapability` 1.0.0 and the [runnable registration example](../first-service.md). Add `RequestProcessing.Core.RemoteCapability.Workflow` only for the Workflow intake bridge.

## Register the business boundary

In [Attendance startup](https://github.com/AbuDawood/request-processing-sdk.samples/blob/main/samples/attendance-review/src/Attendance.Api/Program.cs), one miniapp exposes two services. This excerpt uses its existing declarations.

```csharp
application.AddService(DemoTrust.Referrals, ReferralSender.Declare);
application.AddService(DemoTrust.Movements, MovementOperations.Declare);
```

The required service ID is unique within the application. Choose it before resolving an operation and version. The `referrals` service publishes a referral and verifies the original. The `movements` service owns `movement.read` and `presence.apply-decision`. Preserve the selection on retries and receipt reads.

## Configure both addresses

A peer calls the **advertised** HTTPS address. A receiving host can use the optional `inbound` argument of `RemoteTrust` for the HTTPS origin and path prefix that reach the application after gateway rewriting. Keep the advertised addresses consistent at both peers.

| Topology | Address the caller uses | Address the receiver sees |
| --- | --- | --- |
| Direct, as in Attendance | The enrolled listener | Same origin and prefix |
| Gateway example for the Attendance side | `https://gateway.example/time/` | `https://owner.example/internal/` |

```mermaid
flowchart LR
    R[Review] -->|Direct HTTPS| A[Attendance]
    R -->|Advertised prefix| G[Integration gateway]
    G -->|Inbound prefix| A
```

The arrows show alternative routes. For the gateway example, rewrite the prefix and preserve the SDK route suffix. An approval uses `remote/v1/attendance/movements/presence.apply-decision/1/invoke`. The corresponding receipt ends in `/receipt`. Preserve HTTP method, body and required authentication and receipt headers. Suppress sensitive headers in logs. Check the return path for enrollment callbacks too. This is a deployment example. The sample runs directly.

## Connect and verify

1. Configure the server, applications, service grants and catalogue fingerprint. Assign distinct persistent trust storage and protected keys to each peer.
2. Mount enrollment endpoints at both peers and the capability endpoints at the business host. Exchange the invitation privately and run both hosts during pairing.
3. Use authenticated discovery to verify and retain the versioned binding. Invoke a read first. A command also needs an authoritative receipt reader.
4. Run [Attendance](https://github.com/AbuDawood/request-processing-sdk.samples/tree/main/samples/attendance-review). On **Trace**, check `attendance`, `movements`, `presence.apply-decision` and version `1`.

**If routing fails**, compare the observed path prefix with `inbound` and the published endpoint with the original registration. If authorization fails, check the grant and approved binding. Never disable peer validation to fix routing. See [host composition and enrollment](../../src/Core/RemoteCapability/README.md) and [lost responses](recovery.md).
