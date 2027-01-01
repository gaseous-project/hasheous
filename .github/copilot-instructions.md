# Copilot instructions for the hasheous codebase

Use this to get productive fast. Follow the existing patterns in this repo over generic .NET advice.

- Always update this file in the same change when repository behavior, architecture, configuration, routing, authentication, migrations, background jobs, Docker, dependencies, APIs, or other cross-cutting development guidance changes. Keep the instructions current before considering the work complete.

- Repo layout
  - `hasheous/` .NET 10 web API + static UI; public endpoints and Swagger.
  - `service-orchestrator/` .NET 10 API hosting background orchestration and scheduled jobs.
  - `hasheous-lib/` Shared library: data access, config, auth, background tasks, models, migrations (embedded SQL).
  - `hasheous-cli/` CLI utilities.
  - NOTE (resource namespace): Embedded resources (SQL migrations, support data lists) now resolve under the assembly root namespace `hasheous_lib` (e.g. `hasheous_lib.Schema.hasheous-1004.sql`, `hasheous_lib.Support.Country.txt`). Use that prefix when adding new embedded resources; prior references using `hasheous.*` were refactored.

- Architecture & data flow
  - MariaDB/MySQL is the source of truth. On startup, schema is created/migrated via embedded scripts (see `hasheous-lib/Classes/Database.cs::InitDB`, scripts named `hasheous-####.sql`).
  - Data object edits now use a minimal `GetObjectStateForEdit` fetch instead of rebuilding the full object graph per signature while saving. Keep the object comparison focused on the persisted state and avoid rehydrating entire child graphs unless the code genuinely needs them.
  - Data object save-path mutations should be collected into a `List<Database.SQLTransactionItem>` and committed once via `ExecuteTransactionCMDAsync(...)` at the end of the edit. Keep reads, metadata lookups, and comparison logic outside the transaction; only the actual SQL writes should be batched.
  - Synthetic/generated data-object attributes (for example `SearchAliases`, `Country`, `Language`, `ROMs`, `DumpFile`) are not persisted rows in `DataObject_Attributes` and must be filtered out before handing any payload to `EditDataObject(...)`.
  - Signature data is ingested from DAT/XML (TOSEC/No-Intro/etc.) by the shared importer stack under `hasheous-lib/Classes/SignatureIngestors/` into `Signatures_*` tables.
  - `DownloadTools.CloneOrRefreshRepoAsync(...)` initializes submodules recursively when cloning and fetches, updates, resets, and cleans submodules recursively when refreshing a repository.
  - Signature import has been refactored around a pluggable importer contract: `IDATFileImport` defines `StageFiles()`, `ProcessFiles()`, and `ValidateFiles()`, and `SignatureIngestor.Register<T>()`/`GetRegisteredIngestors()` discover enabled importers and create queue items. Follow this pattern for new DAT/XML sources instead of hard-coding logic in `XML.cs`.
  - Signature game import still uses the bounded worker pool pattern (`MaxConcurrentImportWorkers`, currently 4) for processing games, but the surrounding importer lifecycle is now registry-driven rather than tied to a single XML implementation.
  - XML signature ingestion keeps country, language, platform, and publisher lookup IDs in process-wide concurrent caches. The caches are loaded once per process; cache misses use the shared lookup mutation lock before database insertion.
  - Signature ingestion now stores game names from `SortingName` and includes a one-time per-parser migration flag (`HasMigratedToSortingName_<ParserType>`) to migrate legacy name records while preserving alternate-name mappings.
  - Signature game records now also persist country/language variants on `Signatures_Games` (`Country`, `Language`), and migration logic updates legacy null-country rows plus links variant rows back to existing `DataObject_SignatureMap` entries.
  - Public API (versioned) handles lookups like `POST /api/v1/Lookup/ByHash` via `Classes/HashLookup` + `Classes/Database`.
  - Hash lookup performance: lightweight list/search callers should avoid forcing full child relation or metadata hydration; keep list responses to the minimal requested fields (`Publisher`, `Platform`, `Signatures`, etc.) and only load metadata/expanded attributes when the caller explicitly requests them. The `LookupController` response is intentionally cached for five minutes, which is acceptable because the raw signature lookup is already Redis-cached and repeated hash lookups are read-heavy and highly re-entrant.
  - Raw signature lookups are cached in `SignatureManagement.GetRawSignatures(...)` using a Redis key derived from the normalized hash model list; the result remains valid for a long TTL and should be reused before deeper object hydration work is performed.
  - Submission voting/reporting is handled by `hasheous-lib/Classes/Submissions.cs`: `AddVote(...)` resolves the target object by `DataObjectId` or hash lookup, validates source-specific IDs before inserting/updating `MatchUserVotes`, and `TallyVotes()` aggregates votes into the metadata map only when the vote threshold is reached and the metadata is not locked by manual/admin overrides.
  - Supporter recognition uses linked provider accounts stored in `UserSupporterLinks`, grants the provider-agnostic `Supporter` role when a linked provider reports a payment within the configured active window, and currently syncs OpenCollective through `hasheous-lib/Classes/Supporters/SupporterRecognitionService.cs`.
  - Insights logging records request method, endpoint path, execution time, and status on `Insights_API_Requests`; aggregated hourly/daily/monthly tables must preserve `endpoint_address` and `method` so reports can rank the busiest endpoints and identify CPU hotspots.
  - Remote IP resolution for Insights and dynamic rate limiting uses `Common.GetContextRemoteIP(HttpContext)` and reads `Connection.RemoteIpAddress` only. `UseForwardedHeaders()` may update that address only for configured trusted proxy IPs (`TrustedProxies` in `config.json` or the comma-separated `trustedproxies` environment variable); never read forwarding headers directly for identity or rate-limit partitioning.
  - Data object link previews are generated by `UseDataObjectDetailMetaInjection()` before static-file handling. Requests for `page=dataobjectdetail&type=...&id=...` replace the `<!--OG_INJECT-->` marker in `wwwroot/index.html` with Open Graph, Twitter, and canonical tags. Keep this path lightweight: query only the object plus Description, Logo, and AI Description attributes; prefer the normal description with AI Description as a fallback. Redis caches the injected fragment under `PageCache:{id}` for one hour, and failures must continue to the normal static page response. When an image hash is available, emit `/api/v1/images/og_<hash>.png` without first requiring a local disk file; that endpoint resolves disk, S3, or database image sources.
  - MCP is hosted on the public `hasheous` web API at `POST /api/v1/Mcp` (controller: `hasheous/Controllers/V1.0/McpController.cs`; shared processor: `hasheous-lib/Classes/Mcp/McpRequestProcessor.cs`).
  - MCP discovery is published at `GET /.well-known/mcp.json` (controller: `hasheous/Controllers/WellKnownController.cs`) and should point clients to the hosted MCP endpoint.
  - Redis (Valkey) provides caching if enabled (`Classes/RedisConnection`), otherwise an in-memory cache is used. `RedisConnection` shortens generated internal keys by preserving their logical prefix and MD5-hashing long key payloads.
  - Redis complex values are explicitly framed as `HRC` plus a one-byte format marker: `0` for UTF-8 JSON and `1` for Brotli-compressed JSON. Never infer a complex cache format from payload bytes. Primitive cache types (`string`, integer types currently supported by `RedisConnection`, `bool`, `double`, and `byte[]`) retain their direct handling; do not introduce byte-array caching without implementing a correct binary read/write path.
  - Cache reads fail open. Once a complex entry has been successfully read from Redis, delete and warning-log it when it is unframed, empty, uses an unknown format marker, cannot decompress, or cannot deserialize; return a cache miss so the caller can recreate it. Do not attempt deletion after a Redis communication failure, since the existing value must remain available when connectivity is restored.
  - `PurgeCache()` and `PurgeCache(prefix)` run against Redis database `0` and must remain compatible with the normal non-admin multiplexer. Do not use `FlushDatabaseAsync` unless `AllowAdmin` is explicitly enabled; enumerate keys and call `KeyDeleteAsync(RedisKey[])` in bounded batches (currently 500) instead of issuing one deletion command per key.
  - Metadata file caching now supports optional S3-compatible object storage fallback (including MinIO) via shared helpers in `hasheous-lib/Classes/S3StorageTools.cs` and `hasheous-lib/Classes/StorageFallbackResolver.cs`.
  - DataObject images use a disk/S3/database source fallback: new uploads are stored under `HasheousImages/<sha1>.<ext>` in S3 when enabled, lookups expose `ImageItem.ImageSource` (`Disk`, `S3`, or `Database`), and S3-backed image requests redirect to the configured public bucket URL. Daily maintenance migrates legacy local image files to S3 in chunks of 1000 only after the prior filesystem migration phase is finished; keep the database row as backward-compatible fallback storage.
  - Metadata proxy image and bundle routes use local-disk first, then S3 fallback, and fail open: if S3 is unavailable they fall back to existing provider fetch/build behavior without surfacing S3 errors to clients.
  - Metadata proxy redirect handling is centralized in `MetadataProxyController.ResolveRedirectFlag(bool? redirect)` so route methods do not implement per-endpoint redirect date logic.
  - Redirect policy cutover: for redirect-capable metadata routes, `redirect` remains optional (default false) until 2026-12-01 inclusive; from 2026-12-02 UTC onward redirect is forced on regardless of query input.
  - S3 redirect probes treat zero-length objects as non-redirectable to avoid handing clients empty downloads.
  - `ProxyCacheManager.DownloadAndCacheAsync(...)` now returns a tuple: `(ResolvedContentStream? ContentStream, string? LocalFilePath)`. Use `ContentStream` for responses and `LocalFilePath` when post-download cleanup is needed.
  - When serving cache reads from `ProxyCacheManager` (`ResolvedContentStream`), register the wrapper for response disposal (for example `HttpContext.Response.RegisterForDispose(resolvedStream)`) before returning `File(resolvedStream.Stream, ...)`; disposing only the inner stream can leak S3 response resources/file handles.
  - S3 uploads for newly downloaded/built files are scheduled on response completion (`HttpContext.Response.OnCompleted`) so client download latency is not blocked by object-store upload time.
  - Separation: the orchestration server exists to separate background tasks from the frontend web server. The frontend web server only services user requests; the orchestrator schedules and runs internal/background work (`QueueProcessor.QueueItems` in `service-orchestrator/Program.cs`). Note the orchestrator has no public endpoints, and should only be called by trusted web servers using the inter-host API key.

