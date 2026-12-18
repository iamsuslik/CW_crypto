using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using MyCryptoProject.Contracts;
using MyCryptoProject.Contracts.Auth;
using MyCryptoProject.Contracts.Chats;
using MyCryptoProject.Contracts.Contacts;
using MyCryptoProject.Contracts.Fragments;

namespace MyCryptoProject.ClientLogic.Api
{
    public sealed class ApiClient
    {
        private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

        private readonly HttpClient _http;

        public AppSession Session { get; }

        public ApiClient(HttpClient http, AppSession session)
        {
            _http = http ?? throw new ArgumentNullException(nameof(http));
            Session = session ?? throw new ArgumentNullException(nameof(session));
        }

        // вход и выход

        public Task<ApiResult<UserInfo>> RegisterAsync(string login, string password, CancellationToken ct = default)
            => SendAsync<UserInfo>(HttpMethod.Post, "auth/register", new RegisterRequest(login, password), authorized: false, ct);

        public async Task<ApiResult<AuthResponse>> LoginAsync(string login, string password, CancellationToken ct = default)
        {
            var result = await SendAsync<AuthResponse>(HttpMethod.Post, "auth/login", new LoginRequest(login, password), authorized: false, ct)
                .ConfigureAwait(false);
            if (result.IsOk) Session.Start(result.Value);
            return result;
        }


        public async Task<ApiResult> LogoutAsync(CancellationToken ct = default)
        {
            ApiResult result;
            try { result = await SendAsync<Empty>(HttpMethod.Post, "auth/logout", null, authorized: true, ct).ConfigureAwait(false); }
            finally { Session.End(SessionEndReason.LoggedOut); }
            return result;
        }

        public Task<ApiResult<UserInfo>> GetMeAsync(CancellationToken ct = default)
            => SendAsync<UserInfo>(HttpMethod.Get, "auth/me", null, authorized: true, ct);

        // контакты

        public Task<ApiResult<List<ContactInfo>>> GetContactsAsync(CancellationToken ct = default)
            => SendAsync<List<ContactInfo>>(HttpMethod.Get, "contacts", null, authorized: true, ct);

        public Task<ApiResult<ContactInfo>> AddContactAsync(string login, CancellationToken ct = default)
            => SendAsync<ContactInfo>(HttpMethod.Post, "contacts", new AddContactRequest(login), authorized: true, ct);

        public async Task<ApiResult> RemoveContactAsync(Guid userId, CancellationToken ct = default)
            => await SendAsync<Empty>(HttpMethod.Delete, $"contacts/{userId}", null, authorized: true, ct).ConfigureAwait(false);

        // заявки в контакты

        public Task<ApiResult<List<ContactRequestInfo>>> GetContactRequestsAsync(CancellationToken ct = default)
            => SendAsync<List<ContactRequestInfo>>(HttpMethod.Get, "contacts/requests", null, authorized: true, ct);

        public Task<ApiResult<ContactInfo>> AcceptContactRequestAsync(Guid userId, CancellationToken ct = default)
            => SendAsync<ContactInfo>(HttpMethod.Post, $"contacts/requests/{userId}/accept", null, authorized: true, ct);

        public async Task<ApiResult> RejectContactRequestAsync(Guid userId, CancellationToken ct = default)
            => await SendAsync<Empty>(HttpMethod.Post, $"contacts/requests/{userId}/reject", null, authorized: true, ct).ConfigureAwait(false);

        // чаты

        public Task<ApiResult<List<ChatInfo>>> GetChatsAsync(CancellationToken ct = default)
            => SendAsync<List<ChatInfo>>(HttpMethod.Get, "chats", null, authorized: true, ct);

        public Task<ApiResult<ChatInfo>> GetChatAsync(Guid chatId, CancellationToken ct = default)
            => SendAsync<ChatInfo>(HttpMethod.Get, $"chats/{chatId}", null, authorized: true, ct);

        public Task<ApiResult<ChatInfo>> CreateChatAsync(CreateChatRequest request, CancellationToken ct = default)
            => SendAsync<ChatInfo>(HttpMethod.Post, "chats", request, authorized: true, ct);

        public Task<ApiResult<ChatInfo>> AcceptChatAsync(Guid chatId, byte[] publicKey, CancellationToken ct = default)
            => SendAsync<ChatInfo>(HttpMethod.Post, $"chats/{chatId}/accept", new AcceptChatRequest(publicKey), authorized: true, ct);

        public Task<ApiResult<ChatInfo>> RejectChatAsync(Guid chatId, CancellationToken ct = default)
            => SendAsync<ChatInfo>(HttpMethod.Post, $"chats/{chatId}/reject", null, authorized: true, ct);

