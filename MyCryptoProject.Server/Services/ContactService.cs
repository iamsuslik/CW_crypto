using Microsoft.Extensions.Options;
using MyCryptoProject.Contracts.Contacts;
using MyCryptoProject.Server.Data.Abstractions;
using MyCryptoProject.Server.Data.Entities;

namespace MyCryptoProject.Server.Services
{
    public sealed class ContactService
    {
        private const int MaxLoginInput = 64;

        private readonly IContactStore _contacts;
        private readonly IUserStore _users;
        private readonly TimeProvider _time;
        private readonly ChatOptions _opt;

        public ContactService(IContactStore contacts, IUserStore users, TimeProvider time, IOptions<ChatOptions> options)
        {
            _contacts = contacts;
            _users = users;
            _time = time;
            _opt = options.Value;
        }

        public async Task<OpResult<ContactInfo>> AddAsync(Guid ownerId, string login, CancellationToken ct = default)
        {
            string key = NormalizeLogin(login);
            if (key == null)
                return OpResult<ContactInfo>.Fail(OpStatus.InvalidInput, "Введите логин.");

            User target = await _users.FindByLoginKeyAsync(key, ct);
            if (target == null)
                return OpResult<ContactInfo>.Fail(OpStatus.NotFound, "Пользователь с таким логином не найден.");
            if (target.Id == ownerId)
                return OpResult<ContactInfo>.Fail(OpStatus.InvalidInput, "Нельзя добавить в контакты самого себя.");

            if (await _contacts.CountAsync(ownerId, ct) >= _opt.MaxContactsPerUser)
                return OpResult<ContactInfo>.Fail(OpStatus.LimitReached, $"Достигнут предел контактов ({_opt.MaxContactsPerUser}).");

            var contact = new Contact
            {
                OwnerId = ownerId,
                ContactUserId = target.Id,
                CreatedAtUtc = _time.GetUtcNow().UtcDateTime
            };

            if (!await _contacts.TryAddAsync(contact, ct))
                return OpResult<ContactInfo>.Fail(OpStatus.Conflict, "Этот пользователь уже есть в ваших контактах.");

            return OpResult<ContactInfo>.Success(new ContactInfo(target.Id, target.Login, contact.CreatedAtUtc));
        }

        public async Task<OpResult<bool>> RemoveAsync(Guid ownerId, Guid contactUserId, CancellationToken ct = default)
        {
            return await _contacts.RemoveAsync(ownerId, contactUserId, ct)
                ? OpResult<bool>.Success(true)
                : OpResult<bool>.Fail(OpStatus.NotFound, "Такого контакта нет.");
        }

        public async Task<IReadOnlyList<ContactInfo>> ListAsync(Guid ownerId, CancellationToken ct = default)
        {
            var result = new List<ContactInfo>();
            foreach (Contact c in await _contacts.ListAsync(ownerId, ct))
            {
                User u = await _users.FindByIdAsync(c.ContactUserId, ct);
                if (u == null) continue;
                result.Add(new ContactInfo(u.Id, u.Login, DateTime.SpecifyKind(c.CreatedAtUtc, DateTimeKind.Utc)));
            }
            return result;
        }

        internal static string NormalizeLogin(string login)
        {
            string s = login?.Trim();
            if (string.IsNullOrEmpty(s) || s.Length > MaxLoginInput) return null;
            return s.ToLowerInvariant();
        }
    }
}
