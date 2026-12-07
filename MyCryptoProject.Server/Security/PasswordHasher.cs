using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Options;

namespace MyCryptoProject.Server.Security
{
    public sealed class PasswordHasher
    {
        private const int SaltSize = 16;
        private const int HashSize = 32;
        private const string Prefix = "pbkdf2-sha256";
        private const int MaxAcceptedIterations = 50_000_000;

        private readonly int _iterations;
        private readonly Lazy<string> _dummyHash;

        public PasswordHasher(IOptions<AuthOptions> options)
        {
            _iterations = options.Value.PasswordIterations;
            if (_iterations < 1) throw new ArgumentOutOfRangeException(nameof(options), "Число итераций должно быть положительным.");
            _dummyHash = new Lazy<string>(() => Hash("dummy-password-for-constant-time"));
        }

        public string DummyHash => _dummyHash.Value;

        public string Hash(string password)
        {
            if (password == null) throw new ArgumentNullException(nameof(password));
            byte[] salt = RandomNumberGenerator.GetBytes(SaltSize);
            byte[] hash = Rfc2898DeriveBytes.Pbkdf2(
                Encoding.UTF8.GetBytes(password), salt, _iterations, HashAlgorithmName.SHA256, HashSize);
            return $"{Prefix}${_iterations}${Convert.ToBase64String(salt)}${Convert.ToBase64String(hash)}";
        }

        public bool Verify(string password, string stored)
        {
            if (password == null || stored == null) return false;

            string[] parts = stored.Split('$');
            if (parts.Length != 4 || parts[0] != Prefix) return false;
            if (!int.TryParse(parts[1], out int iterations) || iterations < 1 || iterations > MaxAcceptedIterations) return false;

            byte[] salt, expected;
            try
            {
                salt = Convert.FromBase64String(parts[2]);
                expected = Convert.FromBase64String(parts[3]);
            }
            catch (FormatException)
            {
                return false;
            }
            if (expected.Length == 0) return false;

            byte[] actual = Rfc2898DeriveBytes.Pbkdf2(
                Encoding.UTF8.GetBytes(password), salt, iterations, HashAlgorithmName.SHA256, expected.Length);

            return CryptographicOperations.FixedTimeEquals(actual, expected);
        }
    }
}
