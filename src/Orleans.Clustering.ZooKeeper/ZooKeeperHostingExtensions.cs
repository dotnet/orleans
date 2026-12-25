using System;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Orleans.Messaging;
using Orleans.Runtime.Membership;
using Orleans.Configuration;

namespace Orleans.Hosting
{
    /// <summary>
    /// Provides extension methods for configuring ZooKeeper clustering.
    /// </summary>
    public static class ZooKeeperHostingExtensions
    {
        /// <summary>
        /// Configures the silo to use ZooKeeper for cluster membership.
        /// </summary>
        /// <param name="builder">
        /// The builder.
        /// </param>
        /// <param name="configureOptions">
        /// The configuration delegate.
        /// </param>
        /// <returns>
        /// The provided <see cref="ISiloBuilder"/>.
        /// </returns>
        public static ISiloBuilder UseZooKeeperClustering(
            this ISiloBuilder builder,
            Action<ZooKeeperClusteringSiloOptions> configureOptions)
        {
            ArgumentNullException.ThrowIfNull(builder);
            var services = builder.Services;
            if (configureOptions != null)
            {
                services.Configure(configureOptions);
            }

            services.AddSingleton<IMembershipTable, ZooKeeperBasedMembershipTable>();
            return builder;
        }

        /// <summary>
        /// Configures the silo to use ZooKeeper for cluster membership.
        /// </summary>
        /// <param name="builder">
        /// The builder.
        /// </param>
        /// <param name="configureOptions">
        /// The configuration delegate.
        /// </param>
        /// <returns>
        /// The provided <see cref="ISiloBuilder"/>.
        /// </returns>
        public static ISiloBuilder UseZooKeeperClustering(
            this ISiloBuilder builder,
            Action<OptionsBuilder<ZooKeeperClusteringSiloOptions>> configureOptions)
        {
            ArgumentNullException.ThrowIfNull(builder);
            var services = builder.Services;
            configureOptions?.Invoke(services.AddOptions<ZooKeeperClusteringSiloOptions>());
            services.AddSingleton<IMembershipTable, ZooKeeperBasedMembershipTable>();
            return builder;
        }

        /// <summary>
        /// Configure the client to use ZooKeeper for clustering.
        /// </summary>
        /// <param name="builder">
        /// The builder.
        /// </param>
        /// <param name="configureOptions">
        /// The configuration delegate.
        /// </param>
        /// <returns>
        /// The provided <see cref="IClientBuilder"/>.
        /// </returns>
        public static IClientBuilder UseZooKeeperClustering(
            this IClientBuilder builder,
            Action<ZooKeeperGatewayListProviderOptions> configureOptions)
        {
            ArgumentNullException.ThrowIfNull(builder);
            var services = builder.Services;
            if (configureOptions != null)
            {
                services.Configure(configureOptions);
            }

            services.AddSingleton<IGatewayListProvider, ZooKeeperGatewayListProvider>();
            return builder;
        }

        /// <summary>
        /// Configure the client to use ZooKeeper for clustering.
        /// </summary>
        /// <param name="builder">
        /// The builder.
        /// </param>
        /// <param name="configureOptions">
        /// The configuration delegate.
        /// </param>
        /// <returns>
        /// The provided <see cref="IClientBuilder"/>.
        /// </returns>
        public static IClientBuilder UseZooKeeperClustering(
            this IClientBuilder builder,
            Action<OptionsBuilder<ZooKeeperGatewayListProviderOptions>> configureOptions)
        {
            ArgumentNullException.ThrowIfNull(builder);
            var services = builder.Services;
            configureOptions?.Invoke(services.AddOptions<ZooKeeperGatewayListProviderOptions>());
            services.AddSingleton<IGatewayListProvider, ZooKeeperGatewayListProvider>();
            return builder;
        }
    }
}
