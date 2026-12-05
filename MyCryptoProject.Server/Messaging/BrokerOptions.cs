namespace MyCryptoProject.Server.Messaging
{
    public sealed class BrokerOptions
    {
        public string HostName { get; set; } = "localhost";
        public int Port { get; set; } = 5672;
        public string UserName { get; set; } = "guest";
        public string Password { get; set; } = "guest";
        public string VirtualHost { get; set; } = "/";

        public int MessageTtlMs { get; set; } = 10 * 60 * 1000;

        public int QueueIdleExpiryMs { get; set; } = 60 * 60 * 1000;

        public ushort PrefetchCount { get; set; } = 16;
    }
}
