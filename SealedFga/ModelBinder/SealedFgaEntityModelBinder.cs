using System;
using System.Linq;
using System.Linq.Expressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using OpenFga.Sdk.Model;
using SealedFga.Attributes;
using SealedFga.AuthModel;
using SealedFga.Exceptions;
using SealedFga.Fga;
using SealedFga.Util;

namespace SealedFga.ModelBinder;

/// <summary>
///     Model binder for binding FGA entity parameters annotated with <see cref="FgaAuthorizeAttribute" />.
/// </summary>
public class SealedFgaEntityModelBinder(Type dbContextType)
    : SealedFgaModelBinder<FgaAuthorizeAttribute>(dbContextType) {
    /// <summary>
    ///     Used to bind FGA entity parameters that have been annotated with the <see cref="FgaAuthorizeAttribute" />.
    ///     Checks whether the user has the required permission given by <c>Relation</c>.
    ///     If valid, retrieves the entity from the DB and injects it into the annotated parameter.
    /// </summary>
    /// <example>
    ///     <code>
    ///     public async Task&lt;IActionResult&gt; GetSecret(
    ///         SecretEntityId secretId,
    ///         [FgaAuthorize(
    ///             Relation = nameof(SecretEntityIdAttributes.can_view),
    ///             ParameterName = nameof(secretId))
    ///         ] SecretEntity secret
    ///     );
    ///     </code>
    /// </example>
    /// <param name="context">The model binding context.</param>
    /// <param name="param">The annotated parameter.</param>
    /// <param name="sealedFgaService">The SealedFGA service.</param>
    /// <param name="openFgaRawUserString">
    ///     The raw OpenFGA user string from the HttpContext's User ClaimsPrincipal.
    /// </param>
    /// <param name="attr">The parameter's annotation.</param>
    protected override async Task FgaBind(
        ModelBindingContext context,
        ControllerParameterDescriptor param,
        SealedFgaService sealedFgaService,
        string openFgaRawUserString,
        FgaAuthorizeAttribute attr
    ) {
        // Get the value of the parameter specified in ParameterName, e.g. "15ff5687-3f4d-4cae-8a19-68670e5cdff2"
        var parameterVal = (string?) context.ActionContext.RouteData.Values[attr.ParameterName];
        if (parameterVal == null) {
            // If the action executed, a real route parameter always carries a value — null means
            // ParameterName does not name a route parameter (typo, or the id comes from query/body).
            throw new InvalidOperationException(
                $"[FgaAuthorize] on parameter '{param.Name}' of action "
                + $"'{context.ActionContext.ActionDescriptor.DisplayName}': ParameterName '{attr.ParameterName}' "
                + "does not match any route value. It must name the route parameter that carries the entity ID."
            );
        }

        // Get the ID type of the ID parameter, e.g. "SecretEntityId"
        var idType = context.ActionContext.ActionDescriptor
                            .Parameters
                            .OfType<ControllerParameterDescriptor>()
                            .FirstOrDefault(p => p.Name == attr.ParameterName);
        if (idType == null) {
            throw new InvalidOperationException(
                $"[FgaAuthorize] on parameter '{param.Name}' of action "
                + $"'{context.ActionContext.ActionDescriptor.DisplayName}': ParameterName '{attr.ParameterName}' "
                + "does not name an action parameter."
            );
        }

        // Convert "raw" string ID into strongly typed ID, e.g. "15ff5687-3f4d-4cae-8a19-68670e5cdff2" -> SecretEntityId(...)
        object parsedId;
        try {
            parsedId = IdUtil.ParseId(idType.ParameterInfo.ParameterType, parameterVal);
        } catch (Exception ex) when (ex is FormatException or OverflowException) {
            // The caller's input, not a server fault: surface it as a 400 instead of a 500.
            throw new FgaInvalidIdException(idType.ParameterInfo.ParameterType, ex);
        }

        // Retrieve the OpenFGA ID tuple string from the ID object, e.g. SecretEntityId(...) -> "secret:15ff5687-3f4d-4cae-8a19-68670e5cdff2"
        var openFgaIdTupleStringMethod =
            SealedFgaBinderReflectionCache.OpenFgaIdTupleStringMethod(idType.ParameterInfo.ParameterType);
        var openFgaRawObjectString = (string?) openFgaIdTupleStringMethod.Invoke(parsedId, null);
        if (openFgaRawObjectString == null) {
            throw new InvalidOperationException(
                $"'{GeneratedNames.OpenFgaIdTupleStringMethodName}' on ID type "
                + $"'{idType.ParameterInfo.ParameterType.Name}' returned null for value '{parameterVal}'."
            );
        }

        // Resolve the optional per-call options hook (contextual tuples, consistency). The object
        // type name is the prefix of the entity's tuple string ("secret:<id>" -> "secret").
        var objectTypeName = openFgaRawObjectString[..openFgaRawObjectString.IndexOf(':')];
        var queryOptions = await GetBinderQueryOptionsAsync(
            context,
            openFgaRawUserString,
            attr.Relation,
            objectTypeName,
            SealedFgaBinderOperation.Check
        );

        // Check if the user has the required permission
        var isAuthorized = await sealedFgaService.CheckAsync(
            new TupleKey {
                User = openFgaRawUserString,
                Relation = attr.Relation,
                Object = openFgaRawObjectString,
            },
            queryOptions,
            context.HttpContext.RequestAborted
        );

        if (!isAuthorized) {
            throw new FgaForbiddenException(openFgaRawUserString, attr.Relation, openFgaRawObjectString);
        }

        // Load the entity from the DbSet, eager-loading any requested navigations.
        var dbContext = GetDbContext(context);
        var entityType = context.ModelType;
        var setMethod = SealedFgaBinderReflectionCache.Set(entityType);
        var dbSet = setMethod.Invoke(dbContext, null)
                    ?? throw new InvalidOperationException(
                        $"DbContext.Set<{entityType.Name}>() on '{dbContext.GetType().Name}' returned null."
                    );

        // With includes we must go through the LINQ query pipeline (FindAsync cannot eager-load); without
        // them, keep the cheaper FindAsync primary-key lookup that also serves cached/tracked entities.
        var entity = attr.Include is { Length: > 0 }
            ? await LoadWithIncludesAsync(
                dbSet,
                entityType,
                idType.ParameterInfo.ParameterType,
                parsedId,
                attr.Include,
                context.HttpContext.RequestAborted
            )
            : await FindByPrimaryKeyAsync(dbSet, parsedId);

        if (entity != null) {
            context.Result = ModelBindingResult.Success(entity);
        } else {
            throw new FgaEntityNotFoundException(context.ModelType, parsedId);
        }
    }

    /// <summary>
    ///     Loads an entity by primary key via <c>DbSet.FindAsync</c> (also returns already-tracked instances).
    /// </summary>
    private static async Task<object?> FindByPrimaryKeyAsync(object dbSet, object parsedId) {
        var findAsyncMethod = SealedFgaBinderReflectionCache.FindAsync(dbSet.GetType());
        var findTask = findAsyncMethod.Invoke(dbSet, [new[] { parsedId }]);
        if (findTask == null) {
            return null;
        }

        // FindAsync returns ValueTask<T>; convert to Task to await, then read Result via reflection.
        var asTaskMethod = findTask.GetType().GetMethod("AsTask");
        if (asTaskMethod != null) {
            var task = (Task) asTaskMethod.Invoke(findTask, null)!;
            await task;
            return task.GetType().GetProperty("Result")?.GetValue(task);
        }

        return findTask.GetType().GetProperty("Result")?.GetValue(findTask);
    }

    /// <summary>
    ///     Loads an entity by ID through the LINQ query pipeline so the requested navigation properties can be
    ///     eager-loaded via EF <c>Include</c>.
    /// </summary>
    private static async Task<object?> LoadWithIncludesAsync(
        object dbSet,
        Type entityType,
        Type idClrType,
        object parsedId,
        string[] includes,
        CancellationToken cancellationToken
    ) {
        // Build the predicate: entity => entity.Id == parsedId
        var parameter = Expression.Parameter(entityType, "entity");
        var idProperty = Expression.Property(parameter, nameof(ISealedFgaType<>.Id));
        var idEquals = Expression.Equal(idProperty, Expression.Constant(parsedId, idClrType));
        var lambda = Expression.Lambda(idEquals, parameter);

        var whereMethod = SealedFgaBinderReflectionCache.Where(entityType);
        var query = whereMethod.Invoke(null, [dbSet, lambda])!;

        query = ApplyIncludes(query, entityType, includes);

        var firstOrDefaultMethod = SealedFgaBinderReflectionCache.FirstOrDefaultAsync(entityType);
        var task = (Task) firstOrDefaultMethod.Invoke(null, [query, cancellationToken])!;
        await task;
        return task.GetType().GetProperty("Result")?.GetValue(task);
    }
}
