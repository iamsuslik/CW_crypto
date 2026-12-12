namespace MyCryptoProject.Server.Services
{
    public sealed class ChatOptions
    {
        public int InviteLifetimeDays { get; set; } = 7;

        public int ClosedRetentionDays { get; set; } = 7;

        public int MaxOpenChatsPerUser { get; set; } = 100;

        public int MaxContactsPerUser { get; set; } = 200;

        public bool IsValid(out string problem)
        {
            problem = null;
            if (InviteLifetimeDays < 1) problem = "Chats:InviteLifetimeDays должно быть положительным.";
            else if (ClosedRetentionDays < 1) problem = "Chats:ClosedRetentionDays должно быть положительным.";
            else if (MaxOpenChatsPerUser < 1) problem = "Chats:MaxOpenChatsPerUser должно быть положительным.";
            else if (MaxContactsPerUser < 1) problem = "Chats:MaxContactsPerUser должно быть положительным.";
            return problem == null;
        }
    }
}
