# DistributedVault — architecture (phase 1)

## Principles

- Everything happens on the client. Clouds only store opaque, encrypted, immutable blobs.
- A vault is a set of N replicas of each object at **different** providers.
- The virtual file system is a deterministic fold of an immutable **commit log**.
- Convergent state across multiple client nodes is achieved with Lamport clocks and
  last-write-wins per path — no central coordinator.

## Object layout

```
v1/{vaultId}/data/{sha256(ciphertext)}        # one encrypted blob per chunk
v1/{vaultId}/commits/{clock:D12}-{base64url(nodeId)}
```

Both keys and file names are opaque. Provider roots are configurable. A file is split into
chunks; the commit entry stores the ordered chunk list (hash, ciphertext size, plaintext size).
The effective chunk size is the smallest `Settings.MaxChunkSize` among all configured providers,
clamped to 64 KiB–64 MiB, with `DefaultChunkSize` as fallback. This guarantees that every replica
can store every chunk. Files that fit into one chunk use the original single-container layout,
and older entries without a chunk list are still readable.

### Data container format

```
"DVC1" | version | keyIdLen | keyId | wrappedDekLen | wrappedDek
       | baseNonce | chunkSize | [uint32 cipherLen | ciphertext+tag]...
```

- 256-bit random data encryption key (DEK) per container, wrapped by the master key.
- AES-256-GCM with a 96-bit nonce derived from a random base nonce plus a chunk counter.
- The master key is derived with PBKDF2-SHA512 (600k iterations) from `DV_VAULT_PASSPHRASE`
  and `DV_VAULT_SALT`, or supplied directly via `DV_VAULT_KEY`.
- `IEncryptionProvider` is public, so an Argon2id or hardware-backed implementation can be
  injected without changing the engine.

## Commit log and consistency

A commit contains `{ id, createdAt, changes[] }`. A change is either an upsert of a `FileEntry`
or a delete (tombstone). Commit ids are `(LamportClock, NodeId)` and define a total order.

`VaultState.Apply(commit)` compares incoming entry versions with the current ones. The higher
`(clock, nodeId)` wins. Applying the same set of commits in any order produces identical state.

- Tombstones are **never removed** in phase 1 (safe against long-offline nodes).
- The local state cache stores the watermark (last applied commit id) and the folded tree.
- `SyncAsync()` lists commits from all providers, downloads only ids newer than the watermark,
  verifies the decrypted commit id, and applies them in order.

## Write path

`WritePolicy.Async` (default):

1. Stream the plaintext into a local staging file; compute its SHA-256 and size.
2. Encrypt into a second staging file; use SHA-256 of the ciphertext as the container id.
3. Create a commit that references the container and advances the Lamport clock.
4. Encrypt and stage the commit.
5. Append one outbox record per provider for the data container and for the commit.
6. Apply the commit to local state and persist the state atomically.
7. Return. The `ReplicationWorker` uploads in the background.

The commit record carries `RequiresDataAck` semantics: the worker publishes a commit only after
the data container exists at **at least one** provider. Outbox records are durable, so a crash
does not lose the intent to replicate. Uploads are idempotent (immutable key) and re-checked
with `ExistsAsync` before retry.

`WritePolicy.All` / `Quorum` use the same pipeline but await acknowledgements inline; lagging
providers remain in the outbox.

## Read path

- Resolve the path in local state to a container hash.
- Start `GetAsync` on all healthy providers concurrently.
- Validate each response against the expected ciphertext SHA-256 **before** accepting it.
- The first valid response wins; remaining requests are cancelled.
- Decrypt, verify the plaintext SHA-256, and return a `Stream`.

Corrupted or slow replicas therefore never win the race.

## Integrity and self-repair

- Every object's key contains its ciphertext hash; commits are authenticated by AEAD and by id.
- A periodic repair pass computes the desired replica set for every live data container and
  every known commit, using deterministic provider selection (HMAC of vault id + key). Missing
  replicas are restored from any healthy source.
- Orphan objects older than `OrphanRetention` are garbage-collected.
- Issues (missing replicas, integrity failures, provider errors) are published via
  `IVault.IssueDetected` and are available in `GetStatusAsync()`.

## Extensibility

Implement `IStorageProvider` and register it with `AddDistributedVaultProvider<T>()`.
No engine changes are required. Built-in providers:

| Provider | Id | Transport |
|---|---|---|
| Yandex.Disk | `yandex` | REST (`cloud-api.yandex.net`), OAuth token |
| Google Drive | `gdrive` | REST (`www.googleapis.com/drive/v3`), bearer token |
| GitHub | `github` | Contents API (`api.github.com`), PAT, repo files |
| Local file system | `local` | files below the configured root |
| In-memory | custom | tests and fault injection |

## Authentication

Cloud providers resolve their token through `ITokenProvider`. `OAuthTokenProvider` either returns
a static token from `DV_PROVIDER_<ID>_TOKEN`, or — when `DV_PROVIDER_<ID>_REFRESH_TOKEN` is present —
exchanges it for an access token at the OAuth endpoint (built in for `gdrive` and `yandex`,
overridable via `RefreshTokens:Providers:<id>:TokenEndpoint`). Access tokens are cached with a
safety margin before expiry. On HTTP 401 the cached token is invalidated and the provider request
is retried once with a fresh token; if the refresh or retry fails, the error is surfaced to the
caller.

S3 is intentionally not implemented in phase 1.

## Known phase-1 limitations

- Chunked files are assembled in memory on read; deduplication across different files is not
  implemented (identical chunks of the same file are stored once).
- Deletes are not renamed/moved as atomic operations; a rename is a delete plus an upsert.
- Garbage collection of commits relies on the retention window; nodes offline longer than
  `OrphanRetention` should be re-seeded rather than trusted for GC decisions.
- The outbox is a JSON file guarded by a process-local lock; a multi-process single-node setup
  needs an inter-process lock (planned with the SQLite outbox in phase 2).
- GitHub Personal Access Tokens cannot be refreshed programmatically; they must be reissued when
  they expire.
- GitHub stores objects through the Contents API: maximum 100 MB per object, base64 overhead in
  memory, repository API rate limits, and each write creates a commit. The API does not return
  modification times, so orphan GC skips GitHub objects rather than guessing their age.
