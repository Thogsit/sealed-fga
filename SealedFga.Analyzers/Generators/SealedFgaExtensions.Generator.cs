using System.Collections.Generic;
using SealedFga.Models;

namespace SealedFga.Generators;

internal static class SealedFgaExtensionsGenerator {
    public static GeneratedFile Generate()
        => new(
            "SealedFgaExtensions.g.cs",
            """

            /// <summary>
            ///     Contains all extension methods the SealedFga library provides/uses.
            /// </summary>
            public static class SealedFgaExtensions {
                /// <summary>
                ///    Retrieves all SealedFGA ID types from the assembly.
                /// </summary>
                private static IEnumerable<Type> GetSealedFgaIdTypes() {
                    var assembly = Assembly.GetExecutingAssembly();
                    var idTypes = assembly.GetTypes()
                                          .Where(t => t.GetCustomAttribute<SealedFgaTypeIdAttribute>() is not null);

                    return idTypes;
                }

                /// <summary>
                ///     Registers the generated EF Core value converters for all SealedFGA ID types.
                ///     Call this from your DbContext's <c>ConfigureConventions</c> override. This has to
                ///     run in the pre-convention phase (not a model customizer): EF Core must know these
                ///     CLR types are converted scalars before relationship discovery, otherwise it treats
                ///     them as entity types.
                /// </summary>
                public static void ConfigureSealedFga(this ModelConfigurationBuilder configurationBuilder) {
                    // Retrieve all SealedFGA ID Types from the assembly
                    var idTypes = GetSealedFgaIdTypes();

                    // Retrieve contained EF Core ValueConverter classes and register them
                    foreach (var type in idTypes) {
                        var valueConverters = type.GetNestedTypes().Where(t => t.IsSubclassOf(typeof(ValueConverter)));
                        foreach (var valueConverter in valueConverters) {
                            configurationBuilder
                               .Properties(type)
                               .HaveConversion(valueConverter);
                        }
                    }
                }

                /// <summary>
                ///     Configures SealedFGA services, binding <see cref="SealedFgaOptions" /> from the
                ///     <c>"SealedFga"</c> configuration section (ApiUrl / StoreId / AuthorizationModelId /
                ///     UserClaimType) and registering an <c>OpenFgaClient</c> from those values.
                /// </summary>
                /// <param name="services">The service collection to configure.</param>
                /// <param name="configuration">Application configuration to bind the options from.</param>
                /// <param name="configure">Optional overrides applied on top of the bound options.</param>
                /// <returns>The service collection for method chaining.</returns>
                public static IServiceCollection ConfigureSealedFga<TDbContext>(
                    this IServiceCollection services,
                    IConfiguration configuration,
                    Action<SealedFgaOptions>? configure = null
                ) where TDbContext : DbContext
                {
                    services.AddOptions<SealedFgaOptions>().Bind(configuration.GetSection("SealedFga"));
                    return services.ConfigureSealedFga<TDbContext>(configure);
                }

                /// <summary>
                ///     Configures SealedFGA services with the specified options.
                /// </summary>
                /// <param name="services">The service collection to configure.</param>
                /// <param name="configure">Optional configuration action for SealedFgaOptions.</param>
                /// <returns>The service collection for method chaining.</returns>
                public static IServiceCollection ConfigureSealedFga<TDbContext>(
                    this IServiceCollection services,
                    Action<SealedFgaOptions>? configure = null
                ) where TDbContext : DbContext
                {
                    services.AddScoped<SealedFgaService>();
                    // The interface resolves to the same scoped instance so consumers can depend on
                    // ISealedFgaService (mockable) while library internals keep the concrete class.
                    services.AddScoped<ISealedFgaService>(sp => sp.GetRequiredService<SealedFgaService>());
                    services.AddScoped<SealedFgaSaveChangesInterceptor>();
                    services.AddScoped<SealedFgaOutboxModelIdInterceptor>();
                    services.AddScoped<SealedFgaOutboxSignalInterceptor>();
                    services.AddScoped<SealedFgaOutboxTrackingInterceptor>();
                    // Scoped: "the rows this request enqueued" is per-request state, and the waiter
                    // below has to see exactly what the tracking interceptor recorded.
                    services.AddScoped<SealedFgaOutboxPendingRows>();
                    services.AddScoped<SealedFgaOutboxWaiter<TDbContext>>();
                    // Singleton: the authorization-model cache is shared across the scoped services.
                    services.TryAddSingleton<SealedFgaAuthModelCache>();
                    // Singleton: the enqueue side and the drainer must share one signal instance.
                    services.TryAddSingleton<SealedFgaOutboxSignal>();
                    services.AddHostedService<SealedFgaOutboxHostedService<TDbContext>>();
                    services.AddControllers(options => {
                            options.ModelBinderProviders.Insert(0, new SealedFgaModelBinderProvider<TDbContext>());
                            // Registered unconditionally and gated at run time instead: the options
                            // are configured after this call, so their values are not knowable here.
                            options.Filters.Add<SealedFgaOutboxWaitFilter<TDbContext>>();
                        }
                    );

                    // Always register the options so IOptions<SealedFgaOptions> resolves (to defaults
                    // when no configure action is supplied); SealedFgaService depends on it.
                    services.AddOptions<SealedFgaOptions>();
                    if (configure != null) {
                        services.Configure(configure);
                    }

                    // Register the OpenFgaClient from the resolved options unless the consumer already
                    // registered their own (e.g. to supply custom credentials / HTTP handlers).
                    services.TryAddSingleton<OpenFgaClient>(sp => {
                        var options = sp.GetRequiredService<IOptions<SealedFgaOptions>>().Value;
                        var apiUrl = options.ApiUrl
                            ?? throw new InvalidOperationException(
                                "SealedFga:ApiUrl is not configured. Set it in the \"SealedFga\" configuration "
                                + "section, via ConfigureSealedFga(o => o.ApiUrl = ...), or register your own "
                                + "OpenFgaClient before calling ConfigureSealedFga.");
                        return new OpenFgaClient(new ClientConfiguration {
                            ApiUrl = apiUrl,
                            StoreId = options.StoreId,
                            AuthorizationModelId = options.AuthorizationModelId,
                        });
                    });

                    return services;
                }

                /// <summary>
                ///     Adds all SealedFga DB related options.
                /// </summary>
                public static DbContextOptionsBuilder AddSealedFga(
                    this DbContextOptionsBuilder options,
                    IServiceProvider serviceProvider
                ) {
                    var interceptor = serviceProvider.GetRequiredService<SealedFgaSaveChangesInterceptor>();
                    options.AddInterceptors(interceptor);
                    // Stamps the rows the interceptor above adds, so it has to come after it.
                    options.AddInterceptors(serviceProvider.GetRequiredService<SealedFgaOutboxModelIdInterceptor>());

                    // Must come second: it decides whether to wake the drainer by looking for the
                    // outbox rows the interceptor above adds during the same SavingChanges.
                    options.AddInterceptors(serviceProvider.GetRequiredService<SealedFgaOutboxSignalInterceptor>());
                    options.AddInterceptors(serviceProvider.GetRequiredService<SealedFgaOutboxTrackingInterceptor>());

                    // Auto-register the SealedFGA outbox entity into the model without the consumer
                    // having to touch their OnModelCreating.
                    options.ReplaceService<IModelCustomizer, SealedFgaModelCustomizer>();

                    return options;
                }

                /// <summary>
                ///     Adds the SealedFga middleware to the web application.
                /// </summary>
                public static IApplicationBuilder UseSealedFga(this IApplicationBuilder app) {
                    app.UseMiddleware<SealedFgaExceptionHandlerMiddleware>();

                    return app;
                }
            }
            """,
            new HashSet<string>([
                    "Microsoft.AspNetCore.Builder",
                    "Microsoft.EntityFrameworkCore",
                    "Microsoft.EntityFrameworkCore.Infrastructure",
                    "Microsoft.EntityFrameworkCore.Storage.ValueConversion",
                    "Microsoft.Extensions.Configuration",
                    "Microsoft.Extensions.DependencyInjection",
                    "Microsoft.Extensions.DependencyInjection.Extensions",
                    "Microsoft.Extensions.Options",
                    "OpenFga.Sdk.Client",
                    Settings.AttributesNamespace,
                    Settings.ModelBinderNamespace,
                    Settings.FgaNamespace,
                    Settings.FgaNamespace + ".Outbox",
                    Settings.MiddlewareNamespace,
                    "System",
                    "System.Collections.Generic",
                    "System.Linq",
                    "System.Reflection",
                ]
            )
        );
}
