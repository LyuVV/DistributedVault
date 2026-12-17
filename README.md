# DistributedVault

![DistributedVault](icon.png)

A client-side .NET 10 library for distributed storage of files and folders across multiple cloud
providers. All data is encrypted locally; providers only see opaque ciphertext blobs.

## Status

Phase 1: simple replication (N encrypted copies at distinct providers), asynchronous writes with
a durable outbox, race-the-fastest reads with integrity validation, background synchronization
and self-repair across multiple client nodes.

S3 support is intentionally not implemented yet.

## Projects

| Project | Purpose |
|---|---|
| `DistributedVault.Core` | Domain models and abstractions |
| `DistributedVault.Encryption` | PBKDF2 + AES-GCM envelope encryption |
| `DistributedVault.Engine` | Orchestration: read, write, sync, repair, replication worker |
| `DistributedVault.Providers.InMemory` | In-memory provider with fault injection for tests |
| `DistributedVault.Providers.LocalFileSystem` | Local folder provider |
| `DistributedVault.Providers.Yandex` | Yandex.Disk provider |
| `DistributedVault.Providers.GoogleDrive` | Google Drive provider |
| `DistributedVault.Providers.GitHub` | GitHub repository provider (Contents API) |
| `DistributedVault.Cli` | Sample command line application |

## Installation

```bash
dotnet add package DistributedVault
```

The meta-package brings the engine, encryption and all production providers. Individual packages
(`DistributedVault.Core`, `DistributedVault.Encryption`, `DistributedVault.Engine`,
`DistributedVault.Providers.LocalFileSystem`, `DistributedVault.Providers.Yandex`,
`DistributedVault.Providers.GoogleDrive`, `DistributedVault.Providers.GitHub`) can be installed
separately. `DistributedVault.Providers.InMemory` is intended for tests.

Targets `net10.0` only.

## Usage

```csharp
using DistributedVault.Engine;
using DistributedVault.Providers.GitHub;
using DistributedVault.Providers.GoogleDrive;
using DistributedVault.Providers.Yandex;

services.AddDistributedVault(configuration); // reads Vault:* and Encryption:* sections
services.AddDistributedVaultProvider<YandexDiskStorageProvider>();
services.AddDistributedVaultProvider<GoogleDriveStorageProvider>();
services.AddDistributedVaultProvider<GitHubStorageProvider>();

await using var vault = services.GetRequiredService<IVault>();
await vault.WriteFileAsync("docs/notes.txt", stream);
await using var read = await vault.OpenReadAsync("docs/notes.txt");
```

The sample CLI registers the GitHub provider automatically once `Settings.Owner` and
`Settings.Repo` are filled in.

`appsettings.json`:

```json
{
  "Vault": {
    "VaultId": "my-vault",
    "Copies": 3,
    "WritePolicy": "Async",
    "SyncInterval": "00:00:30",
    "RepairInterval": "00:05:00",
    "DefaultChunkSize": 8388608,
    "Providers": [
      { "Id": "yandex", "Root": "/DistributedVault" },
      { "Id": "gdrive", "Root": "" },
      {
        "Id": "github",
        "Root": "vault",
        "Settings": {
          "Owner": "my-user",
          "Repo": "my-vault-repo",
          "Branch": "main",
          "MaxChunkSize": 8388608
        }
      }
    ]
  },
  "Encryption": {
    "KeyId": "default",
    "Salt": "<base64 salt>"
  }
}
```

`Settings.MaxChunkSize` is the maximum container size a provider accepts, in bytes. The effective
chunk size for a write is the **smallest** value among all configured providers (falling back to
`DefaultChunkSize`), so every replica can store every chunk. Values are clamped to 64 KiB–64 MiB.
Files smaller than the effective chunk size still use a single container.

Secrets are read only from environment variables:

- `DV_VAULT_PASSPHRASE` + `DV_VAULT_SALT`, or a 32-byte base64 `DV_VAULT_KEY`
- `DV_PROVIDER_<PROVIDERID>_TOKEN` — a static token (for example `DV_PROVIDER_GITHUB_TOKEN`, a PAT with repository write access)
- For automatic OAuth refresh: `DV_PROVIDER_GDRIVE_REFRESH_TOKEN` / `DV_PROVIDER_YANDEX_REFRESH_TOKEN`
  plus `DV_PROVIDER_<ID>_CLIENT_ID` and `DV_PROVIDER_<ID>_CLIENT_SECRET`
- `DV_NODE_ID` (optional; otherwise persisted next to the state file)

When a refresh token is present, access tokens are obtained from the provider's OAuth endpoint,
cached until shortly before expiry, and refreshed automatically when a provider request gets
HTTP 401. The failed request is retried once with the new token; if the retry fails, the error is
surfaced. Without a refresh token the static token is used unchanged. GitHub PATs do not support
refresh and must be reissued manually.

OAuth endpoints are built in for `gdrive` (`https://oauth2.googleapis.com/token`) and `yandex`
(`https://oauth.yandex.ru/token`). Override them in configuration when needed:

```json
{
  "RefreshTokens": {
    "Providers": {
      "gdrive": { "TokenEndpoint": "https://example.test/token" }
    }
  }
}
```

Generate a valid master key with `DistributedVault.Cli.exe keygen`. `DV_VAULT_KEY` must be the
base64 output of that command — putting a plain passphrase into it causes a configuration error
with an actionable message. Alternatively use a passphrase plus a base64 salt, e.g.
`openssl rand -base64 16`.

The sample CLI uses a single local provider. Run it from the directory that should contain the
`.vault` folder:

Vault paths are **logical relative paths** (`docs/a.txt`), never OS paths. The local file is a
positional argument; the vault path is passed with `--path`:

```bash
dotnet run --project samples/DistributedVault.Cli -- write ./sample.txt --path docs/a.txt
dotnet run --project samples/DistributedVault.Cli -- list
dotnet run --project samples/DistributedVault.Cli -- read --path docs/a.txt --out ./restored.txt
dotnet run --project samples/DistributedVault.Cli -- delete --path docs/a.txt
```

`write` and `delete` wait for background replication before exiting (up to 120 seconds by
default). Use `--flush-timeout <seconds>` to change that.

## Build and test

```bash
dotnet build DistributedVault.slnx
dotnet test DistributedVault.slnx --collect:"XPlat Code Coverage"
```

## Known limitations

- `net10.0` only.
- Automatic refresh is implemented for OAuth providers (Google Drive, Yandex.Disk) when a refresh
  token and client credentials are supplied. Requests retry once after HTTP 401. GitHub PATs still
  require manual replacement.
- The `keyId` header is present, but key rotation is not implemented yet.
- The outbox is a JSON file with a process-local lock; two processes sharing one node are unsafe.

See `docs/ARCHITECTURE.md` for the full design and phase-1 limitations.