- Run & debug (local)
  - First run creates `~/.hasheous-server/config.json` (see `hasheous-lib/Classes/Config.cs`). MariaDB 11+ required; Redis optional.
  - App URLs: hasheous http 5220 / https 7157; orchestrator http 5140 / https 7023 (see each `Properties/launchSettings.json`).
  - `service-host` no longer hard-fails when `--reportingserverurl` is omitted; it logs to console-only mode and continues execution.
  - The VS Code `Service Host` launch profile runs `--service DailyMaintenance`; use that profile for local daily maintenance work rather than a signature-ingestion service.
  - VS Code tasks: build/publish/watch defined at root; common loop is the “watch” task on `hasheous/hasheous.csproj`.
  - Docker: `docker-compose-build.yml` brings up server, orchestrator, MariaDB, and Valkey. Healthcheck: `GET /api/v1/Healthcheck`.

- Configuration
  - File: `~/.hasheous-server/config.json` (auto-updated on startup by `Config.UpdateConfig()`). Env vars (used by Docker): `dbhost`, `dbuser`, `dbpass`, `igdbclientid`, `igdbclientsecret`, `redisenabled`, `redishost`, `redisport`, `reportingserverurl`, etc.
  - `TrustedProxies` is an optional list of exact proxy IP addresses allowed to supply `X-Forwarded-For` / `X-Forwarded-Proto`; it can also be set with the comma-separated `trustedproxies` environment variable. With no trusted proxy configured, forwarded headers are ignored and the connection peer address is used.
  - Dynamic request rate-limiter rules live in a separate file at `~/.hasheous-server/rate-limit-rules.json` (via `Config.RateLimitRulesFilePath`) and are reloaded every 5 minutes without restarting the server.
  - Rate-limit rule sets are sanitized on load: invalid or empty profiles are normalized, defaults are supplied, `PartitionBy` falls back to `remote-ip`, and the last known-good rules stay active if the file cannot be parsed.
  - Rate-limit profiles can configure `FixedWindow`, `SlidingWindow`, or both. `FixedWindow` supports `PermitLimit`, `WindowSeconds`, and `QueueLimit`; `SlidingWindow` adds `SegmentsPerWindow` (default 6) and uses the same permit/window/queue fields.
  - `CreateLimiterSet()` instantiates each configured limiter in `RequestRateLimiting.cs`; `TryAcquireAsync()` acquires them sequentially and permits the request only when every limiter grants a lease. Dispose any acquired leases and return the rejected limiter's `Retry-After` metadata on failure.
  - Profiles without either window setting remain backward compatible and default to `FixedWindow`. Keep focused coverage in `RateLimiterWindowTests` for sliding-only, fixed-only, and combined fixed/sliding rules.
  - See `docs/Rate Limiting.md` for the rule-file format and operational behavior.
  - Built-in webpage requests are exempt by design via a protected cookie + DPAPI-backed 7-day web session marker; API traffic must match explicit rate-limit profiles instead.
  - Rate-limit profile matching supports `remote-ip`, `origin`, `user-agent`, `path`, `method`, `user-id`, `user-roles`, and `header:<name>` partition keys, and rule matches use wildcard-safe pattern parsing rather than raw regex injection.
  - S3 config (`Config.S3StorageConfiguration`): `Enabled`, `Region`, `ServiceUrl`, `AccessKey`, `SecretKey`, `SessionToken`, `ForcePathStyle`, `DefaultBucket`, `ExternalUrl`; `Host` is computed as `ExternalUrl` when present, otherwise `ServiceUrl`, and is used for public image links.
  - Tiered cache policy config (`Config.CachePolicies` / config field `Policies`) controls proxy cache retention by content type and storage tier:
    - `Media`: local tier defaults to size-only retention; configured S3 tier defaults are not enforced by application maintenance.
    - `Bundles`: local tier defaults to 90-day max age; configured S3 tier defaults are not enforced by application maintenance.
    - `MinFreeDiskSpaceBytes` on local tiers triggers eviction even when size is under target if disk free space is low.
    - Application-managed S3 cache maintenance is disabled. Configure bucket lifecycle/expiration policies directly in S3 for object retention and cleanup; do not rely on `MaxAgeDays` or `MaxSizeBytes` for S3 cleanup.
  - S3 env vars: `s3enabled`, `s3region`, `s3serviceurl`, `s3accesskey`, `s3secretkey`, `s3sessiontoken`, `s3forcepathstyle`.
  - Supporter recognition env vars: `opencollectiveclientid`, `opencollectiveclientsecret`, `opencollectiveapitoken`, `opencollectivecollectiveslug`.
  - For MinIO and similar S3-compatible endpoints, use host-only `ServiceUrl` (for example `https://s3.mrgtech.net`) and typically set `ForcePathStyle = true`.
  - S3 fallback is effectively disabled when either `Enabled` is false or bucket/key inputs are missing.
  - Temporary metadata bundle workspace is configured via `Config.LibraryConfiguration.LibraryTemporaryBundlesDirectory` (defaults to `Path.Combine(Path.GetTempPath(), "Bundles")`).
  - Development mode disables client API key requirement by setting `Config.RequireClientAPIKey = false` in `hasheous/StartupExtensions.cs` (`ConfigureDevelopmentModeAsync`) and enables developer exception page.
  - GiantBomb: set `gbapikey` env var (or update config.json) to enable GiantBomb metadata ingestion & proxy; optional `BaseURL` override (defaults to `https://www.giantbomb.com/`).
  - SteamGridDB: set `sgdbapikey` env var (or update config.json -> `SteamGridDBConfiguration.APIKey`) to enable SteamGridDB metadata matching.

