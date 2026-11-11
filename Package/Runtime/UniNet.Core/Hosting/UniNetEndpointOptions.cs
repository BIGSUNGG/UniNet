using System;
using System.Collections.Generic;
using DRPC.Shared.Network;

namespace UniNet.Core.Hosting
{
    /// <summary>
    /// UniNet connection settings — wraps DRPC's RpcEndpointOptions so game code never needs to know DRPC or
    /// MessageProtocol types directly. Supports the same security (connection key, CRC32c, DTLS 1.2
    /// certificate/pinning) and tuning (timeouts, connection cap) features as DRPC's delivery modes.
    /// Defaults are SECURE by default (audit R1-F22): a connection cap (256), a game ServerRpc rate limit (256/s), and a
    /// game ServerRpc payload bound (65536 bytes) are all active when the caller sets nothing. Every bound keeps 0 as the
    /// explicit escape hatch (unlimited), so the previous fully-open behavior stays reachable in one assignment.
    /// Server-side settings reach the runtime through <see cref="ApplyTo"/> (R2-F01) — the single option→runtime mapping,
    /// available to engine-less Core hosts too; <see cref="CreateSecureDefaults"/> is the null-option fallback.
    /// </summary>
    public sealed class UniNetEndpointOptions
    {
        // R2-F01 (audit) — the secure default VALUES live here ONCE. NetworkServer's property initializers reference
        // these same constants, so the option set and the runtime that enforces it cannot drift apart; a Core host that
        // applies an option set never loses a bound to a stale duplicate.

        /// <summary>Secure default for <see cref="MaxConnections"/> (audit R1-F22) — also the value the documented quick-start used to lack.</summary>
        public const int DefaultMaxConnections = 256;

        /// <summary>Secure default for <see cref="ServerRpcRateLimitPerSecond"/> (ADR-0032 / audit R1-F22) — shared with <see cref="NetworkServer.ServerRpcRateLimitPerSecond"/>.</summary>
        public const int DefaultServerRpcRateLimitPerSecond = 256;

        /// <summary>Secure default for <see cref="MaxServerRpcPayloadBytes"/> (audit R1-F22) — shared with <see cref="NetworkServer.MaxServerRpcPayloadBytes"/>.</summary>
        public const int DefaultMaxServerRpcPayloadBytes = 65536;

        /// <summary>Default for <see cref="VersionDeclareTimeoutMs"/> (CON-001) — shared with <see cref="NetworkServer.VersionDeclareTimeoutMs"/>.</summary>
        public const int DefaultVersionDeclareTimeoutMs = 10000;

        /// <summary>Connection authentication key (null = transport stack default).</summary>
        public string ConnectionKey { get; set; }

        /// <summary>
        /// Protocol version declared during the handshake (ADR-0028). Defaults to the UniNet package version — same-package ends
        /// always match. Set a game build version to force clients and servers from different builds apart; a mismatch is rejected
        /// server-side with a VersionMismatch kick.
        /// </summary>
        public string ProtocolVersion { get; set; }

        /// <summary>
        /// Server-only — how long an undeclared connection may stay attached before a VersionMismatch kick (CON-001), in ms.
        /// Default 10000; 0 disables the sweep (an undeclared connection stays attached but receives no game data —
        /// ownership reassignment, catch-up, ClientConnected, replication, spawns, and game ServerRpcs are all held
        /// until its wire-7 version declaration is accepted). Applies only while ProtocolVersion checking is active.
        /// </summary>
        public int VersionDeclareTimeoutMs { get; set; } = DefaultVersionDeclareTimeoutMs;

        /// <summary>
        /// Server-only — game approval callback (CON-002, ADR-0047). When set, every connection additionally passes this
        /// gate after its wire-7 declaration: the callback receives the declared version and game credential and returns
        /// whether to admit; false (or a throw) kicks with ApprovalRejected, true releases the held attach work. Null
        /// (default) keeps the exact CON-001 behavior. The callback runs on the main thread; its time budget is
        /// <see cref="VersionDeclareTimeoutMs"/> — a hung callback is swept like an undeclared connection.
        /// </summary>
        public UniNetConnectionApprover ConnectionApprover { get; set; }

        /// <summary>Client-only — game credential carried on the wire-7 version declaration (CON-002). Empty by default.
        /// Pair it with the server's <see cref="ConnectionApprover"/>, which decides admission from what it receives.</summary>
        public string ConnectionCredential { get; set; }

        /// <summary>Connect timeout in ms (0 = default, about 5 seconds).</summary>
        public int ConnectTimeoutMs { get; set; }

        /// <summary>
        /// Disconnect-detection timeout in ms (ADR-0033) — with no packets from the peer for this long, the peer is
        /// considered disconnected (the RUDP transport's only half-open detection signal). 0 = transport default
        /// (5000 ms). Raise for lossy/mobile links (10000–15000), lower for faster dead-peer detection. Note the
        /// built-in 1 Hz RTT probe (ADR-0029) keeps traffic flowing, so this window measures genuine silence.
        /// </summary>
        public int DisconnectTimeoutMs { get; set; }

        /// <summary>
        /// Server-only — maximum simultaneous connections. Default 256 (secure by default: the documented quick-start used to
        /// come up with no cap at all); 0 = unlimited (explicit escape hatch: trust the transport/OS to bound the socket count);
        /// negative = reject all connections (the transport refuses every new attach — a hard "maintenance/closed" switch).
        /// The value is passed to the transport as-is (<see cref="ToRpcEndpointOptions"/>), which is where it is enforced.
        /// </summary>
        public int MaxConnections { get; set; } = DefaultMaxConnections;

