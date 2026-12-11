using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Options;

namespace Chalmers.ILL.Members
{
    // Backs the SuperAdmin account management page. Reuses the same MemberFileStore that
    // FileMembershipProvider/FileRoleProvider read at login time, so changes made here take
    // effect immediately without an app restart.
    public class MemberAdminService : IMemberAdminService
    {
        // Same IdentityV2-compatibility hasher as FileMembershipProvider - see the comment there.
        private static readonly PasswordHasher<MemberAccount> _hasher =
            new PasswordHasher<MemberAccount>(Options.Create(new PasswordHasherOptions
            {
                CompatibilityMode = PasswordHasherCompatibilityMode.IdentityV2
            }));

        private readonly Func<List<MemberAccount>> _load;
        private readonly Action<Action<List<MemberAccount>>> _update;

        // update: read, change and write the accounts as one step (MemberFileStore.Update).
        public MemberAdminService(Func<List<MemberAccount>> load, Action<Action<List<MemberAccount>>> update)
        {
            _load = load;
            _update = update;
        }

        public List<MemberAccount> GetAllMembers() => _load();

        public void CreateMember(string login, string password, List<string> roles)
        {
            if (string.IsNullOrWhiteSpace(login))
                throw new ArgumentException("Inloggningsnamn saknas.");
            if (string.IsNullOrWhiteSpace(password))
                throw new ArgumentException("Lösenord saknas.");

            _update(accounts =>
            {
                if (accounts.Any(a => IsMatch(a, login)))
                    throw new InvalidOperationException($"Kontot \"{login}\" finns redan.");

                accounts.Add(new MemberAccount
                {
                    Login = login,
                    PasswordHash = _hasher.HashPassword(null, password),
                    Roles = roles ?? new List<string>()
                });
            });
        }

        public void SetPassword(string login, string newPassword)
        {
            if (string.IsNullOrWhiteSpace(newPassword))
                throw new ArgumentException("Lösenord saknas.");

            _update(accounts =>
            {
                var account = FindOrThrow(accounts, login);
                account.PasswordHash = _hasher.HashPassword(account, newPassword);
            });
        }

        public void SetRoles(string login, List<string> roles)
        {
            _update(accounts =>
            {
                var account = FindOrThrow(accounts, login);
                account.Roles = roles ?? new List<string>();
            });
        }

        public void DeleteMember(string login)
        {
            _update(accounts => accounts.Remove(FindOrThrow(accounts, login)));
        }

        private static MemberAccount FindOrThrow(List<MemberAccount> accounts, string login)
        {
            var account = accounts.FirstOrDefault(a => IsMatch(a, login));
            if (account == null)
                throw new InvalidOperationException($"Kontot \"{login}\" hittades inte.");
            return account;
        }

        private static bool IsMatch(MemberAccount account, string login) =>
            string.Equals(account.Login, login, StringComparison.OrdinalIgnoreCase);
    }
}
