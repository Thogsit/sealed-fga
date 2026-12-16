# Changelog

All notable changes to the `SealedFga` and `SealedFga.Npgsql` packages. Both packages share one version.

## 0.9.0

### Added
- `ISealedFgaAmbientOptionsProvider.GetListOptionsAsync<TObjId>(user, relation)`, the list counterpart
  of `GetCheckOptionsAsync`. Its result is merged into `ListObjectsAsync`, `StreamListObjectsAsync` and
  `[FgaAuthorizeList]` bindings with a `Normal` verdict. It has a default implementation that returns
  `null`, so existing providers compile and behave as before.
- `ISealedFgaService.StreamListObjectsAsync<TObjId>` over OpenFGA's streamed `ListObjects`
  (`IAsyncEnumerable<TObjId>`, not capped at the server's max results).
- `SealedFgaOptions.ListObjectsMaxResults` (default 1000, `0` disables): `ListObjectsAsync` logs a
  warning when a result has exactly this many objects, since OpenFGA truncates at its cap silently.
  `SealedFgaService` takes an optional `ILogger<SealedFgaService>` as a new last constructor parameter.
- Outbox rows store the authorization model id of the `OpenFgaClient` that enqueued them
  (`SealedFgaOutboxEntry.AuthorizationModelId`, stamped by the new `SealedFgaOutboxModelIdInterceptor`
  that `AddSealedFga` registers). The drainer writes each row against its stored model instead of its
  own, so during a rolling deploy a drainer on another model version does not reject rows that
  use relations only the producer's model has. Rows without a stored id use the drainer's model; `DeleteAllForObject` purges always do.
- `RequeueParkedSealedFgaOutboxRowsAsync(maxAttempts, clearAuthorizationModelId, ct)` overload, for
  rows parked because their stored model is not in the store.
- `SealedFgaOutboxMetrics`: the `sealedfga.outbox.rows.parked` counter on the `SealedFga.Outbox` meter,
  incremented each time a row parks. The current parked backlog stays available as
  `GetSealedFgaOutboxStatsAsync(maxAttempts).ParkedCount` and through `SealedFgaOutboxHealthCheck`.

### Changed
- Merged ambient and per-call contextual tuples are de-duplicated, so a grant both sources supply is
  sent once.

### Upgrade notes
- **Schema:** the outbox table gains a nullable `AuthorizationModelId` column. Add an EF migration and
  apply it before deploying this version; older replicas keep working against the new column.
- **Rolling deploys:** a row is written against its stored model only by a 0.9.0 drainer. Until every
  replica that can take the drainer lease runs 0.9.0, a 0.8.x drainer still writes with its own model.
- **Source-breaking:** hand-written `ISealedFgaService` implementations must add
  `StreamListObjectsAsync`. Mocking libraries are unaffected.
- The generated `ConfigureSealedFga` / `AddSealedFga` register one more interceptor; regenerate by
  rebuilding, as with every release.

## 0.8.2
- `SealedFgaContextualTuple` implements `IEquatable<SealedFgaContextualTuple>` with `==` / `!=`.

## 0.8.1
- `SealedFgaWildcard<TUserId>`: the typed public wildcard subject (`type:*`). The generator adds a
  static `Wildcard` to ID types the model accepts as `[type:*]`.

## 0.8.0
- Security fixes for revocation and input handling; see the release commit for the full list.
- **Breaking:** string-backed IDs have no `New()` and reject empty values and `:`, `#`, `*` and
  whitespace (`FormatException`); 4xx bodies from the middleware carry only the status text unless
  `SealedFgaOptions.ExposeErrorDetails` is set; `IgnoresAccessChecksToAttribute` is removed.
- Only OpenFGA rejecting a row counts toward parking it; outages retry indefinitely.
  `RequeueParkedSealedFgaOutboxRowsAsync` added.
- Entity purges also delete userset-subject tuples (`type:id#relation`).
- Malformed route IDs return 400 (`FgaInvalidIdException`) instead of 500.
- `ListRelationsAsync` asks the ambient provider once per relation.
- OpenFga.Sdk 0.10.5.