        /// <summary>
        /// Server-only — per-connection game ServerRpc rate limit in calls/second (ADR-0032). Default 256 (matches
        /// <see cref="NetworkServer.ServerRpcRateLimitPerSecond"/>): generous for normal gameplay (movement input, fire, UI)
        /// while keeping macro/replay floods out. 0 = unlimited (explicit escape hatch); negative is treated the same as 0
        /// by the gate. Over-limit calls are dropped (empty response) and counted in
        /// <see cref="NetworkServer.RateLimitedServerRpcDrops"/>.
        /// </summary>
        public int ServerRpcRateLimitPerSecond { get; set; } = DefaultServerRpcRateLimitPerSecond;

        /// <summary>
        /// Server-only — upper bound in bytes of one game ServerRpc payload. Default 65536; 0 or negative = unlimited (explicit
        /// escape hatch for games with legitimately larger RPC arguments). The generated server dispatch checks it BEFORE parsing:
        /// an oversized frame is dropped quietly and counted in <see cref="NetworkServer.OversizedServerRpcDrops"/>, so one
        /// approved client cannot hand the receive path an arbitrarily large parse.
        /// </summary>
        public int MaxServerRpcPayloadBytes { get; set; } = DefaultMaxServerRpcPayloadBytes;

        /// <summary>CRC32c integrity check — must match on both sides.</summary>
        public bool EnableCrc32c { get; set; }

        /// <summary>DTLS 1.2 server certificate (server only — enabling it turns on encryption).</summary>
        public System.Security.Cryptography.X509Certificates.X509Certificate2 ServerCertificate { get; set; }

        /// <summary>DTLS target host name (client only).</summary>
        public string TlsTargetHost { get; set; }

        /// <summary>Allow matching by certificate name only (client only).</summary>
        public bool TlsAllowNameOnlyCertificateMatch { get; set; }

        /// <summary>Certificate pinning callback — receives the DER bytes and returns whether to accept (client only).</summary>
        public Communication.Network.RUDP.RudpRemoteCertificateValidation TlsCertificateValidation { get; set; }

        /// <summary>
        /// S1 (audit R1-F22) / R2-F01 — whether this option set runs the game-credential path
        /// (<see cref="ConnectionApprover"/>) over PLAINTEXT transport: no <see cref="ServerCertificate"/>, i.e. no DTLS.
        /// Not a fault — encryption is a deployment decision (ADR-0047) — but it is the combination that silently ships
        /// credentials in the clear. The DECISION lives here, in Core, with the rest of the option semantics; only the
        /// engine-specific DELIVERY of the warning (Unity's <c>Debug.LogWarning</c>, wired through
        /// <c>UniNetEnvironment.LogWarning</c>) stays in <c>UniNet.Unity</c>, because Core must not reference the engine.
        /// </summary>
        public bool HasUnencryptedCredentialPath => ServerCertificate == null && ConnectionApprover != null;

        /// <summary>
        /// S1 (audit R1-F22) / R2-F01 — the option set a server start runs with when the caller passed nothing: a fresh
        /// instance whose property defaults ARE the secure ones (connection cap 256, game ServerRpc rate limit 256/s, game
        /// ServerRpc payload bound 65536 bytes, 10 s declare timeout). Owned by Core so an engine-less host gets the exact
        /// same fallback the Unity entry point uses, instead of the fallback existing only in <c>UniNet.Unity</c>. Always a
        /// NEW instance — never shared, never mutating caller state.
        /// </summary>
        public static UniNetEndpointOptions CreateSecureDefaults() => new();

        /// <summary>
        /// R2-F01 (audit) — pushes these options onto a server runtime. This is the ONLY option→runtime mapping and it
        /// lives in Core because both types are Core types: previously it sat in <c>UniNet.Unity</c> (UniNetManager), which
        /// meant a Core host never received the approver, the declare timeout, the rate limit, or the payload bounds, and
        /// every new server option forced an edit in the Unity assembly. Every runtime field the options carry is applied
        /// here — a new option needs a branch HERE only.
        /// <see cref="MaxConnections"/> is deliberately absent: it is enforced by the transport, which receives it through
        /// <see cref="ToRpcEndpointOptions"/>.
        /// </summary>
        public void ApplyTo(NetworkServer server)
        {
            if (server == null) throw new ArgumentNullException(nameof(server));
            server.ExpectedProtocolVersion = ProtocolVersion ?? UniNetInfo.Version;   // ADR-0028 — handshake expectation
            server.VersionDeclareTimeoutMs = VersionDeclareTimeoutMs;   // CON-001 — undeclared-connection kick timeout (0 = hold indefinitely)
            server.ConnectionApprover = ConnectionApprover;   // CON-002 — game approval gate (null = CON-001 behavior)
            server.ServerRpcRateLimitPerSecond = ServerRpcRateLimitPerSecond;   // ADR-0032 / S1 — option default and runtime default agree (256)
            server.MaxServerRpcPayloadBytes = MaxServerRpcPayloadBytes;   // S1 — pre-parse game ServerRpc payload bound
        }

        /// <summary>Converts these options to DRPC endpoint options.</summary>
        public RpcEndpointOptions ToRpcEndpointOptions() => new()
        {
            ConnectionKey = ConnectionKey,
            ConnectTimeoutMs = ConnectTimeoutMs,
            DisconnectTimeoutMs = DisconnectTimeoutMs,
            MaxConnections = MaxConnections,
            EnableCrc32c = EnableCrc32c,
            ServerCertificate = ServerCertificate,
            TlsTargetHost = TlsTargetHost,
            TlsAllowNameOnlyCertificateMatch = TlsAllowNameOnlyCertificateMatch,
            TlsCertificateValidation = TlsCertificateValidation,
        };
    }
}
