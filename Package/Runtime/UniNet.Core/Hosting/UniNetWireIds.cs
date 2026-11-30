namespace UniNet.Core.Hosting
{
    /// <summary>System wire message IDs — the reserved range UniNet itself uses for handshake, lifecycle, spawn/despawn,
    /// time sync, RTT, scene transitions and replication batches. The generated hubs reference these constants instead of
    /// bare literals, so the emitter template and the runtime share ONE numbering. IDs are wire contract: never renumber an
    /// existing value (that is a protocol break), only append. User RPC method IDs start at
    /// <see cref="ReservedMethodIdBoundary"/> (FNV-1a).</summary>
    public static class UniNetWireIds
    {
        /// <summary>First ID outside the system-reserved range: user RPC method IDs (FNV-1a) are greater or equal.
        /// <see cref="Fnv1a.MethodId"/> pushes a lower hash into the user range, and <see cref="UniNetDispatch"/> treats
        /// IDs below this line as "reserved — overwrite silently" (every assembly registers its own internal handler under
        /// the same ID, so cross-assembly overwrite there is by design).</summary>
        public const int ReservedMethodIdBoundary = 64;

        /// <summary>Wire 1 — server → client: connection Welcome [connId][server protocol version][session token].</summary>
        public const int Welcome = 1;

        /// <summary>Wire 2 — server → client: ownership update [netId][owner connId].</summary>
        public const int OwnerUpdate = 2;

        /// <summary>Wire 3 — server → client: spawn [netId][pose][prefabId][sub-object states].</summary>
        public const int Spawn = 3;

        /// <summary>Wire 4 — server → client: destroy [netId].</summary>
        public const int Destroy = 4;

        /// <summary>Wire 5 — server → client: time sync [server authoritative time in seconds] (P4).</summary>
        public const int TimeSync = 5;

        /// <summary>Wire 6 — server → client: disconnect notice [UniNetDisconnectReason] — sent with flush before the
        /// transport closes (ADR-0027).</summary>
        public const int DisconnectNotice = 6;

        /// <summary>Wire 7 — client → server: protocol version declaration [version][credential] (ADR-0028/CON-002).
        /// Bypasses the approval gate by design — the handshake must survive it.</summary>
        public const int VersionDeclaration = 7;

        /// <summary>Wire 8 — client → server: RTT probe [probe origin][client RTT ms] (ADR-0029).</summary>
        public const int RttPing = 8;

        /// <summary>Wire 9 — server → client: RTT probe echo [probe origin] (ADR-0029).</summary>
        public const int RttPong = 9;

        /// <summary>Wire 10 — client → server: grace-session resume request [session token] (ADR-0034/REC-001).</summary>
        public const int ResumeRequest = 10;

        /// <summary>Wire 11 — server → client: scene transition [SceneLoadMode][scene name] (ADR-0035/ADR-0057).</summary>
        public const int LoadScene = 11;

        /// <summary>Wire 12 — client → server: scene-loaded report [scene name] (ADR-0035).</summary>
        public const int SceneLoaded = 12;

        /// <summary>Wire 13 — server → client: batched replication blob — one reliable and/or one unreliable batch per
        /// connection per tick (ADR-0039).</summary>
        public const int ReplicateBatch = 13;

        /// <summary>Wire 14 — server → client: resume result [ok][reason][retryable remaining ms] (REC-001/ADR-0044).</summary>
        public const int ResumeResult = 14;

        /// <summary>Wire 15 — client → server: intentional leave notice, empty payload — the server skips the grace save
        /// and burns the resume token (ADR-0046/REC-002).</summary>
        public const int IntentionalLeave = 15;

        /// <summary>Wire 16 — server → client: interest hide/show [netId][visible] (F02b). Sent only when
        /// <see cref="InterestFilterOptions.ExitPolicy"/> is <see cref="InterestExitPolicy.Hide"/>; the object stays
        /// spawned on the client and re-entry restores it with the usual relevance baseline.</summary>
        public const int Visibility = 16;
    }
}
