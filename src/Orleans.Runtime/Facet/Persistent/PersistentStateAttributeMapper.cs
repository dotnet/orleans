using System.Reflection;
using Microsoft.Extensions.DependencyInjection;

namespace Orleans
{
    /// <summary>
    /// Attribute mapper which maps persistent state attributes to a corresponding factory instance.
    /// </summary>
    public class PersistentStateAttributeMapper : IAttributeToFactoryMapper<PersistentStateAttribute>
    {
        private static readonly MethodInfo CreateMethodInfo = typeof(PersistentStateAttributeMapper).GetMethod(nameof(Create), BindingFlags.Static | BindingFlags.NonPublic)!;

        /// <inheritdoc/>
        public Factory<IGrainContext, object> GetFactory(ParameterInfo parameter, PersistentStateAttribute attribute)
        {
            var config = attribute;
            // set state name to parameter name, if not already specified
            if (string.IsNullOrEmpty(config.StateName))
            {
                config = new(parameter.Name!, attribute.StorageName);
            }

            if (!parameter.ParameterType.IsGenericType || !typeof(IPersistentState<>).Equals(parameter.ParameterType.GetGenericTypeDefinition()))
            {
                throw new ArgumentException(
                    $"Parameter '{parameter.Name}' on the constructor for '{parameter.Member.DeclaringType}' has an unsupported type, '{parameter.ParameterType}'. "
                    + $"It must be an instance of generic type '{typeof(IPersistentState<>)}' because it has an associated [PersistentState(...)] attribute.",
                    parameter.Name);
            }

            var genericCreate = CreateMethodInfo.MakeGenericMethod(parameter.ParameterType.GetGenericArguments());
            return genericCreate.CreateDelegate<Factory<IGrainContext, object>>(config);
        }

        private static IPersistentState<TState> Create<TState>(PersistentStateAttribute config, IGrainContext context)
        {
            var factory = context.ActivationServices.GetRequiredService<IPersistentStateFactory>();
            return factory.Create<TState>(context, config);
        }
    }
}