        public Task<ApiResult<ChatInfo>> CloseChatAsync(Guid chatId, CancellationToken ct = default)
            => SendAsync<ChatInfo>(HttpMethod.Post, $"chats/{chatId}/close", null, authorized: true, ct);

        public Task<ApiResult<ChatInfo>> ConnectChatAsync(Guid chatId, CancellationToken ct = default)
            => SendAsync<ChatInfo>(HttpMethod.Post, $"chats/{chatId}/connect", null, authorized: true, ct);

        public Task<ApiResult<ChatInfo>> DisconnectChatAsync(Guid chatId, CancellationToken ct = default)
            => SendAsync<ChatInfo>(HttpMethod.Post, $"chats/{chatId}/disconnect", null, authorized: true, ct);

        // фрагменты

        public Task<ApiResult<FragmentAccepted>> SendFragmentAsync(Guid chatId, SendFragmentRequest fragment, CancellationToken ct = default)
            => SendAsync<FragmentAccepted>(HttpMethod.Post, $"chats/{chatId}/fragments", fragment, authorized: true, ct);


        // Пустой ответ (204): данных нет, важен только успех
        private sealed class Empty { }

        private async Task<ApiResult<T>> SendAsync<T>(HttpMethod method, string url, object body, bool authorized, CancellationToken ct)
        {
            using var request = new HttpRequestMessage(method, url);

            if (authorized)
            {
                string token = Session.Token;
                if (token == null)
                    return Fail<T>(ApiCodes.Unauthorized, "Вы не вошли в систему.", 0);
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            }

            if (body != null)
                request.Content = JsonContent.Create(body, body.GetType(), options: JsonOptions);

            try
            {
                using HttpResponseMessage response = await _http.SendAsync(request, HttpCompletionOption.ResponseContentRead, ct).ConfigureAwait(false);

                if (response.IsSuccessStatusCode)
                    return await ReadSuccessAsync<T>(response, ct).ConfigureAwait(false);

                return await ReadFailureAsync<T>(response, authorized, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (OperationCanceledException)
            {
                return Fail<T>(ApiCodes.Timeout, "Сервер не ответил вовремя.", 0);
            }
            catch (HttpRequestException)
            {
                return Fail<T>(ApiCodes.Network, "Нет связи с сервером.", 0);
            }
            catch (IOException)
            {
                return Fail<T>(ApiCodes.Network, "Соединение с сервером прервано.", 0);
            }
        }

        private static async Task<ApiResult<T>> ReadSuccessAsync<T>(HttpResponseMessage response, CancellationToken ct)
        {
            if (typeof(T) == typeof(Empty))
                return ApiResult<T>.Success(default);   // ответ без данных (204): тело не читаем

            try
            {
                T value = await response.Content.ReadFromJsonAsync<T>(JsonOptions, ct).ConfigureAwait(false);
                if (value == null)
                    return Fail<T>(ApiCodes.BadResponse, "Сервер вернул пустой ответ.", (int)response.StatusCode);
                return ApiResult<T>.Success(value);
            }
            catch (JsonException)
            {
                return Fail<T>(ApiCodes.BadResponse, "Ответ сервера не удалось разобрать.", (int)response.StatusCode);
            }
            catch (NotSupportedException)
            {
                return Fail<T>(ApiCodes.BadResponse, "Сервер вернул ответ неожиданного типа.", (int)response.StatusCode);
            }
        }

        private async Task<ApiResult<T>> ReadFailureAsync<T>(HttpResponseMessage response, bool authorized, CancellationToken ct)
        {
            int status = (int)response.StatusCode;
            ApiError error = null;
            try { error = await response.Content.ReadFromJsonAsync<ApiError>(JsonOptions, ct).ConfigureAwait(false); }
            catch (JsonException) { }
            catch (NotSupportedException) { }

            string code = !string.IsNullOrEmpty(error?.Code) ? error.Code : "http_" + status;
            string message = !string.IsNullOrEmpty(error?.Message) ? error.Message : $"Сервер вернул ошибку {status}.";

            // 401 при входе означает неверный пароль (код invalid_credentials), а не конец сеанса.
            // Сеанс заканчивается только когда закрытый запрос отклонён с кодом unauthorized
            if (authorized && response.StatusCode == HttpStatusCode.Unauthorized && code == ApiCodes.Unauthorized)
                Session.End(SessionEndReason.Expired);

            return Fail<T>(code, message, status);
        }

        private static ApiResult<T> Fail<T>(string code, string message, int status)
            => ApiResult<T>.Failure(new ApiFailure(code, message, status));
    }
}
