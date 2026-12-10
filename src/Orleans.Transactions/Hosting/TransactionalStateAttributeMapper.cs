using System.Reflection;
using Microsoft.Extensions.DependencyInjection;
using Orleans.Transactions.Abstractions;

namespace Orleans.Transactions
{
    /// <summary>
    /// Maps <see cref="TransactionalStateAttribute"/> parameters to transactional state instances.
    /// </summary>
    public class TransactionalStateAttributeMapper : TransactionalStateAttributeMapper<TransactionalStateAttribute>
    {
        /// <inheritdoc/>
        protected override TransactionalStateConfiguration AttributeToConfig(TransactionalStateAttribute attribute)
        {
            return new TransactionalStateConfiguration(attribute);
        }

        internal static readonly MethodInfo CreateMethodInfo = typeof(TransactionalStateAttributeMapper).GetMethod(nameof(Create), BindingFlags.Static | BindingFlags.NonPublic)!;

        private static ITransactionalState<TState> Create<TState>(TransactionalStateConfiguration config, IGrainContext context) where TState : class, new()
        {
            var factory = context.ActivationServices.GetRequiredService<ITransactionalStateFactory>();
            return factory.Create<TState>(config);
        }
    }

    /// <summary>
    /// Maps transactional state facet attributes to transactional state instances.
    /// </summary>
    /// <typeparam name="TAttribute">The transactional state facet attribute type.</typeparam>
    public abstract class TransactionalStateAttributeMapper<TAttribute> : IAttributeToFactoryMapper<TAttribute>
        where TAttribute : IFacetMetadata, ITransactionalStateConfiguration
    {
        /// <inheritdoc/>
        public Factory<IGrainContext, object> GetFactory(ParameterInfo parameter, TAttribute attribute)
        {
            var config = AttributeToConfig(attribute);
            var genericCreate = TransactionalStateAttributeMapper.CreateMethodInfo.MakeGenericMethod(parameter.ParameterType.GetGenericArguments());
            return genericCreate.CreateDelegate<Factory<IGrainContext, object>>(config);
        }

        /// <summary>
        /// Creates transactional state configuration from a facet attribute.
        /// </summary>
        /// <param name="attribute">The transactional state facet attribute.</param>
        /// <returns>The transactional state configuration.</returns>
        protected abstract TransactionalStateConfiguration AttributeToConfig(TAttribute attribute);
    }
}
