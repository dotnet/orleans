using System;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.DependencyInjection;
using Orleans.Configuration;
using Orleans.Reminders.Firestore;

namespace Orleans.Hosting;

/// <summary>
/// Provides extension methods for configuring Google Cloud Firestore reminder storage.
/// </summary>
public static class FirestoreReminderServiceExtensions
{
    /// <summary>
    /// Adds reminder storage backed by Google Firestore.
    /// </summary>
    /// <param name="services">
    /// The service collection.
    /// </param>
    /// <param name="configure">
    /// The delegate used to configure the reminder store.
    /// </param>
    /// <returns>
    /// The provided <see cref="IServiceCollection"/>, for chaining.
    /// </returns>
    public static IServiceCollection UseFirestoreReminderService(this IServiceCollection services,
        Action<FirestoreOptions> configure)
    {
        return services.UseFirestoreReminderService(options => options.Configure(configure));
    }

    /// <summary>
    /// Adds reminder storage backed by Google Firestore.
    /// </summary>
    /// <param name="services">
    /// The service collection.
    /// </param>
    /// <param name="configureOptions">
    /// The configuration delegate.
    /// </param>
    /// <returns>
    /// The provided <see cref="IServiceCollection"/>, for chaining.
    /// </returns>
    public static IServiceCollection UseFirestoreReminderService(this IServiceCollection services,
        Action<OptionsBuilder<FirestoreOptions>> configureOptions)
    {
        services.AddReminders();
        services.AddSingleton<IReminderTable, FirestoreReminderTable>();
        configureOptions?.Invoke(services.AddOptions<FirestoreOptions>());
        services.ConfigureFormatter<FirestoreOptions>();
        services.AddTransient<IConfigurationValidator>(sp =>
            new FirestoreOptionsValidator<FirestoreOptions>(
                sp.GetRequiredService<IOptionsMonitor<FirestoreOptions>>().Get(Options.DefaultName)));
        return services;
    }

    /// <summary>
    /// Adds reminder storage backed by Google Cloud Firestore.
    /// </summary>
    /// <param name="builder">
    /// The builder.
    /// </param>
    /// <param name="configure">
    /// The delegate used to configure the reminder store.
    /// </param>
    /// <returns>
    /// The provided <see cref="ISiloBuilder"/>, for chaining.
    /// </returns>
    public static ISiloBuilder UseFirestoreReminderService(this ISiloBuilder builder,
        Action<FirestoreOptions> configure)
    {
        ArgumentNullException.ThrowIfNull(builder);
        builder.Services.UseFirestoreReminderService(configure);
        return builder;
    }

    /// <summary>
    /// Adds reminder storage backed by Google Cloud Firestore.
    /// </summary>
    /// <param name="builder">
    /// The builder.
    /// </param>
    /// <param name="configureOptions">
    /// The configuration delegate.
    /// </param>
    /// <returns>
    /// The provided <see cref="ISiloBuilder"/>, for chaining.
    /// </returns>
    public static ISiloBuilder UseFirestoreReminderService(this ISiloBuilder builder,
        Action<OptionsBuilder<FirestoreOptions>> configureOptions)
    {
        ArgumentNullException.ThrowIfNull(builder);
        builder.Services.UseFirestoreReminderService(configureOptions);
        return builder;
    }
}
