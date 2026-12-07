using System.Security.Cryptography;
using System.Text;

namespace MyCryptoProject.Server.Security
{
    public static class TokenService
    {
        public const int MaxTokenLength = 64;

        public static (string token, byte[] hash) Create()
        {
            byte[] raw = RandomNumberGenerator.GetBytes(32);
            string token = Convert.ToBase64String(raw).TrimEnd('=').Replace('+', '-').Replace('/', '_');
            return (token, HashToken(token));
        }

        public static byte[] HashToken(string token) => SHA256.HashData(Encoding.UTF8.GetBytes(token));
    }
}
