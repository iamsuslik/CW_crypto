using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace MyCryptoProject.Server.Messaging
{
    public static class BrokerServiceCollectionExtensions
    {
        public static IServiceCollection AddFragmentBroker(this IServiceCollection services, IConfiguration config)
        {
            services.Configure<BrokerOptions>(config.GetSection("Broker"));
            services.AddSingleton<IFragmentBroker, RabbitMqBroker>();
            return services;
        }
    }
}