- API versioning & routing
  - Framework now uses `Asp.Versioning.Mvc` (via `Asp.Versioning.Mvc.ApiExplorer` 10.x). Project-level `global using Asp.Versioning;` makes attributes like `[ApiVersion("1.0")]` and `[MapToApiVersion("1.0")]` available without per-file imports.
  - Controllers use `[ApiController]`, `[ApiVersion("1.0")]`, `[Route("api/v{version:apiVersion}/[controller]/")]`.
  - Prefer using cache profiles: `"5Minute"` or `"7Days"` configured in `hasheous/Program.cs` (see `LookupController` usage).
  - Deprecated hash-lookup route note: `HashLookupController` and `POST /api/v1/HashLookup/Lookup` are no longer active. Use `LookupController` endpoints (for example `POST /api/v1/Lookup/ByHash`) for all hash lookup behavior.
  - Data object admin task endpoints are exposed on `DataObjectsController` for moderators/admins:
    - `GET /api/v1/DataObjects/{ObjectType}/{Id}/Tasks` returns all task records for the object.
    - `GET /api/v1/DataObjects/{ObjectType}/{Id}/Tasks/{TaskId}?resetTask=true` returns a single task and optionally resets it.
  - Rate limiter admin endpoint: `GET /api/v1/RateLimiter` (controller: `hasheous/Controllers/V1.0/RateLimiterController.cs`) is Admin-only and returns the currently loaded dynamic rules (`DynamicRateLimitManager.CurrentRules`). It is intentionally hidden from Swagger via `[ApiExplorerSettings(IgnoreApi = true)]`.
  - Submission/reporting routes are also admin/moderator scoped: `GET /api/v1/DataObjects/{ObjectType}/{Id}/SubmissionReport` returns the current match-submission summary, and user submit flows live under `hasheous/Controllers/V1.0/SubmissionsController.cs` via `POST /api/v1/Submissions/FixMatch`.
  - Swagger is enabled with custom schema IDs and API key security definitions.
  - MCP endpoint route: `POST /api/v1/Mcp` (JSON-RPC over HTTP). Keep MCP internet-facing endpoints in `hasheous` (not `service-orchestrator`).
  - Discovery route: `GET /.well-known/mcp.json` for client/server discovery metadata.
  - Metadata proxy file routes (`IGDB/Image`, `TheGamesDB/Images`, `GiantBomb/a/uploads`, `GiantBomb/images`, `ScreenScraper/media{endpoint}.php`, `TheGamesDB/Games/Images`, and `TheGamesDB/Platforms/Images`) may return either physical-file or stream-backed file results depending on cache source; do not assume `PhysicalFileResult` only when consuming these actions internally. These media endpoints do NOT require the `X-Client-API-Key` header and are marked with `[NoClientApiKeyNeeded()]`.
  - Redirect-capable metadata routes now accept nullable `redirect` query parameters (`bool?`) and should resolve behavior through `ResolveRedirectFlag(...)` rather than endpoint-specific defaults.
  - Metadata bundle route valid sources are currently `IGDB`, `TheGamesDB`, and `Screenscraper`.
  - ScreenScraper proxy routes are exposed under metadata proxy:
    - `GET /api/v1/MetadataProxy/ScreenScraper/jeuInfos.php` supports `gameid` or hash lookup (`crc`, `md5`, `sha1`) and can return JSON or XML via `output`. Requires `X-Client-API-Key`.
    - `GET /api/v1/MetadataProxy/ScreenScraper/systemesListe.php` returns cached/platform metadata from ScreenScraper integration. Requires `X-Client-API-Key`.
    - `GET /api/v1/MetadataProxy/ScreenScraper/media{endpoint}.php` proxies/caches media and rejects traversal-like media IDs. Does NOT require `X-Client-API-Key`.
  - MCP lookups are intentionally public: the hosted MCP controller uses `[AllowAnonymous]` rather than API key auth.
  - Hash lookup endpoints (`POST /api/v1/Lookup/ByHash`) enforce request payload limits: `MaxLookupPayloadBytes = 262_144` (256 KB) and `MaxLookupArrayItems = 40`. These are enforced via `[RequestSizeLimit]` and manual JSON array size validation before database queries run.
  - Hash lookup responses use a layered caching model: the ASP.NET action is decorated with a short `[ResponseCache(CacheProfileName = "5Minute")]`, while expensive signature resolution is cached in Redis at the `SignatureManagement` layer. Keep the HTTP cache in place for repeated identical reads, and avoid forcing `All` metadata expansion on list/search callers when a minimal result payload is sufficient.

- Auth & security
  - Identity cookies configured; roles/policies: Admin, Moderator, Member, "Verified Email". Roles are seeded on startup.
  - Role hierarchy: Admin > Moderator > Member. "Verified Email" is a status role (not hierarchical) automatically assigned/removed based on email confirmation status.
  - `Supporter` is also a status role (non-manual) that depends on `Member` and is automatically assigned/removed by supporter sync.
  - API keys:
  - User key header `X-API-Key` via `[Authentication.ApiKey.ApiKeyAttribute]` (`ApiKeyAuthorizationFilter` wired in `hasheous/Program.cs`) — identifies individual users and their actions.
  - Client key header `X-Client-API-Key` via `[Authentication.ClientApiKey.ClientApiKeyAttribute]` — identifies client apps (e.g., Gaseous, Romm); typically required when `Config.RequireClientAPIKey` is true.
  - MVC/API request rate limiting is enforced by the shared dynamic limiter in `hasheous-lib/Classes/RateLimiting/RequestRateLimiting.cs`; built-in webpage requests are always exempt and profiles can match on roles, origin, user agent, remote IP, and arbitrary headers from `rate-limit-rules.json`.
  - The rate limiter uses a sanitized ruleset, wildcard-safe pattern matching, and 429 responses with `Retry-After` metadata when a profile is exhausted; do not add untrusted regex patterns or mutate a live rules file without validating it first.
  - To exempt specific endpoints from client API key requirement, use `[Authentication.ClientApiKey.NoClientApiKeyNeededAttribute]` on the method. This is useful for public media endpoints that should not require authentication.
  - Inter-host API key for orchestrator calls (see `InterHostApiKey*` and registration in `service-orchestrator/Program.cs`) — security mechanism allowing multiple web server frontends (load-balanced) to securely call the orchestrator.
  - Admin user list endpoints should avoid per-user role lookups. Prefer a single grouped query against `Users`/`UserRoles`/`Roles`, cache the result briefly in Redis, and invalidate that cache after role mutations.

- Data access & migrations
  - Create a `new Classes.Database(Database.databaseType.MySql, Config.DatabaseConfiguration.ConnectionString)`.
  - Prefer async methods: `ExecuteCMDAsync`/`ExecuteCMDDictAsync`; use `await` in controllers/handlers. Avoid blocking sync calls unless there’s no async alternative.
  - For multi-step writes inside a logical edit, prefer building a transaction list and committing once with `Database.ExecuteTransactionCMDAsync(...)` rather than issuing many independent `ExecuteNonQuery` calls. This preserves atomicity and reduces repeated DB round-trips without rewriting the surrounding business logic.
  - Generated/synthetic attribute names should be represented as a dedicated non-persisted set (or an explicit allowlist/denylist helper) rather than hidden in a broad save-time filter. Keep the persistence rule close to the edit logic so future contributors do not accidentally persist read-only values.
  - Add new migration scripts in `hasheous-lib/Schema` as `hasheous-####.sql` with the next number.
  - Recent migration note: `hasheous-1034.sql` updates `Signatures_Games.Country`/`Language` to `VARCHAR(100)` and adds country-aware composite indexes for ingestion and game matching.
  - Recent migration note: `hasheous-1035.sql` updates `Signatures_Sources.Url` to nullable `VARCHAR(255)` (from text) so source links are bounded and easier to render safely in the UI.
  - Recent migration note: `hasheous-1036.sql` adds composite indexes on `Signatures_Roms` for (`GameId`, hashes, `IngestorVersion`) to improve multi-hash lookup performance.
  - Recent migration note: `hasheous-1037.sql` adds FullText indexes for signature search fields (`Signatures_Games.Publisher`, `Signatures_Platforms.Platform`, `Signatures_Roms.Name`).
  - Recent migration note: `hasheous-1038.sql` adds an index on `Users.NormalizedEmail` to support faster admin user list ordering/filtering.
  - Recent migration note: `hasheous-1039.sql` adds `IsBlockedFromMatching` BOOLEAN column to `DataObject` table (default 0) to allow excluding objects from automatic matching.
  - Recent migration note: `hasheous-1040.sql` adds `endpoint_address` and `method` columns to the aggregated `Insights_API_Requests_*` tables so the busiest-endpoints report can aggregate and rank hot routes without re-reading raw request logs.
  - Recent migration note: `hasheous-1041.sql` adds a composite index on `Task_Queue` (`task_name`, `status`) to support the task progress summary aggregation used by the task dashboard.
  - Recent migration note: `hasheous-1042.sql` adds the `UserSupporterLinks` table for provider-linked supporter accounts (see Supporter Recognition).
  - Recent migration note: `hasheous-1043.sql` adds a composite index on `Task_Queue` (`status`, `client_id`, `create_time`) to support the `ClientGetTask` polling query (see Background jobs: task worker polling).
  - Migration `hasheous-1045.sql` seeds `localisation_languages` with a snapshot of .NET 10 cultures from ICU. `id` is the culture name (not the non-unique LCID), `Code` is the language code, and region fields are null for neutral cultures; numeric region codes and three-letter language codes are possible. `Direction` stores the integer values of `LocalisationItem.LanguageDirection` (0 for left-to-right, 1 for right-to-left), derived from each culture's `TextInfo.IsRightToLeft` (including script variants). The snapshot does not automatically track future ICU updates.
  - Embedded migration & support file manifest names now start with `hasheous_lib.Schema.` or `hasheous_lib.Support.`. After adding a file, ensure Build Action = EmbeddedResource and verify with `Assembly.GetExecutingAssembly().GetManifestResourceNames()` if debugging mismatches.
  - `Database.ExecuteTransactionCMDAsync`/`ExecuteTransactionCMD` capture a result set from any statement in the list that is a `SELECT` or that ends with a MariaDB `RETURNING` clause (detected via `CommandProducesResultSet(...)` in `hasheous-lib/Classes/Database.cs`). `RETURNING` support varies by statement/version: `DELETE ... RETURNING` works from MariaDB 10.0.5 and `INSERT ... RETURNING` from 10.5, but `UPDATE ... RETURNING` only works from MariaDB 13.0 — newer than this project's supported MariaDB 11+ minimum, so do not rely on `UPDATE ... RETURNING` in application code; use a follow-up equality `SELECT` in the same transaction instead (see Background jobs: task worker polling).

