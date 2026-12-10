using System.Reflection;
using Microsoft.Extensions.DependencyInjection;
using Orleans.Transactions.Abstractions;

namespace Orleans.Transactions
{
    internal sealed class TransactionCommitterAttributeMapper : IAttributeToFactoryMapper<TransactionCommitterAttribute>
    {
        private static readonly MethodInfo CreateMethodInfo = typeof(TransactionCommitterAttributeMapper).GetMethod(nameof(Create), BindingFlags.Static | BindingFlags.NonPublic)!;

        public Factory<IGrainContext, object> GetFactory(ParameterInfo parameter, TransactionCommitterAttribute attribute)
        {
            var genericCreate = CreateMethodInfo.MakeGenericMethod(parameter.ParameterType.GetGenericArguments());
            return genericCreate.CreateDelegate<Factory<IGrainContext, object>>(attribute);
        }

        private static ITransactionCommitter<TState> Create<TState>(TransactionCommitterAttribute config, IGrainContext context) where TState : class, new()
        {
            var factory = context.ActivationServices.GetRequiredService<ITransactionCommitterFactory>();
            return factory.Create<TState>(config);
        }
    }
}
