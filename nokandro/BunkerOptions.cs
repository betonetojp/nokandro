namespace nokandro
{
    /// <summary>Runtime options for NostrBunker (persistence, Amber-style reconnect).</summary>
    public sealed class BunkerOptions
    {
        public Func<string, bool>? IsAuthorized { get; init; }
        public Action<string, string?, bool>? OnClientPaired { get; init; }
        public Action<string>? OnClientLoggedOut { get; init; }
        public Func<string, Nip46Permissions?>? GetPermissions { get; init; }
        public Action<string, string?>? SavePermissions { get; init; }
        public Action<string, Nip46ClientMetadata>? SaveClientMetadata { get; init; }
        public Func<string, int, string, CancellationToken, Task<(bool approved, string? reason)>>? ApproveSignEventAsync { get; init; }
        public Func<string, bool>? ShouldIgnoreClient { get; init; }
        public Nip46EventDeduplicator? EventDeduplicator { get; init; }
        public byte[]? TransportPrivKey { get; init; }
        public IReadOnlyCollection<string>? LegacyAuthorizedClients { get; init; }
    }
}