- Caching
  - Use `hasheous.Classes.RedisConnection.GenerateKey(prefix, keyObj)` and `PurgeCache(prefix)`. Redis enabled when `Config.RedisConfiguration.Enabled`.
  - When caching admin/moderation lists or other high-read low-churn data, keep TTLs short and explicitly invalidate on writes that change the result set.
  - For ordinary cache reads, call `GetCacheItem<T>()` directly and use a `null`/default result as the miss signal to avoid an `EXISTS` plus `GET` round trip. Keep `CacheItemExists()` only where callers deliberately cache `null`-equivalent state and need to distinguish presence from a miss.
  - Redis serialization and framing behavior is covered by `hasheous-lib.Tests/RedisConnectionTests.cs`; extend those tests for any new primitive type, payload format, compression rule, or invalidation behavior.

- Background jobs
  - Add/adjust scheduled tasks in `service-orchestrator/Program.cs` under `QueueProcessor.QueueItems` (e.g., `FetchIGDBMetadata`, timings are minutes).
  - GiantBomb: when `Config.GiantBomb.APIKey` is present a `FetchGiantBombMetadata` job is queued (default 10080 minutes / 7 days) to refresh GiantBomb platform/game/image data.
  - ScreenScraper: `FetchScreenScraperMetadata` is queued every 1440 minutes (24 hours). It reads cached metadata JSON under `Config.LibraryConfiguration.LibraryMetadataDirectory_Screenscraper/games` and imports records through `XML.XMLIngestor.ImportDatRecord(...)`.
  - Hourly maintenance runs proxy cache policy maintenance via `ProxyCacheManager.RunMaintenanceAsync()` for local-disk cleanup only. S3 object cleanup is disabled; manage retention with lifecycle policies on the S3 bucket.
  - Queue task refactor: obsolete blocking entries `GetMissingArtwork` and `MetadataMatchSearch` were removed from metadata fetch task `Blocks` lists. Don’t rely on them for future coordination.
  - Supporter recognition sync is scheduled through `QueueItemType.SyncSupporterStatus` in `service-orchestrator/Program.cs`; wire new provider sync tasks through both `hasheous-lib/Classes/ProcessQueue/ProcessQueue.cs` and `service-host/Program.cs`.
  - Data object metadata guard: `DataObjects.DataObjectMetadataSearch(objectType, id?, ForceSearch)` uses an atomic file lock under `~/.hasheous-server/Data/Metadata/Hasheous/DataObjectFlags`, keyed by object type and object ID, so batch and single-object searches contend on the same object lock.
  - Metadata search tasks are launched concurrently per metadata source. The per-run `jobId` must be unique, the bounded return guard is controlled by `maxWaitSeconds` (currently 4), and `finalise()` must wait until every launched task has completed before running.
  - Guard behavior details: lock acquisition uses create-new semantics (`FileMode.CreateNew`) and keeps the lock handle open through provider completion and finalization. If provider work outlives the 4-second caller wait, the background continuation retains and releases the lock after that work finishes; lock-file collisions cause immediate skip/return.
  - Stale lock policy: active lock files refresh their last-write timestamp every 5 minutes. Files whose lease has not been refreshed for 1 hour are treated as stale, deleted, and retried, allowing recovery after a crashed process without expiring long-running active searches.
  - Task worker polling: `ClientManagement.ClientGetTask(...)` (backing `GET`/POST task-worker endpoints in `TaskWorkerController`) assigns pending/re-claimable `Task_Queue` rows to a polling client using a single `UPDATE Task_Queue ... WHERE id IN (SELECT ... FOR UPDATE SKIP LOCKED) ...` statement, followed by a cheap equality `SELECT ... WHERE client_id = @client_id AND status = @status AND start_time = @start_time` in the same transaction to fetch the just-assigned rows back. Keep it this way — running the capability/status filter twice per poll (once to lock, once to re-identify) is the main cause of Kestrel command-timeout errors under concurrent client polling; `UPDATE ... RETURNING` is not an option here since MariaDB only added it in 13.0, newer than this project's supported MariaDB 11+ minimum. Rely on the `idx_task_queue_status_client_createtime` index (`status`, `client_id`, `create_time`) added in `hasheous-1043.sql` when extending this query.
  - Localisation imports query tasks by supported task-name columns, then filter the deserialized `Parameters` dictionary in memory. An English import resets all localisation tasks; a non-English base-language import resets its regional variants, while regional imports do not reset other tasks.

- JSON & serialization
  - System.Text.Json and Newtonsoft are both configured: enums-as-strings, nulls ignored, max depth 64, indented output (Newtonsoft).

- Examples to copy
  - Healthcheck: `hasheous-lib/Controllers/HealthcheckController.cs` → `[AllowAnonymous]`, versioned route, `Ok()`.
  - Lookup: `hasheous/Controllers/V1.0/LookupController.cs` shows async handlers, request models, cache usage, and the timeout pattern.
  - Account management: `hasheous/Controllers/V1.0/AccountController.cs` shows authenticated endpoints with `[Authorize]`, user context access via `_userManager.GetUserAsync(User)`, and role management patterns.
  - Data object task access/reset: `hasheous/Controllers/V1.0/DataObjectController.cs` shows admin/moderator task endpoints and optional task reset flow.
  - Email verification: Account controller demonstrates automatic role assignment (`UpdateVerifiedEmailRole()`) and secure user-specific operations.

- Gotchas
  - Large uploads are allowed (Kestrel/FormOptions set to max); ensure proxies forward `X-Forwarded-*` (already configured).
  - Keep XML docs for Swagger (`IncludeXmlComments` expects generated XML files from the projects); build output paths are `bin/Debug/net10.0/` (not net8.0).
  - Swagger filter custom implementations: framework now uses Swashbuckle 10.x, which brings `Microsoft.OpenApi` 2.x. Schema types are `JsonSchemaType` flags (e.g., `JsonSchemaType.String | JsonSchemaType.Null` for nullable strings), examples use `JsonNode` instead of `OpenApiObject`/`OpenApiString`, and tag/security references use `OpenApiTagReference`/`OpenApiSecuritySchemeReference` instead of embedding objects directly. See `hasheous-lib/Classes/SwaggerLookupRequestBodyFilter.cs` and `SwaggerIDocumentFilter.cs` for reference implementations.
  - Swagger auth requirements now account for both direct attributes and service filters (`[ServiceFilter(...AuthorizationFilter)]`) when determining required API key schemes. The `AuthorizationOperationFilter` also checks for `[NoClientApiKeyNeeded()]` and excludes endpoints with this attribute from the "Client API Key" security requirement. If you add security filters via service filters, ensure `AuthorizationOperationFilter` continues to recognize them.

If something is unclear or missing (e.g., additional services, tests, or new auth flows), ask and this guide can be refined.

## Quick how‑tos
- Add a new API endpoint
  - Create a controller under `hasheous/Controllers/V1.0` with `[ApiController]`, `[ApiVersion("1.0")]`, `[Route("api/v{version:apiVersion}/[controller]/")]`.
  - API version attributes (`[ApiVersion]`, `[MapToApiVersion]`) are available globally via project-level `global using Asp.Versioning;` — no per-file using directive needed.
  - Reuse cache profiles via `[ResponseCache(CacheProfileName = "5Minute")]` or `"7Days"`.
  - Protect with `[Authentication.ApiKey.ApiKeyAttribute]` or `[Authentication.ClientApiKey.ClientApiKeyAttribute]` when needed.
  - If an endpoint protected with `[Authentication.ClientApiKey.ClientApiKeyAttribute]` should not require the key (e.g., public media endpoints), add `[Authentication.ClientApiKey.NoClientApiKeyNeededAttribute]` to exempt it.
  - For authenticated endpoints, use `[Authorize]` and access user context via `_userManager.GetUserAsync(User)`.
  - Use `new Classes.Database(Database.databaseType.MySql, Config.DatabaseConfiguration.ConnectionString)` and `ExecuteCMD/ExecuteCMDDict` for DB work.
  - If caching, build keys with `hasheous.Classes.RedisConnection.GenerateKey(prefix, keyObj)`.

- Add or update MCP tools
  - Keep transport-specific protocol handling thin (`McpController` for HTTP, `hasheous-cli` for stdio).
  - Implement tool behavior in shared processor code: `hasheous-lib/Classes/Mcp/McpRequestProcessor.cs`.
  - For hosted MCP, keep the endpoint public with `[AllowAnonymous]` and route under `api/v{version:apiVersion}/Mcp`.
  - Keep the discovery manifest in `WellKnownController` aligned with actual MCP endpoint URL, auth mode, and tool metadata.
  - Update `README-MCP.MD` and `README.MD` MCP link when adding/changing methods/tools.

