# Changelog

All notable changes to this project are documented in this file.

The format is based on [Keep a Changelog](https://keepachangelog.com/en/1.1.0/)
and this project adheres to [Semantic Versioning](https://semver.org/spec/v2.0.0.html).

## [Unreleased]

### Added
- NuGet packaging: MIT `LICENSE`, package metadata, SourceLink, symbol packages and README.
- Meta-package `DistributedVault` with all production providers as dependencies.
- GitHub Actions workflow that builds, tests, packs and pushes on `v*` tags.

### Changed
- `PendingWrite` / `PendingKind` are now internal.

## [0.3.0] - 2026-11-27

### Added
- File chunking. Each chunk is an independently encrypted, content-addressed container.
- Per-provider `Settings.MaxChunkSize` (bytes) plus global `DefaultChunkSize`; the effective
  chunk size is the smallest configured value, clamped to 64 KiB–64 MiB.
- Commit entries now carry the ordered chunk list; old single-container entries remain readable.
- A commit is published only after **every** chunk is acknowledged by at least one replica.

## [0.2.2] - 2026-11-27

### Added
- `retry` CLI command and `IVault.RetryPendingAsync()` to re-enable replication records parked
  after repeated provider failures.

### Changed
- `FlushAsync` waits only for due replication records; CLI warns about remaining pending writes
  instead of blocking on records scheduled for a later retry.

## [0.2.1] - 2026-11-27

### Fixed
- CLI now flushes pending asynchronous replication before exiting (`IVault.FlushAsync`);
  `write`/`delete` accept `--flush-timeout` (default 120 seconds).
- GitHub provider accepts `GITHUB_TOKEN` / `GH_TOKEN` in addition to `DV_PROVIDER_GITHUB_TOKEN`.
- GitHub API errors now include the response body (e.g. GitHub's "Bad credentials" message).

## [0.2.0] - 2026-11-26

### Added
- GitHub provider backed by the Contents API, with configurable owner/repo/branch and PAT auth.
- The sample CLI registers the GitHub provider automatically when Owner/Repo are configured.
- Generic provider settings (`ProviderDefinition.Settings`) exposed through `IProviderSettings.GetSetting`.
- Unit tests for GitHub provider round-trip with a mocked HTTP handler.

### Changed
- Orphan GC skips objects whose provider does not report a modification time.

## [0.1.2] - 2026-11-26

### Fixed
- CLI now uses unambiguous named vault paths (`write <source> --path <logical-path>`,
  `read --path ... --out ...`); passing an OS path as a vault path is rejected with a clear error.
- Vault paths containing drive letters or rooted paths are rejected by `VaultPath.Normalize`.
- Command-line exceptions are reported as a single friendly message with exit code 2.

## [0.1.1] - 2026-11-26

### Fixed
- Actionable configuration errors for malformed `DV_VAULT_KEY` / `DV_VAULT_SALT`.
- Added a `keygen` CLI command that emits a valid base64 master key.
- Empty path prefix no longer throws during `ListAsync` / `GetStatusAsync`.

## [0.1.0] - 2026-11-26

### Added
- Initial replication-based vault implementation.
- Immutable encrypted containers, commit log with Lamport clocks and LWW conflict resolution.
- Asynchronous replication with a durable local outbox.
- Yandex.Disk and Google Drive providers (REST over `HttpClient`).
- Local file system and in-memory providers.
- Integrity verification, background synchronization and repair.
