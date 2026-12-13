using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace MyCryptoProject.Server.Messaging
{
    public static class BrokerServiceCollectionExtensions
    {
        public static IServiceCollection AddFragmentBroker(this IServiceCollection services, IConfiguration config)
        {
            string provider = config["Broker:Provider"];
            if (string.Equals(provider, BrokerOptions.InMemory, System.StringComparison.OrdinalIgnoreCase))
                services.TryAddSingleton<IFragmentBroker, InMemoryFragmentBroker>();
            else
                services.TryAddSingleton<IFragmentBroker, RabbitMqBroker>();
            return services;
        }
    }
}