- Add a background job
  - Edit `service-orchestrator/Program.cs` and add a `QueueProcessor.QueueItem(QueueItemType.YourItem, <minutes>, false)` to `QueueProcessor.QueueItems`.
  - Implement a task class under `hasheous-lib/Classes/ProcessQueue/` that follows the `IQueueTask` contract (`Blocks` + `ExecuteAsync(object? options = null)`) and matches the existing queue-item patterns.
  - Wire the queue item into both dispatchers: `hasheous-lib/Classes/ProcessQueue/ProcessQueue.cs` and `service-host/Program.cs` so orchestrator and one-off service-host execution can resolve the task.
  - Prefer reusing shared helpers in `hasheous-lib/Classes/Common.cs` and provider-specific downloaders under `hasheous-lib/Classes/Metadata/*/MetadataDownload.cs` when adding new metadata fetchers rather than duplicating download/parse logic.

- Add a DB migration
  - Create `hasheous-lib/Schema/hasheous-####.sql` using the next available number; `InitDB()` applies scripts in order and bumps `schema_version`.
  - When referencing a migration or support text file at runtime, construct resource names with `hasheous_lib.Schema.` / `hasheous_lib.Support.` prefixes.

- Use the lookup timeout pattern
  - See `LookupController.LookupPost`: `Task.WhenAny(..., Task.Delay(TimeSpan.FromSeconds(10)))` and set `Retry-After = 90` on 503 responses.
  - Interactive hash lookup metadata searches use a short `Task.Delay(TimeSpan.FromSeconds(2))` guard to keep UI-driven requests responsive.
  - That guard must not serialize provider work: launch metadata tasks concurrently, return promptly if the guard expires, and let the outstanding tasks finish before finalising the run.

- Raw-body POST endpoints and Swagger documentation
  - `LookupPost` (`POST /api/v1/Lookup/ByHash`) accepts a raw JSON body instead of a bound model parameter. The action reads `Request.Body` directly via `StreamReader` and calls `JsonDocument.Parse(...)` manually.
  - This avoids ASP.NET Core model binding requiring a named form/query field; the body can be a JSON object `{"crc":"..."}` or a JSON array `[{"crc":"..."},{"md5":"..."}]`. A quoted JSON string containing an object/array is also accepted.
  - `LookupController` validates request payloads manually and rejects explicit zero-byte hashes with `400 Bad Request` before the database lookup runs.
  - Because there is no bindable parameter, Swagger cannot infer the request body automatically. Use an `IOperationFilter` to inject the `OpenApiRequestBody` manually for such actions. The filter `LookupRequestBodyOperationFilter` in `hasheous-lib/Classes/SwaggerLookupRequestBodyFilter.cs` is the reference implementation; register it with `options.OperationFilter<LookupRequestBodyOperationFilter>()` in `StartupExtensions.cs`.
  - When adding other raw-body endpoints, follow this same pattern: read body manually in the action and add a dedicated `IOperationFilter` for Swagger documentation.

## Signature lookup behavior
- `SignatureManagement.GetRawSignatures(...)` excludes zero-size ROM signature rows by default (`Signatures_Roms.Size > 0`) before hash-condition matching.
- `SignatureManagement.GetRawSignatures(...)` validates input models (non-null, non-empty array) and throws `ArgumentException` on invalid input. This ensures failed input validation is caught early rather than at the database layer.
- `SignatureManagement.GetRawSignatures(...)` constructs SQL clauses efficiently using `StringBuilder` to reduce allocations, especially important when building complex multi-model AND logic.
- `SignatureManagement.GetRawSignatures(...)` now caches the lookup result in Redis under a normalized hash-model key, and callers should keep that short-circuit in place before any expensive per-object hydration or metadata expansion is triggered. This is the main hot-path optimization for `POST /api/v1/Lookup/ByHash`.
- `LookupController` now rejects explicit zero-byte hashes early for both raw-body `POST /api/v1/Lookup/ByHash` and direct `GET /api/v1/Lookup/ByHash/{hash}` routes, returning `400 Bad Request` rather than querying the signature database.
- Keep the non-zero-size filter when extending hash lookup SQL unless a feature explicitly requires zero-byte signatures.
- `SignatureManagement.BuildGameItem(...)` currently populates both singular and plural dictionary properties for compatibility: `Country` and `Countries`, `Language` and `Languages`.
- Data object signature listing for games includes `Signatures_Games.Country`; frontend game signature labels/suggestions append country text in `wwwroot/pages/dataobjectdetail.js` and `wwwroot/pages/dataobjectedit.js`.
- `Common.TrimSignatureGameName(...)` normalizes a signature game name before the `ForceSearch` data object name search in `HashLookup.PerformLookup(...)`: it strips ScreenScraper's `ZZZ(notgame):` non-game prefix, removes trailing version/revision numbers, then drops any parenthetical suffix. The prefix must be removed before the parenthesis trim, otherwise every ScreenScraper non-game entry collapses to the name `ZZZ` and they all match a single data object per platform.
- Text search on signature names now uses FullText `MATCH ... AGAINST` with boolean-prefix tokens for partial matches (for example `archer maclean` becomes `+archer* +maclean*`). Prefer this pattern over `LIKE '%...%'` when the column has a FullText index.

### Multi-hash lookup (new behavior)
- `GetRawSignatures(...)` accepts an array (`List<HashLookupModel>`) where each element can include one or more hash fields (CRC/MD5/SHA1/SHA256).
- Within each `HashLookupModel`, every provided hash field is evaluated as an `AND` group, and each field comparison also accepts an empty/null database value as a fallback.
- Across the array, each element is enforced as an `AND` requirement against the same game id using per-model `EXISTS` clauses bound to `view_Signatures_Games.Id`.
- Practical effect: every array element must resolve for the same `GameId`, and every populated hash field inside each element must succeed for that element to pass.
- `modelCount` is used for uniquely-named SQL parameters and subquery aliases (for example `@sha256{modelCount}`, `sr_model{modelCount}`) to avoid collisions across models.

### DataObject matching blocks (new behavior)
- `DataObject` model now includes `IsBlockedFromMatching` boolean field to allow manual exclusion of objects from automatic hash-to-metadata matching.
- `HashLookup.PerformLookup(bool userInteractiveSession = false, bool applyMatchingBlocks = false)` now accepts `applyMatchingBlocks` parameter (defaults to false).
- When `applyMatchingBlocks = true`, the lookup skips any discovered signatures that map to a DataObject with `IsBlockedFromMatching = true`.
- Frontend (Game detail page): `IsBlockedFromMatching` is displayed as read-only when viewing games; edit page exposes it as a checkbox labeled "Blocked from Matching" to allow users to prevent automatic metadata matching for specific games.
- Use case: allows moderators/admins to block problematic games from being auto-matched (e.g., for duplicate/incorrect mappings) while keeping the object in the system.
- Database: `DataObject.IsBlockedFromMatching` persists the blocking state; backend enforces the block during lookups when the flag is enabled.

### Metadata match method controls (new behavior)
- `BackgroundMetadataMatcher.MatchMethod.NonAutomatic` is a persisted mapping state that keeps the current metadata mapping but prevents background metadata searches from replacing it.
- `NonAutomatic` is accepted by the trusted edit/save path alongside `NoMatch`, `Automatic`, and `AutomaticTooManyMatches`; unsupported client values fall back to `ManualByAdmin`.
- Community submission tallying may update mappings marked `NonAutomatic` without requiring three winning votes, matching the `NoMatch` exception. Manual, admin-manual, and voted mappings retain their protected behavior.
- The data-object edit UI presents `No Change`, `Automatic Match`, `Disable Automatic Match`, and `Manual` choices per metadata source. `No Change` leaves the existing mapping and match method untouched.
- When `Automatic` is selected without a metadata id, normalize the mapping to `NoMatch`. The controller passes `trustModelMetadataSearchType = true` to `EditDataObject(...)` so explicit match-method choices are validated and persisted.

- Correlation & logging
  - Middleware sets `CallContext` values (CorrelationId, CallingProcess, CallingUser); orchestrator also returns `x-correlation-id` header.

### Object property hashing (new utility)
- Helper: `ComputeObjectPropertyHash(object obj, string? algorithm = "SHA256", string[]? ignoredProperties = null)` (added in shared library).
- Purpose: lightweight deterministic fingerprint of an object's public instance property values (ordered alphabetically) for change detection / cache keys.
- Behavior:
  - Null object => empty string.
  - Properties read via reflection; enumerable (non-string) values flattened as `[item1,item2,...]` using `ToString()` per element.
  - Null property values serialized as `<null>`.
  - Optionally ignore specific property names (case-insensitive) to exclude volatile fields (timestamps, etc.).
  - Not a deep graph cryptographic signature; avoid for security decisions.
- Usage examples:
  - Cache key: `var key = RedisConnection.GenerateKey("DataObjectFingerprint", ComputeObjectPropertyHash(model, ignoredProperties: new[]{"UpdatedDate"}));`
  - Change detection: persist last hash and compare before writing/invalidating heavy derived data.
