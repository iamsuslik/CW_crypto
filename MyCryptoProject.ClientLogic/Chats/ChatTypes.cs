using MyCryptoProject.ClientLogic.Messaging;
using MyCryptoProject.Contracts.Chats;

namespace MyCryptoProject.ClientLogic.Chats
{
    public sealed class ChatServiceOptions
    {
        public TimeSpan PollInterval { get; set; } = TimeSpan.FromSeconds(4);

        public void Validate()
        {
            if (PollInterval <= TimeSpan.Zero) throw new InvalidOperationException("Интервал опроса должен быть положительным.");
        }
    }

    public class ChatResult : MessagingResult
    {
        public bool WillRetry { get; init; }

        public static ChatResult Ok() => new();
        public static ChatResult Fail(string code, string message, bool willRetry = false) => new() { ErrorCode = code, ErrorMessage = message, WillRetry = willRetry };
    }

    public sealed class ChatResult<T> : ChatResult
    {
        public T Value { get; init; }
        public static ChatResult<T> Ok(T value) => new() { Value = value };
        public new static ChatResult<T> Fail(string code, string message, bool willRetry = false) => new() { ErrorCode = code, ErrorMessage = message, WillRetry = willRetry };
    }


    public sealed class PollResult
    {
        public bool Succeeded { get; init; }
        public string ErrorCode { get; init; }
        public int Changes { get; init; }
        public static PollResult Ok(int changes) => new() { Succeeded = true, Changes = changes };
        public static PollResult Fail(string code) => new() { Succeeded = false, ErrorCode = code };
    }

    public sealed class InvitationEventArgs : EventArgs
    {
        public ChatInfo Invitation { get; }
        public InvitationEventArgs(ChatInfo invitation) { Invitation = invitation; }
    }

    public sealed class ChatIdEventArgs : EventArgs
    {
        public Guid ChatId { get; }
        public ChatIdEventArgs(Guid chatId) { ChatId = chatId; }
    }

    public sealed class ChatClosedEventArgs : EventArgs
    {
        public Guid ChatId { get; }
        public string Reason { get; }
        public ChatClosedEventArgs(Guid chatId, string reason) { ChatId = chatId; Reason = reason; }
    }

    public static class ChatCodes
    {
        public const string NotFound = "chat_not_found";
        public const string InvalidInput = "invalid_input";
        public const string LocalError = "local_error";
        public const string NotInvitee = "not_invitee";
        public const string Unsupported = "unsupported";
        public const string Disposed = "disposed";
    }
}
