using System.Diagnostics.CodeAnalysis;

namespace Orleans.Hosting;

/// <summary>
/// Extensions for configuring grain call filters.
/// </summary>
public static class ClientBuilderGrainCallFilterExtensions
{
    /// <summary>
    /// Adds an <see cref="IIncomingGrainCallFilter"/> to the filter pipeline.
    /// </summary>
    /// <param name="builder">The builder.</param>
    /// <param name="filter">The filter.</param>
    /// <returns>The builder.</returns>
    public static IClientBuilder AddIncomingGrainCallFilter(this IClientBuilder builder, IIncomingGrainCallFilter filter)
    {
        ArgumentNullException.ThrowIfNull(builder);
        builder.Services.AddIncomingGrainCallFilter(filter);
        return builder;
    }

    /// <summary>
    /// Adds an <see cref="IIncomingGrainCallFilter"/> to the filter pipeline.
    /// </summary>
    /// <typeparam name="TImplementation">The filter implementation type.</typeparam>
    /// <param name="builder">The builder.</param>
    /// <returns>The builder.</returns>
    public static IClientBuilder AddIncomingGrainCallFilter<
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TImplementation>(
        this IClientBuilder builder)
        where TImplementation : class, IIncomingGrainCallFilter
    {
        ArgumentNullException.ThrowIfNull(builder);
        builder.Services.AddIncomingGrainCallFilter<TImplementation>();
        return builder;
    }

    /// <summary>
    /// Adds an <see cref="IIncomingGrainCallFilter"/> to the filter pipeline via a delegate.
    /// </summary>
    /// <param name="builder">The builder.</param>
    /// <param name="filter">The filter.</param>
    /// <returns>The builder.</returns>
    public static IClientBuilder AddIncomingGrainCallFilter(this IClientBuilder builder, IncomingGrainCallFilterDelegate filter)
    {
        ArgumentNullException.ThrowIfNull(builder);
        builder.Services.AddIncomingGrainCallFilter(filter);
        return builder;
    }

    /// <summary>
    /// Adds an <see cref="IOutgoingGrainCallFilter"/> to the filter pipeline.
    /// </summary>
    /// <param name="builder">The builder.</param>
    /// <param name="filter">The filter.</param>
    /// <returns>The <see cref="IClientBuilder"/>.</returns>
    public static IClientBuilder AddOutgoingGrainCallFilter(this IClientBuilder builder, IOutgoingGrainCallFilter filter)
    {
        ArgumentNullException.ThrowIfNull(builder);
        builder.Services.AddOutgoingGrainCallFilter(filter);
        return builder;
    }

    /// <summary>
    /// Adds an <see cref="IOutgoingGrainCallFilter"/> to the filter pipeline.
    /// </summary>
    /// <typeparam name="TImplementation">The filter implementation type.</typeparam>
    /// <param name="builder">The builder.</param>
    /// <returns>The <see cref="IClientBuilder"/>.</returns>
    public static IClientBuilder AddOutgoingGrainCallFilter<
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TImplementation>(
        this IClientBuilder builder)
        where TImplementation : class, IOutgoingGrainCallFilter
    {
        ArgumentNullException.ThrowIfNull(builder);
        builder.Services.AddOutgoingGrainCallFilter<TImplementation>();
        return builder;
    }

    /// <summary>
    /// Adds an <see cref="IOutgoingGrainCallFilter"/> to the filter pipeline via a delegate.
    /// </summary>
    /// <param name="builder">The builder.</param>
    /// <param name="filter">The filter.</param>
    /// <returns>The <see cref="IClientBuilder"/>.</returns>
    public static IClientBuilder AddOutgoingGrainCallFilter(this IClientBuilder builder, OutgoingGrainCallFilterDelegate filter)
    {
        ArgumentNullException.ThrowIfNull(builder);
        builder.Services.AddOutgoingGrainCallFilter(filter);
        return builder;
    }
}