- Guidelines:
  - Keep ignored lists small; if many fields are excluded consider crafting a purpose-built DTO instead.
  - For large collections, ensure ordering is deterministic before hashing (sort if source order can vary).

### Strong name matching (new utility)
- Helpers: `Common.GetStrongNameMatchScore(string candidate, string? resultName)` and `Common.IsStrongNameMatch(string candidate, string? resultName)`.
- Purpose: conservative automatic name matching for metadata search results, with typo tolerance and token awareness.
- Behavior:
  - Tokenizes both sides and adds numeric shorthand variants (for example `c64` -> `64`).
  - Pulls parenthetical aliases from result names (for example `Commodore 65 (C64)` also matches alias tokens).
  - Requires every candidate token to map to a result token with exact or near-exact matching.
  - Uses Levenshtein-based token scoring and penalizes unmatched extra result tokens/large length differences.
  - Returns high score for exact matches; automatic acceptance threshold currently uses `>= 8` in SteamGridDB matching.
  - IGDB game matching uses it for a full text search (`Games.SearchType.search`) that returns a single game, since that search matches on any shared word. Single results of the `where` searches are accepted without it: those already match the searched name against the game's name, alternative names or localised names.

- Email verification system
  - "Verified Email" role is automatically assigned/removed based on `user.EmailConfirmed` status.
  - Use `UpdateVerifiedEmailRole(user)` pattern after email confirmation changes.
  - `ProfileBasicViewModel.EmailConfirmed` provides frontend email status.
  - Frontend: use `postData()` for authenticated API calls (handles CSRF tokens and cookies).

## Maintenance
- A PR guard (`.github/workflows/copilot-instructions-guard.yml`) fails when architecture/config files change without updating this file; it prints hints via `.github/scripts/copilot-instructions-help.sh`.
  - Always update this file when: resource namespace conventions change (e.g., `hasheous_lib.*` migration), new cross-cutting utilities like `ComputeObjectPropertyHash` are added, queue coordination semantics are modified, MCP routing/tooling/auth changes, DataObject model or lookup behavior changes, or major framework/dependency updates occur (e.g., .NET version bumps, Swagger/OpenAPI package upgrades). This applies to every repository change that alters or documents project behavior; do not defer the update.
  - Dependency bumps: update shared and service project manifests together, preserve compatible `Microsoft.AspNetCore.*` and `Microsoft.Extensions.*` versions, and verify the restore/build/test surface (`dotnet restore`, `dotnet build`, and focused tests) rather than changing only the package shown in a diff.
  - GitHub Actions workflows: pin third-party actions to an immutable release commit SHA with the release tag as a comment (for example `actions/checkout@<sha> # v7.0.1`). Use `contents: read` and add `packages: write` only to workflows that publish packages or images to GHCR with `GITHUB_TOKEN`.
- Current repo workflow note: when adding or changing a background job or metadata source, update the orchestrator schedule, the shared queue dispatcher, and the service-host task wiring in the same change. Do not leave one side of the task chain resolving the work while the other still expects the old entry or blocked dependency set.
- Schema, cache, and API-contract changes are cross-cutting: when a change alters persisted tables, Redis/cache keys, or response payloads, update the matching controller/service logic, any UI callers, and relevant docs/examples in the same PR so the contract remains coherent across the stack.

## API key usage examples
- User API key (header `X-API-Key`):
  - curl example:
    - GET lookup: `curl -H "X-API-Key: <USER_KEY>" "https://localhost:7157/api/v1/Lookup/ByHash/md5/<md5>"`
    - POST lookup: `curl -H "X-API-Key: <USER_KEY>" -H "Content-Type: application/json" -d '{"MD5":"...","SHA1":"..."}' "https://localhost:7157/api/v1/Lookup/ByHash"`
- Client API key (header `X-Client-API-Key`): include the header on client-protected endpoints when `Config.RequireClientAPIKey` is true.
- Authenticated endpoints (Account management): use cookie-based authentication with CSRF protection via `postData()` function in frontend.

## Ingestion paths (local)
- Place DAT/XML files under `~/.hasheous-server/Data/Signatures/`:
  - TOSEC: `TOSEC/`
  - No-Intro: `NoIntro/DAT/` and `NoIntro/DB/`
  - MAME Arcade: `MAME Arcade/`
  - MAME Mess: `MAME MESS/`
  - Redump: `Redump/`

  ## Libretro signature import
  - Importer: `hasheous-lib/Classes/Metadata/libretro/MetadataDownload.cs` (`DownloadManager`), registered with `SignatureIngestor` through a module initializer.
  - The shared DAT importer registry creates its signature-ingestion queue item; do not add a duplicate schedule or dispatcher entry for this importer. It refreshes every 10080 minutes (7 days).
  - Staging refreshes `https://github.com/libretro/libretro-database.git` (`master`) under `LibraryMetadataDirectory_libretro`, then copies a curated set of DAT files and matching metadata DATs from the repository's `dat/` and `metadat/` directories into `LibrarySignaturesDirectory/libretro/`.
  - Post-import data is exported under `LibraryMetadataDirectory_libretro/exported_metadata/`. `ApplyDATMetadata(...)` applies Libretro `flags.genre` values as `GameGenre` tags to matching game objects, replacing existing tags assigned by Libretro.

## Redump metadata
- Downloader class: `hasheous-lib/Classes/Metadata/Redump/MetadataDownload.cs`.
- Redump host migration: use `https://redump.info` as the base host (`BaseUrl`) and `https://redump.info/downloads/` for platform listing.
- HTML parsing expectation: platform rows are parsed from the first `div.downloads-table-scaler` table; links are selected by anchor label (`DAT + Serial/Version` and `Cuesheets`) instead of fixed table-column positions.
- URL handling: relative Redump links should be expanded with `BaseUrl`; avoid hardcoded `https://redump.info` URLs or appending legacy query suffixes manually.

## LaunchBox metadata
- Background task: `QueueItemType.FetchLaunchBoxMetadata` (implemented under `hasheous-lib/Classes/ProcessQueue/Tasks/FetchLaunchBoxMetadata.cs`).
- Downloader/importer entrypoint: `hasheous-lib/Classes/Metadata/LaunchBox/MetadataDownload.cs` (`DownloadManager`).
- Import helper: `hasheous-lib/Classes/Metadata/LaunchBox/XmlModelImporter.cs`.
  - Supports streaming XML import via `ImportXmlMultipleModelsAsync(...)` to avoid loading large files fully into memory.
  - Generates SQL tables from model scalar properties.
  - Supports identity handling (`Id` auto-increment when configured as identity and not included in inserts).
- Model locations: `hasheous-lib/Classes/Metadata/LaunchBox/Models/*.cs`.
- AI description enrichment:
  - Game description/tag jobs can now pull LaunchBox `Game.Overview` when metadata source is `LaunchBox`.
  - Platform description/tag jobs can now pull LaunchBox `Platform.Notes` by parsing slug text from immutable ids (`<id>-<slug>`).
  - Source payload key is `Source_LaunchBox`; include this when extending AI task source aggregation logic in `hasheous-lib/Classes/TaskManagement.cs`.

### LaunchBox ForeignKey conventions
- Attribute: `hasheous-lib/Classes/Metadata/ForeignKeyAttribute.cs`.
- Untyped FK usage (lookup table auto-created):
  - `[ForeignKey("Company")]`
  - Creates/uses a simple `{Id BIGINT AUTO_INCREMENT, Name VARCHAR(255) UNIQUE}` table.
- Typed FK usage (references an existing imported table):
  - Use the explicit constructor with lookup/id columns:
    - `[ForeignKey("Game", typeof(GameModel), "Name", "Id")]`
  - For typed FKs, lookup/id columns are required and validated against the referenced model type.
- FK-tagged source properties are expected to be `string` values (lookup keys from XML).
- FK-tagged destination columns are persisted as `BIGINT` IDs.
- Blank/whitespace FK values are normalized to `NULL` during insert.

### LaunchBox model-defined indexes
- Index definitions are declared on models via static `GetIndexes()` returning `IEnumerable<ModelIndexDefinition>`.
  - Definition type: `hasheous-lib/Classes/Metadata/ModelIndexDefinition.cs`.
  - Helpers support both single and composite indexes:
    - `ModelIndexDefinition.Single(...)`
    - `ModelIndexDefinition.Composite(...)`
- Indexes are created by `XmlModelImporter.EnsureIndexesAsync(...)` after table creation.
- Guardrails:
  - Index names and columns are sanitized.
  - Referenced columns must exist on the model/table.
  - Existing indexes are detected via `information_schema.statistics` and skipped.
- MySQL key length safety:
  - For `string` columns (stored as `LONGTEXT`), index creation uses prefix length `(191)` automatically (for example ``Name(191)``) to avoid `Specified key was too long` errors on MariaDB/MySQL.

