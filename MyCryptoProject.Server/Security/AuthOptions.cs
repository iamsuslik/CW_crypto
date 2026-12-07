namespace MyCryptoProject.Server.Security
{
    public sealed class AuthOptions
    {
        public int PasswordIterations { get; set; } = 600_000;

        public int TokenLifetimeMinutes { get; set; } = 480;

        public int MinLoginLength { get; set; } = 3;
        public int MaxLoginLength { get; set; } = 32;
        public int MinPasswordLength { get; set; } = 8;
        public int MaxPasswordLength { get; set; } = 128;

        public int MaxFailedLogins { get; set; } = 5;

        public int FailedLoginWindowMinutes { get; set; } = 5;

        public int LockoutMinutes { get; set; } = 5;

        public bool IsValid(out string problem)
        {
            problem = null;
            if (PasswordIterations < 1000) problem = "Auth:PasswordIterations должно быть не меньше 1000.";
            else if (TokenLifetimeMinutes < 1) problem = "Auth:TokenLifetimeMinutes должно быть положительным.";
            else if (MinLoginLength < 1 || MaxLoginLength < MinLoginLength) problem = "Auth: некорректные границы длины логина.";
            else if (MinPasswordLength < 1 || MaxPasswordLength < MinPasswordLength) problem = "Auth: некорректные границы длины пароля.";
            else if (MaxFailedLogins < 1 || FailedLoginWindowMinutes < 1 || LockoutMinutes < 1) problem = "Auth: некорректные настройки блокировки.";
            return problem == null;
        }
    }
}
