using System;
using System.IO;
using System.Text.Json;
using MyCryptoProject.ClientLogic.Presentation;

namespace MyCryptoProject.Client
{
    internal sealed class ClientSettings
    {
        public const string DefaultAddress = "http://localhost:5000/";
        public const string FileName = "client.settings.json";

        public string ServerAddress { get; set; } = DefaultAddress;

        public static Uri LoadServerUri(FileLog log)
        {
            string address = null;
            string fromEnv = Environment.GetEnvironmentVariable("MYCRYPTOCHAT_SERVER");
            if (!string.IsNullOrWhiteSpace(fromEnv)) address = fromEnv.Trim();
            else
            {
                string path = Path.Combine(AppContext.BaseDirectory, FileName);
                if (File.Exists(path))
                {
                    try
                    {
                        var s = JsonSerializer.Deserialize<ClientSettings>(File.ReadAllText(path),
                            new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
                        if (!string.IsNullOrWhiteSpace(s?.ServerAddress)) address = s.ServerAddress.Trim();
                    }
                    catch (Exception ex)
                    {
                        log.Error("Не удалось прочитать " + FileName + ", берётся адрес по умолчанию", ex);
                    }
                }
            }

            address ??= DefaultAddress;
            if (!Uri.TryCreate(address, UriKind.Absolute, out Uri uri) || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
                throw new InvalidOperationException("Неверный адрес сервера: «" + address + "». Нужен адрес вида http://localhost:5000/");
            return uri;
        }
    }
}