## ScreenScraper metadata
- Background task: `QueueItemType.FetchScreenScraperMetadata`.
- Local cache source: `~/.hasheous-server/Data/Metadata/ScreenScraper/games` (resolved from `Config.LibraryConfiguration.LibraryMetadataDirectory_Screenscraper`).
- Import path: cached JSON files are parsed with `gaseous_signature_parser` (ScreenScraper parser mode), language/country short codes are normalized via `Common.GetNameByCode(...)`, then records are imported using `XML.XMLIngestor.ImportDatRecord(...)`.
- Blocking behavior: this task blocks `QueueItemType.SignatureIngestor` while it runs.
- Metadata proxy parity endpoints now include:
  - `jeuInfos.php` response shaping (matching ScreenScraper style) with support for `gameid` and hash-based fallback lookup (`crc`/`md5`/`sha1`).
  - `systemesListe.php` for platform listing.
  - `media{endpoint}.php` for media passthrough with cache-first behavior via `ProxyCacheManager`.
- Cache miss sentinel handling: when ScreenScraper media download succeeds but the cached payload is tiny (`ContentLength <= 7`), treat it as a provider "not found" marker, dispose stream, delete the cached local file, and return `404`.
- Bundle support now includes ScreenScraper via `GET /api/v1/MetadataProxy/Bundles/Screenscraper/{GameID}.bundle`, with game metadata plus media files sourced from ScreenScraper payloads.
- Sensitive ScreenScraper query credentials (`devid`, `devpassword`, `ssid`, `sspassword`, `softname`) are stripped from rewritten media URLs before responses are returned.

## SteamGridDB metadata
- Provider class: `hasheous-lib/Classes/Metadata/SteamGridDB/IMetadata_SteamGridDB.cs` (`MetadataSteamGridDB : IMetadata`).
- Source enum: `MetadataSources.SteamGridDb` is now part of the metadata search source set.
- Enablement: provider is enabled only when `Config.SteamGridDBConfiguration.APIKey` is populated (from `sgdbapikey` or config file).
- Matching flow:
  - Prepends the data object name to search candidates.
  - If SteamGridDB returns exactly one game, it is accepted as an automatic match.
  - If multiple games are returned, all results are scored with `Common.GetStrongNameMatchScore(...)`; best score wins, with shorter display name as tie-breaker.
  - Automatic match is accepted only when best score is `>= 8`; otherwise falls back to no match.

## Common cache prefixes
- `HashLookup`: entity details resolved during lookups (publisher/platform/game).
- `Signature`: signature-related lookups (`SignatureManagement`).
- `InsightsReport`: insights/report queries and cache warmer.
- `DataObject`: invalidated on data object mutations.
- `ApiKeys` / `ClientApiKeys`: in-memory/Redis API key caches.
 - GiantBomb queries currently read directly from the `giantbomb` schema; cached files & images stored under `~/.hasheous-server/Data/Metadata/GiantBomb` (images in `Images/`).

## Dump files (MetadataMap.zip)
- Producer: `hasheous-lib/Classes/ProcessQueue/Tasks/Dumps.cs` (queued as `QueueItemType.MetadataMapDump` in `service-orchestrator/Program.cs`, default every 10080 minutes = 7 days).
- Output: a zip at `Config.LibraryConfiguration.LibraryMetadataMapDumpsDirectory/MetadataMap.zip`.
- Temporary working directories used while composing bundles are created under `Config.LibraryConfiguration.LibraryTemporaryBundlesDirectory/<guid>`.
- Inside the zip: `Content/<PlatformName>/<GameName> (<Id>).json` per game.
  - PlatformName comes from the game’s `Attributes` where `attributeName == Platform`; falls back to `Unknown Platform` if missing.
  - File names are sanitized and include the DataObject Id.
- Serialization: Newtonsoft.Json with
  - Indented formatting
  - Nulls ignored
  - Enums serialized as strings (StringEnumConverter)
- JSON shape (per-file): serialized `DataObjectItem` for a Game:
  - `Id` (long), `Name` (string), `ObjectType` ("Game")
  - `Attributes`: list of Attribute items: `attributeName` (e.g., `Platform`, `Year`, `Publisher`, etc.), `attributeType`, `attributeRelationType`, `Value`
    - `Value` may be a primitive or a nested `DataObjectItem` for `ObjectRelationship` attributes (e.g., Platform)
  - `Metadata`: list with items: `Id`, `ImmutableId?`, `Status` (NotMapped/Mapped/MappedWithErrors), `MatchMethod?`, `Source` (IGDB/TheGamesDb/... as string), `Link` (computed URL), `LastSearch`, `NextSearch`, `WinningVoteCount`, `TotalVoteCount`, `WinningVotePercent`
  - `SignatureDataObjects`: list of dictionaries containing signature entries (when present)
  - `CreatedDate`, `UpdatedDate`
  - `Permissions` and `UserPermissions` (if included by the API)
- Lifecycle: JSON files are written under `.../Content/...`, then zipped into `MetadataMap.zip`; the `Content` directory is deleted after zipping. The zip remains as the artifact.

## GiantBomb metadata
- Enable by supplying `gbapikey` env var (or editing config file -> `GiantBombConfiguration.APIKey`). Without a key GiantBomb tasks/endpoints remain inert.
- Local storage: `~/.hasheous-server/Data/Metadata/GiantBomb` plus `Images/` subfolder for retrieved images.
- DB schema: data persisted to `giantbomb` schema tables (platforms, games, images, relations) and queried via `GiantBomb.MetadataQuery` (reflection-based field selection & relationship expansion).
- Background job: `FetchGiantBombMetadata` (platforms → games → sub‑types/images) scheduled every 10080 minutes (7 days) once API key present. Incremental logic now also uses a global `GiantBomb_LastUpdate` tracking key to fetch only objects whose `date_last_updated` falls within `[LastUpdate, UpdateEndDate]` (UpdateEndDate fixed at `3000-01-01`). Legacy platform/game offset & per-entity tracking keys (`GiantBomb_LastPlatformFetch`, `GiantBomb_GameOffset-*`) still apply where referenced.
- Rate limiting: adaptive soft/hard hourly thresholds with backoff & retry (see `MetadataDownload.cs`).
- Proxy endpoints (require `X-Client-API-Key` when client keys enforced):
  - Singular: `GET /api/v1/MetadataProxy/GiantBomb/{datatype}/{guid}?field_list=*` (datatype: company|game|platform|image|rating|rating_board|release|user_review)
  - Collections: `GET /api/v1/MetadataProxy/GiantBomb/{datatype}s?filter=...&sort=...&limit=100&offset=0&field_list=*` (plural adds trailing `s`; note `rating_board` → `rating_boards`).
  - Companies plural convenience: `GET /api/v1/MetadataProxy/GiantBomb/companies`
  - Image passthrough (lazy fetch & local cache): `GET /api/v1/MetadataProxy/GiantBomb/a/uploads/<path>` (sanitized; refuses path traversal).
- Response formats: `json` (default), `xml`, `jsonp` via `format` query parameter.
- Adding new GiantBomb data type: extend `GiantBomb.MetadataQuery.QueryableTypes` and `GiantBombSourceMap` (table name, class type, ID column), ensure ingestion populates table, then proxy automatically supports it. Recent example: added `rating_board` mapped to `RatingBoards` table and referenced via `Rating.rating_board` (now a nested object instead of a string).
- Incremental date filtering: Platform & Game, plus user reviews (`user_reviews`) and ratings (`game_ratings`, `rating_boards`) requests append `filter=date_last_updated:{LastUpdate}|{UpdateEndDate}`. After a successful full cycle the job sets `GiantBomb_LastUpdate` (UTC "yyyy-MM-dd HH:mm:ss"). Delete or backdate that key (in Settings) to force a wider refresh.
- Image handling: image tag processing now occurs inline during platform ingestion (`ProcessImageTags`) and only refreshes if `GiantBomb_LastImageFetch-{guid}` is older than the configured `TimeToExpire` days (default 30). Deletion before insert is narrowed to the specific `(guid, original_url)` tuple instead of wholesale per-guid deletion.
- Tracking helpers: `MetadataDownload.GetTracking` / `SetTracking` are now public static — reuse for new GiantBomb incremental tracking keys rather than duplicating logic.

### GiantBomb quick curl example
`curl -H "X-Client-API-Key: <CLIENT_KEY>" "https://localhost:7157/api/v1/MetadataProxy/GiantBomb/games?filter=name:like:Mario&limit=5"`

Additional example (rating boards):
`curl -H "X-Client-API-Key: <CLIENT_KEY>" "https://localhost:7157/api/v1/MetadataProxy/GiantBomb/rating_boards?limit=10"`

