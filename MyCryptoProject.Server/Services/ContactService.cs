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

        // >Запрос на добавление контакта по логину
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

            DateTime now = _time.GetUtcNow().UtcDateTime;

            Contact mine = await _contacts.FindAsync(ownerId, target.Id, ct);
            if (mine != null)
                return OpResult<ContactInfo>.Fail(OpStatus.Conflict, mine.Status == ContactStatus.Accepted
                    ? "Этот пользователь уже есть в ваших контактах."
                    : "Заявка этому пользователю уже отправлена и ждёт ответа.");

            // встречная заявка уже есть: отправка своей заявки = принятие чужой
            Contact theirs = await _contacts.FindAsync(target.Id, ownerId, ct);
            if (theirs != null && theirs.Status == ContactStatus.Pending)
                return await AcceptAsync(ownerId, target.Id, ct);

            if (await _contacts.CountAsync(ownerId, ct) >= _opt.MaxContactsPerUser)
                return OpResult<ContactInfo>.Fail(OpStatus.LimitReached, $"Достигнут предел контактов ({_opt.MaxContactsPerUser}).");

            var request = new Contact
            {
                OwnerId = ownerId,
                ContactUserId = target.Id,
                Status = ContactStatus.Pending,
                CreatedAtUtc = now
            };
            if (!await _contacts.TryAddAsync(request, ct))
                return OpResult<ContactInfo>.Fail(OpStatus.Conflict, "Заявка этому пользователю уже отправлена.");

            return OpResult<ContactInfo>.Success(new ContactInfo(target.Id, target.Login, now, ContactStates.Pending));
        }

        // Принятие заявки, которую requesterId отправил пользователю userId
        public async Task<OpResult<ContactInfo>> AcceptAsync(Guid userId, Guid requesterId, CancellationToken ct = default)
        {
            Contact req = await _contacts.FindAsync(requesterId, userId, ct);
            if (req == null || req.Status != ContactStatus.Pending)
                return OpResult<ContactInfo>.Fail(OpStatus.NotFound, "Такой заявки нет.");

            User requester = await _users.FindByIdAsync(requesterId, ct);
            if (requester == null)
                return OpResult<ContactInfo>.Fail(OpStatus.NotFound, "Пользователь не найден.");

            // у принимающего появится новая строка, поэтому лимит проверяем и для него
            if (await _contacts.FindAsync(userId, requesterId, ct) == null
                && await _contacts.CountAsync(userId, ct) >= _opt.MaxContactsPerUser)
                return OpResult<ContactInfo>.Fail(OpStatus.LimitReached, $"Достигнут предел контактов ({_opt.MaxContactsPerUser}).");

            DateTime now = _time.GetUtcNow().UtcDateTime;
            if (!await _contacts.AcceptAsync(requesterId, userId, now, ct))
                return OpResult<ContactInfo>.Fail(OpStatus.NotFound, "Такой заявки нет.");

            return OpResult<ContactInfo>.Success(new ContactInfo(requester.Id, requester.Login, now, ContactStates.Accepted));
        }

        // Отклонение входящей заявки от requesterId
        public async Task<OpResult<bool>> RejectAsync(Guid userId, Guid requesterId, CancellationToken ct = default)
            => await _contacts.RemovePendingAsync(requesterId, userId, ct)
                ? OpResult<bool>.Success(true)
                : OpResult<bool>.Fail(OpStatus.NotFound, "Такой заявки нет.");

        // Удаление контакта (у обеих сторон) или отзыв своей исходящей заявки
        public async Task<OpResult<bool>> RemoveAsync(Guid ownerId, Guid contactUserId, CancellationToken ct = default)
        {
            Contact mine = await _contacts.FindAsync(ownerId, contactUserId, ct);
            if (mine == null)
                return OpResult<bool>.Fail(OpStatus.NotFound, "Такого контакта нет.");

            bool removed = await _contacts.RemoveAsync(ownerId, contactUserId, ct);
            if (mine.Status == ContactStatus.Accepted)
                await _contacts.RemoveAsync(contactUserId, ownerId, ct); // контакт взаимный — удаляем и у второй стороны

            return removed
                ? OpResult<bool>.Success(true)
                : OpResult<bool>.Fail(OpStatus.NotFound, "Такого контакта нет.");
        }

        // Подтверждённые контакты пользователя
        public async Task<IReadOnlyList<ContactInfo>> ListAsync(Guid ownerId, CancellationToken ct = default)
        {
            var result = new List<ContactInfo>();
            foreach (Contact c in await _contacts.ListAsync(ownerId, ct))
            {
                if (c.Status != ContactStatus.Accepted) continue;
                User u = await _users.FindByIdAsync(c.ContactUserId, ct);
                if (u == null) continue;
                result.Add(new ContactInfo(u.Id, u.Login, DateTime.SpecifyKind(c.CreatedAtUtc, DateTimeKind.Utc), ContactStates.Accepted));
            }
            return result;
        }

        // Входящие и исходящие заявки, ожидающие ответа
        public async Task<IReadOnlyList<ContactRequestInfo>> ListRequestsAsync(Guid userId, CancellationToken ct = default)
        {
            var result = new List<ContactRequestInfo>();
            foreach (Contact c in await _contacts.ListIncomingAsync(userId, ct))
            {
                User u = await _users.FindByIdAsync(c.OwnerId, ct);
                if (u != null)
                    result.Add(new ContactRequestInfo(u.Id, u.Login, DateTime.SpecifyKind(c.CreatedAtUtc, DateTimeKind.Utc), Incoming: true));
            }
            foreach (Contact c in await _contacts.ListAsync(userId, ct))
            {
                if (c.Status != ContactStatus.Pending) continue;
                User u = await _users.FindByIdAsync(c.ContactUserId, ct);
                if (u != null)
                    result.Add(new ContactRequestInfo(u.Id, u.Login, DateTime.SpecifyKind(c.CreatedAtUtc, DateTimeKind.Utc), Incoming: false));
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
