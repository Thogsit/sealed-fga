# SealedFGA

A Roslyn source generator + runtime library that gives you **strongly-typed, compile-checked
[OpenFGA](https://openfga.dev/) integration** for ASP.NET Core + EF Core. You write your authorization
model once (`model.fga`) and get generated strong ID types, relation constants, EF value converters,
transactional relationship sync (outbox), and `[FgaAuthorize]` model binders.

For the full source and background, see the [project repository](https://github.com/Thogsit/sealed-fga).

## Requirements

- An ASP.NET Core project targeting **.NET 10** (EF Core 10 and the ASP.NET Core framework
  reference flow in transitively with the package)
- A running **OpenFGA** server with a store and your authorization model loaded (see *Manual steps* below)

## Install

```xml
<ItemGroup>
  <PackageReference Include="SealedFga" Version="x.y.z" />
</ItemGroup>
```

One reference is all it takes: the package brings EF Core 10, OpenFga.Sdk, and the
`Microsoft.AspNetCore.App` framework reference with it (you still add your EF Core *provider*,
e.g. Npgsql). It also ships MSBuild props that automatically pick up your `*.fga` model file(s)
and set `LangVersion` — **no `<AdditionalFiles>` or `<LangVersion>` edits needed.**

## 1. Author your model — `model.fga`

Add an OpenFGA model file anywhere in your project (it is auto-fed to the generator; any
`*.fga` file name works, but only one per project):

```
model
  schema 1.1

type user
type owner
  relations
    define Member: [user]
type widget
  relations
    define OwnedBy: [owner]
    define can_view: [user] or Member from OwnedBy
```

> Relation-name casing matters: **lowercase** relations generate `{Entity}IdPermissions.<name>`
> (permission relations); **Uppercase** relations generate `{Entity}IdGroups.<name>` (grouping/parent
> relations). The split is purely organizational — to disable it, set the MSBuild property
> `<SealedFgaSplitRelationClasses>false</SealedFgaSplitRelationClasses>` in your csproj and all
> relations land in a single `{Entity}IdRelations` class instead.

Each relation class also has:

- `AllRelations` — every constant of the class, in model order.
- `TryFromOpenFgaString(string, out relation)` — returns the generated constant, or `false` for a name the
  class does not have. Use it for relation names that arrive as data (API input, stored rows).
- `FromOpenFgaString(string)` — wraps any string without validating it, for names you compute yourself
  (e.g. `$"p_{permission}"`).

Relations compare by value (same class, same relation string), so a parsed relation equals the generated
constant and works as a `HashSet`/`Dictionary` key. `Value` is init-only. An `==` between two
`ISealedFgaRelation<T>`-typed variables is still reference equality (C# does not apply class operators to
interfaces); use `Equals` there.

## 2. Declare strong ID types

One empty `readonly partial record struct` per OpenFGA object type. The `name` must match a
`type` in `model.fga`:

```csharp
[SealedFgaTypeId("widget", SealedFgaTypeIdType.Guid)]
public readonly partial record struct WidgetEntityId;

[SealedFgaTypeId("owner", SealedFgaTypeIdType.Guid)]
public readonly partial record struct OwnerEntityId;
```

IDs are immutable value types with value equality. Mind that `default(WidgetEntityId)` is
representable (all-zero `Guid` / `null` string) and never denotes an existing entity — don't let
uninitialized IDs flow into tuples or queries.

String-backed IDs are checked wherever they enter a tuple (`Parse` and the tuple string): empty
values and the characters `:`, `#`, `*` and whitespace are rejected with a `FormatException`,
because they are OpenFGA syntax — `user:*` is the public wildcard and `agency:x#Member` a userset.
Only Guid IDs get a generated `New()`; integer and string IDs have no meaningful generated value.

The public wildcard is therefore never reachable from a value; you name it in code with
`SealedFgaWildcard<TUserId>.Instance`, which is an `ISealedFgaUser` like any ID and takes its type
name from `TUserId`. For types your model accepts as a wildcard somewhere (`define viewer: [user, user:*]`)
the generator also emits a `Wildcard` shortcut on the ID:

```csharp
await fga.WriteAsync(UserEntityId.Wildcard, WidgetEntityIdPermissions.can_view, widgetId); // user:*
db.EnqueueFgaDelete(UserEntityId.Wildcard, WidgetEntityIdPermissions.can_view, widgetId);
```

All wildcard instances of one ID type are equal, so they work in tuple-operation sets and mock
verifications. Reading back, `ListUsersAsync` reports a wildcard grant as `HasWildcard` rather
than as a user. Purging a single user (`DeleteObjectFromOpenFgaIncludingAllRelations(userId)`)
leaves `user:*` grants in place; purging the object removes them.

## 3. Mark your entities

Three declaration shapes are supported: two attribute annotations for tuples that mirror FK
values, and `ISealedFgaTupleSource` for entities whose whole tuple set is derivable from the row.
Everything else (cross-row computations, bulk fan-outs) goes through the typed enqueue API.

⚠️ **All three sync by diffing a tracked entity's current values against its original ones**, so
they only see changes EF's change tracker can describe:

- **Load, then modify.** An entity passed to `Update()` (or attached as `Modified`) has no known
  original values: a changed FK then produces no tuple changes, and the previous grant stays in
  OpenFGA. SealedFGA logs a warning when it sees this, once per entity type.
- **`ExecuteUpdate` / `ExecuteDelete` / raw SQL** never reach the interceptor at all.
- **Database-level cascade deletes** only purge the tuples of entities that are tracked when
  `SaveChanges` runs; load the dependents first, or enqueue their purge explicitly.

**Scalar FK** — `[SealedFgaRelation]` on a strong-ID FK property of an `ISealedFgaType<TId>`
entity. The tuple links the FK value and the entity's own `Id`; `TargetType` orients it
(default `Object`: FK is the tuple's `user`, this entity the `object`; `User` swaps them):

```csharp
public class WidgetEntity : ISealedFgaType<WidgetEntityId> {
    [DatabaseGenerated(DatabaseGeneratedOption.None)]
    public WidgetEntityId Id { get; set; }

    // Relation names are generated constants, so they're compile-checked.
    // Declare the FK as OwnerEntityId? if the relation is optional (null -> no tuple).
    [SealedFgaRelation(nameof(WidgetEntityIdGroups.OwnedBy))]
    public OwnerEntityId OwnerId { get; set; }
}
// add:    widget gets owner:<OwnerId> OwnedBy widget:<Id>
// re-point FK: delete old tuple + write new
// delete: purge every tuple referencing widget:<Id>
```

The attribute can be repeated to emit several tuples from one FK — typically a parent link plus
its reverse, so the parent can reach its children in a tupleset. Each (relation, `TargetType`)
pair may appear once per property; a repeat throws at the first SaveChanges touching the type.

```csharp
[SealedFgaRelation(nameof(WidgetEntityIdGroups.OwnedBy))]
[SealedFgaRelation(nameof(OwnerEntityIdGroups.Widget), SealedFgaRelationTargetType.User)]
public OwnerEntityId OwnerId { get; set; }
// add: owner:<OwnerId> OwnedBy widget:<Id>  and  widget:<Id> Widget owner:<OwnerId>
```

**Join entity** — class-level `[SealedFgaJoinRelation]` on a many-to-many row. The tuple links
the two named FK properties; the row's own PK appears on neither side, so the entity needs **no**
`ISealedFgaType<TId>` and no OpenFGA type of its own:

```csharp
[SealedFgaJoinRelation(
    nameof(WidgetEntityIdPermissions.can_view),
    userProperty: nameof(UserId),
    objectProperty: nameof(WidgetId))]
public class WidgetShareEntity {
    public Guid Id { get; set; }
    public UserEntityId? UserId { get; set; }
    public WidgetEntityId? WidgetId { get; set; }
}
// add:    user:<UserId> can_view widget:<WidgetId>   (skipped while either FK is null)
// re-point either FK: delete old pair's tuple + write new pair's
// delete: delete exactly that tuple (no purge — nothing references the row's own PK)
```

**Tuple source** — implement `ISealedFgaTupleSource` when the entity's tuples are a **pure
function of its row values** and the attribute shapes can't express them: state machines whose
rows are never hard-deleted, permission sets stored on the row, tuples carrying the row's own id
on the *user* side. `DesiredTuples()` returns the complete tuple set for the current values; the
SaveChanges interceptor diffs it across every tracked change and enqueues exactly the difference:

```csharp
public class ShareGrantEntity : ISealedFgaType<ShareGrantEntityId>, ISealedFgaTupleSource {
    public ShareGrantEntityId Id { get; set; }
    public GrantState State { get; set; }
    public UserEntityId RecipientId { get; set; }
    public WidgetEntityId WidgetId { get; set; }
    public bool CanEdit { get; set; }

    public IEnumerable<SealedFgaTupleOperation> DesiredTuples() {
        if (State != GrantState.Active) yield break;   // inactive states: no tuples, row stays

        // The grant itself on the tuple's USER side — both orientations are supported.
        yield return SealedFgaTupleOperation.Of(Id, WidgetEntityIdGroups.ShareGrant, WidgetId);
        yield return SealedFgaTupleOperation.Of(RecipientId, WidgetEntityIdPermissions.can_view, WidgetId);
        if (CanEdit)
            yield return SealedFgaTupleOperation.Of(RecipientId, WidgetEntityIdPermissions.can_edit, WidgetId);
    }
}
// add:      write DesiredTuples(new row)
// modify:   diff DesiredTuples(original values) vs DesiredTuples(current) -> write/delete the difference
// delete:   delete DesiredTuples(original values) — NO purge fence (see below)
```

Rules and semantics:

- **Purity.** `DesiredTuples()` must depend only on mapped, non-navigation properties — no DB or
  service access (static helpers like a permission catalog are fine). The interceptor evaluates
  the *original* row via a detached instance materialized from EF's original values; impure
  implementations would diff garbage.
- **The tuple source owns all of the entity's tuples.** Combining it with `[SealedFgaRelation]` /
  `[SealedFgaJoinRelation]` on the same entity is rejected (compile-time `SFGA004`, plus a
  runtime check) — express those tuples in `DesiredTuples()` instead.
- **No delete purge.** Unlike attribute-annotated `ISealedFgaType` entities, deleting a
  tuple-source entity enqueues targeted deletes from the diff, not a `DeleteAllForObject` fence:
  the diff is exhaustive by construction, and desired tuples may reference the row's id on
  neither side (permission fan-outs), where an id-keyed purge could never reach.
- ⚠️ **Change-tracker bypasses don't sync.** `ExecuteUpdate` / `ExecuteDelete` / raw SQL never
  hit the interceptor, so tuple-source rows mutated that way silently diverge from OpenFGA.
  Mutate them only through tracked entities — and if bypasses (or manual DB edits) can happen in
  your system, run a periodic reconciliation sweep as a backstop.

In your `DbContext`, register the generated strong-ID value converters (one line — this must run in the
pre-convention phase, so it goes in `ConfigureConventions`):

```csharp
protected override void ConfigureConventions(ModelConfigurationBuilder configurationBuilder)
    => configurationBuilder.ConfigureSealedFga();
```

## 4. Wire it up — `Program.cs`

```csharp
var builder = WebApplication.CreateBuilder(args);

builder.Services.AddDbContext<MyContext>((sp, o) => {
    o.UseNpgsql(connectionString);   // or any provider
    o.AddSealedFga(sp);              // interceptor + strong-ID converters + outbox entity
});

// Binds the "SealedFga" config section and registers the OpenFgaClient, services, and model binders.
builder.Services.ConfigureSealedFga<MyContext>(builder.Configuration);

// ... your authentication (must emit the user claim, see below) + AddAuthorization() ...

var app = builder.Build();
app.UseAuthentication();
app.UseAuthorization();
app.UseRouting();
app.MapControllers();
app.UseSealedFga();   // maps FgaForbiddenException -> 403, FgaEntityNotFoundException -> 404
```

The 400/401/403/404 responses written by `UseSealedFga()` carry only the status text; the detail
(subject, relation, object) is logged. Set `ExposeErrorDetails = true` to return it, e.g. in
development.

That's it — **no `SealedFgaInit.Initialize()` call**: init runs automatically via a generated module
initializer, and the outbox entity is registered automatically by `AddSealedFga`.

### Configuration (`appsettings.json`)

```json
{
  "SealedFga": {
    "ApiUrl": "http://localhost:8080",
    "StoreId": "01H...",
    "AuthorizationModelId": "01H...",
    "UserClaimType": "open_fga_user"
  }
}
```

All options can also be set via the `configure` action:
`ConfigureSealedFga<MyContext>(builder.Configuration, o => o.QueueFgaServiceOperations = false)`.
If you need a custom `OpenFgaClient` (e.g. credentials/HTTP handlers), register your own
`OpenFgaClient` singleton **before** `ConfigureSealedFga` — it wins over the built-in one.

## 5. Authorize actions

```csharp
[HttpGet("{id}")]
public IActionResult Get(
    [FgaAuthorize(Relation = nameof(WidgetEntityIdPermissions.can_view), ParameterName = "id")]
    WidgetEntity widget
) => Ok(widget);
```

List endpoints receive an **unmaterialized, authorization-filtered `IQueryable<T>`** — compose
paging/sorting onto it and materialize in the action (everything still translates to SQL):

```csharp
[HttpGet]
public async Task<IActionResult> GetAll(
    [FgaAuthorizeList(Relation = nameof(WidgetEntityIdPermissions.can_view))]
    IQueryable<WidgetEntity> widgets,
    [FromQuery] int page = 0, [FromQuery] int pageSize = 20
) => Ok(await widgets.OrderBy(w => w.Name).Skip(page * pageSize).Take(pageSize).ToListAsync());
```

Imperative checks are available via `SealedFgaService` (e.g. `EnsureCheckAsync`); all check/list
methods take an optional `SealedFgaQueryOptions` (contextual tuples via
`SealedFgaContextualTuple.Of(user, relation, objectId)`, consistency via the SDK's
`ConsistencyPreference`). To apply such options on every **binder-driven** check/list (e.g. a
super-user contextual tuple derived from the request), register an
`ISealedFgaBinderOptionsProvider` in DI — not registering one keeps the default behavior.

## 6. Enqueue computed tuple changes (typed outbox API)

For tuple changes neither an annotation nor a per-row tuple source can express — cross-row
computations, cascades, bulk fan-outs — enqueue precomputed diffs directly into the same
transactional outbox:

```csharp
// Single operations
db.EnqueueFgaWrite(userId, WidgetEntityIdPermissions.can_view, widgetId);
db.EnqueueFgaDelete(userId, WidgetEntityIdPermissions.can_view, widgetId);

// Userset subjects (owner:X#Member)
db.EnqueueFgaWrite(
    SealedFgaUserset<OwnerEntityId>.From(ownerId, OwnerEntityIdGroups.Member),
    WidgetEntityIdPermissions.can_view, widgetId);

// The public wildcard (user:*), see "String-backed IDs" above
db.EnqueueFgaWrite(UserEntityId.Wildcard, WidgetEntityIdPermissions.can_view, widgetId);

// Batches, for 1,000+-row fan-outs
db.EnqueueFga(
    writes: pairs.Select(p => SealedFgaTupleOperation.Of(p.User, WidgetEntityIdPermissions.can_view, p.Widget)),
    deletes: []);
```

Enqueue is synchronous and local: it only adds outbox rows to the change tracker, so the
operations commit **iff your transaction commits** — same guarantee as the annotation-driven
sync, applied by the same background drainer (at-least-once, server-side idempotent,
newest-wins per tuple key). There is deliberately **no raw-string entry point**; relations are
compile-bound to their object type and string IDs are validated, so a malformed tuple cannot be
assembled.

Outbox visibility: `db.GetSealedFgaOutboxStatsAsync()` returns pending/parked counts and
oldest-pending age, and `SealedFgaOutboxHealthCheck<TDbContext>` is an opt-in
`IHealthCheck` (`builder.Services.AddHealthChecks().AddCheck<...>`). Rows that park are also
counted on the `sealedfga.outbox.rows.parked` counter of the `SealedFga.Outbox` meter
(`SealedFgaOutboxMetrics.MeterName`).

Each row stores the authorization model id of the `OpenFgaClient` that enqueued it, and the drainer
writes the row against that model rather than its own. During a rolling deploy a drainer on the
previous model therefore still applies rows that use relations only the new model has. Rows without
a stored id (enqueued before the column existed, or by a client that pins no model) use the
drainer's model; `DeleteAllForObject` purges always use the drainer's model. Only a drainer on 0.9.0
or later reads the stored id, so the guarantee holds once every replica that can take the drainer
lease is upgraded.

A row is **parked** only after OpenFGA has rejected it `OutboxMaxAttempts` times (a tuple the
model does not accept). An unreachable or failing OpenFGA never parks anything — those rows are
retried with backoff until it is back. A parked row is a change that never reached OpenFGA; for a
delete that means access that is still granted, so treat `ParkedCount > 0` as an alert and, once
the cause is fixed, call `db.RequeueParkedSealedFgaOutboxRowsAsync(maxAttempts)`. Pass
`clearAuthorizationModelId: true` for rows parked because their stored model is not in the store.

## Manual steps (by design)

These remain your responsibility — SealedFGA does not provision infrastructure for you:

1. **Run OpenFGA, create a store, and push your model.** Use the same `model.fga` you feed the generator
   (e.g. `fga store create --name my-app --model model.fga`). Put the resulting store/model ids in the
   `SealedFga` config section.
2. **Emit the user claim.** Your authentication must add a claim of type `UserClaimType`
   (default `open_fga_user`) whose value is the OpenFGA subject, e.g. `user:<id>`.
3. **Add an EF migration for the outbox** (`SealedFgaOutbox` table) on relational providers — the
   `SealedFgaOutboxEntry` entity is added to your model automatically, but the table still needs a
   migration — and a new one after upgrading to a version that changes the outbox (0.9.0 adds the
   nullable `AuthorizationModelId` column; apply it before deploying code that writes it).

## Batch checks by type name

The generator emits `TryBatchCheckByTypeNameAsync` alongside `TryCheckByTypeNameAsync`.
Use the runtime `SealedFga.Fga.TypeNameCheck` record for checks whose types arrive as strings:

```csharp
IReadOnlyList<bool>? allowed = await service.TryBatchCheckByTypeNameAsync(user, [
    new TypeNameCheck("secret", "can_view", secretId),
    new TypeNameCheck("agency", "Member", agencyId),
], options, ct);
```

Results follow input order, including duplicates. The dispatcher makes one typed
`BatchCheckAsync` call per object type (the runtime may chunk each call). Explicit options and
per-object ambient contextual tuples, such as a super-user grant, use the normal typed batch path.
Types are case sensitive; unknown or relationless types return `null` for the entire batch before
any service call or ID parsing. Empty input returns an empty list without calls.

Like the single dispatcher, IDs use the generated `Parse` helper: malformed GUIDs/numbers throw
`FormatException`, and numeric overflow throws `OverflowException`. Relations use the lenient
`FromOpenFgaString` helper: arbitrary names, including computed permissions, pass through unchanged;
the service/OpenFGA determines their result or error. Service exceptions propagate. Groups execute
sequentially, so a later parsing or service error can occur after an earlier group has completed.
Ambient consistency follows the existing batch API: explicit per-call consistency applies to the
whole batch; ambient contextual tuples are resolved per object.

## Listing objects

`ListObjectsAsync` returns at most the server's `ListObjects` cap (OpenFGA's
`--listObjects-max-results`, default 1000) and OpenFGA truncates without saying so. Set
`SealedFgaOptions.ListObjectsMaxResults` to the server's value: a list that returns exactly that many
objects logs a warning. `StreamListObjectsAsync` uses OpenFGA's streamed endpoint and is not capped:

```csharp
await foreach (var widgetId in service.StreamListObjectsAsync(userId, WidgetEntityIdPermissions.can_view, cancellationToken: ct)) {
    // ...
}
```

An `ISealedFgaAmbientOptionsProvider` can contribute to lists through `GetListOptionsAsync`, the
list counterpart of `GetCheckOptionsAsync`. It applies to `ListObjectsAsync`, `StreamListObjectsAsync`
and `[FgaAuthorizeList]` bindings on a `Normal` verdict, merged like the check options (contextual
tuples unioned, explicit consistency wins). The default implementation returns `null`, so existing
providers do not change list results.