## Contributing with AI (.NET 10 specifics)
- When updating Swagger operation filters or custom documentation: use `JsonSchemaType` flags for schema types (e.g., `JsonSchemaType.String`), `JsonNode.Parse("...")` for examples, and dedicated reference types (`OpenApiSecuritySchemeReference(name, hostDoc, externalResource)`, `OpenApiTagReference(name, hostDoc, externalResource)`) instead of embedding full objects.
- Ensure new Swagger helpers use `using Microsoft.OpenApi;` (not `Microsoft.OpenApi.Models` or `Microsoft.OpenApi.Any`, which no longer exist in v2.x).

## Contributing with AI
- Keep PRs small and single-purpose. Describe intent, touched areas, and any migration/caching impact.
- Follow structure:
  - Web API endpoints → `hasheous/Controllers/V1.0`, versioned route attributes, reuse cache profiles.
  - Background jobs → add `QueueProcessor.QueueItem(...)` in `service-orchestrator/Program.cs` and implement under `hasheous-lib/Classes/ProcessQueue/`.
  - Data access → use `Classes.Database` with `ExecuteCMD/ExecuteCMDDict`; avoid raw ADO elsewhere.
  - Migrations → add new `hasheous-lib/Schema/hasheous-####.sql`; don’t modify prior scripts.
- Auth and headers: apply `[Authentication.ApiKey.ApiKeyAttribute]` or `[Authentication.ClientApiKey.ClientApiKeyAttribute]` as needed; document required headers in XML comments.
- Caching: generate keys with `RedisConnection.GenerateKey(prefix, keyObj)`; call `PurgeCache(prefix)` on mutations; list affected prefixes in the PR.
- Config and secrets: never hardcode secrets; use env vars or `~/.hasheous-server/config.json` fields updated via `Config`.
- Swagger/docs: keep XML summaries up to date; include response types, cache profile notes, and examples (see `LookupController`).
- Build/run checks: ensure the solution builds and the API boots locally; prefer the VS Code `watch` task for quick verification.
- Always update this guide when changing routing, auth, migrations, orchestrator queue, Docker, README, or any other repository behavior or contributor guidance. The PR guard will fail otherwise and prints hints.
- UI/static: for changes under `wwwroot/`, include before/after screenshots if relevant.
  - Localization: move all user-visible text to `wwwroot/localisation/en.json` and use `data-lang` attributes or `lang.getLang()` calls.
  - CSS: use CSS variables (`--warning-color`, `--valid-color`, `--invalid-color`) and semantic class names instead of inline styles.
  - Frontend API: use `postData()` function for authenticated requests instead of direct `fetch()` - handles CSRF tokens and authentication cookies automatically.
  - Sources page behavior: `wwwroot/pages/sources.js` should only render the homepage block when `<source>homepage` has a non-empty localization value; this supports sources such as `generic` that intentionally have no homepage URL.
  - Source color mapping: add/update source badge colors in `wwwroot/styles/datasourcecolours.css` via `--signature-source-color-<source>` and matching `.color-<source>` rules (for example, `generic`).
  - Long URL readability: keep wrapping enabled for source/homepage and table link cells (`.source-homepage`, `.tablecell[media-selector="cell_link"]`) so long links do not overflow cards or grids.
  - Data object details admin UI now includes a dedicated tasks panel (`#dataObjectTasksSection`) in `wwwroot/pages/dataobjectdetail.html` rendered by `loadTasksSection()` in `wwwroot/pages/dataobjectdetail.js`; keep role-gating aligned with backend authorization (Admin/Moderator).

## AI prompt templates
- Prompt templates for AI descriptions/tags live in `hasheous-lib/Support/AIGameDescriptionPrompt.txt`, `hasheous-lib/Support/AIGameTagPrompt.txt`, `hasheous-lib/Support/AIPlatformDescriptionPrompt.txt`, and `hasheous-lib/Support/AIPlatformTagPrompt.txt`.
- Current prompt guidance no longer gives Wikipedia priority context instructions.
- Description prompts now explicitly require plain description output with no added title headings.

## Current repo conventions
- Public metadata/media endpoints should stay anonymous when they are cache-first and non-user-sensitive; use `[Authentication.ClientApiKey.NoClientApiKeyNeededAttribute]` and keep any custom API-key auth filters aware of the public exemption logic.
- Background metadata searches must remain concurrent per source: use unique per-run `jobId` values, keep the wait guard short, and only finalise after all child tasks finish instead of serialising the work behind a single provider call.
- Task worker polling depends on the `Task_Queue` status/client/start-time index and the `UPDATE ... WHERE id IN (SELECT ... FOR UPDATE SKIP LOCKED)` + equality `SELECT` pattern; changing those fields without keeping the same transaction shape can trigger command timeouts under concurrent client polling.
- When adding or updating a metadata source, include the orchestrator schedule, the shared queue dispatcher, the service-host wiring, UI source colors/localisation, and any public route/auth changes in the same change so the stack remains coherent.
- DAT importers implementing `IDATFileImport` are registered with `SignatureIngestor` and scheduled through its generated queue items; follow that registry path instead of adding a separate orchestrator schedule or duplicate task wiring.
- Members may create Apps. Deleting an App remains limited to callers with its ACL `Delete` permission.
- `POST /api/v1/DataObjects/app/{Id}/ClientApiKeys` requires `AgreeToTerms=true` before creating a client API key.

## .NET 10 and dependencies
- Framework: .NET 10.0. Target framework set in `Directory.Build.props` and applied to all projects.
- API versioning: `Asp.Versioning.Mvc` + `Asp.Versioning.Mvc.ApiExplorer` 10.x (replacing old `Microsoft.AspNetCore.Mvc.Versioning` packages).
- Swagger: Swashbuckle 10.2.3 brings `Microsoft.OpenApi` 2.x. Schema types are `JsonSchemaType` enums, examples are `JsonNode`, references are dedicated types (`OpenApiTagReference`, `OpenApiSecuritySchemeReference`). See Swagger filter implementations for patterns.
- Build warnings: XML documentation warnings (`CS1572`, `CS1573`, `CS1587`, `CS1591`) are suppressed project-wide in `Directory.Build.props` to reduce noise; focus remains on nullable (`CS8600+`) and logic warnings.

## async guidance
- Prefer Task-returning actions: `public async Task<IActionResult> Action(...)`.
- Await DB calls (`ExecuteCMDAsync`/`ExecuteCMDDictAsync`) and long-running operations.
- Use `Task.WhenAny` for bounded latency where appropriate (see `LookupController`).
- Avoid `.Result`/`.Wait()` to prevent thread-pool starvation and deadlocks.

### Async refactor notes (current)
- `Classes.Database` internal execution path is async end-to-end (`_ExecuteCMD`, `_ExecuteCMDDict`, and `MySQLServerConnector.ExecCMD`) and uses `ExecuteReaderAsync()` for MySQL reads.
- Keep the synchronous wrappers (`ExecuteCMD` / `ExecuteCMDDict`) as compatibility shims only; prefer async callers and avoid introducing new sync call sites.
- `DataObjectPermission.GetObjectPermission(...)` and `DataObjectPermission.GetObjectPermissionList(...)` now return `Task<...>` and must be awaited by controller/service callers.
- `SignatureManagement.SearchSignatures(...)` now returns `Task<object[]>`; API endpoints should `await` it before returning results.
- `SignatureManagement.GetCountriesAndLanguagesForGame(...)` now returns `async Task<List<AttributeItem>>`; callers must `await` it. This reduces duplicate country/language lookups compared to the prior sync implementation that populated both singular and plural dictionary properties separately.
- `SignatureManagement.GetRomItemByHash(...)` now returns `Task<object>`; all callers must be updated to `await` the result.
- `SignatureManagement.GetRawSignatures(...)` validates input models (non-null, non-empty) and throws `ArgumentException` on invalid input; uses `StringBuilder` for efficient SQL clause construction to reduce allocations; all populated hash fields in each model must match, and every model in the array must resolve for the same game.
- `HashLookup.PerformLookup(...)` uses `HashSet<ValidFields>` instead of `List<ValidFields>` to avoid allocations and uses a `HashSet<string>` to track unique game ids without storing grouped signature lists, reducing memory overhead during lookups.
- For incremental async cleanup, update method signatures and call chains together in one change so no mixed sync/async regressions are introduced.

### Hash lookup request validation (current)
- `POST /api/v1/Lookup/ByHash` now enforces request payload limits: `MaxLookupPayloadBytes = 262_144` (256 KB) via `[RequestSizeLimit]` and `MaxLookupArrayItems = 40` for the number of hash objects in the request body.
- Zero-byte hashes are rejected with `400 Bad Request` for known hashes: MD5 `d41d8cd98f00b204e9800998ecf8427e`, SHA1 `da39a3ee5e6b4b0d3255bfef95601890afd80709`, SHA256 `e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855`, CRC `00000000`.
- Request body JSON parsing uses `JsonSerializerOptions` with `PropertyNameCaseInsensitive = true` to normalize input.
- Validation occurs before any database lookups to fail fast on invalid input.
