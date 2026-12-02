using Microsoft.EntityFrameworkCore;
using RecipeBox.Data;
using RecipeBox.DTOs;
using RecipeBox.Models;
using RecipeBox.Repository.Interfaces;
using System.Data;

namespace RecipeBox.Repository
{
    public class UserRepository: IUserRepository
    {
        private readonly DBContextRecipeBox _context;
        public UserRepository(DBContextRecipeBox context)
        {
            _context = context;
        }
        public async Task<PagedResult<User>> GetAllAsync(CancellationToken cancellationToken, int page, int pageSize, string? email)
        {
            IQueryable<User> query = _context.Users;

            if (!string.IsNullOrWhiteSpace(email))
            {
                query = query.Where(x => x.Email.Contains(email));
            }

            var totalCount = await query.CountAsync(cancellationToken);
            var userList = await query
                                   .OrderBy(x => x.Id)
                                   .Skip((page - 1) * pageSize)
                                   .Take(pageSize)
                                   .ToListAsync(cancellationToken);
            return new PagedResult<User>
            {
                Items = userList,
                Page = page,
                PageSize = pageSize,
                TotalCount = totalCount
            };
        }
        public Task<User?> GetByIdAsync(int id, CancellationToken cancellationToken)
        {
            return _context.Users.AsNoTracking().FirstOrDefaultAsync(user => user.Id == id, cancellationToken);
        }
        public Task<User?> GetByEmailAsync(string email, CancellationToken cancellationToken)
        {
            return _context.Users.AsNoTracking().FirstOrDefaultAsync(user => user.Email == email, cancellationToken);
        }

        public Task<bool> IsTokenCurrentAsync(int id, int authVersion, CancellationToken cancellationToken)
        {
            return _context.Users.AnyAsync(user =>
                user.Id == id && !user.IsBlocked && user.AuthVersion == authVersion, cancellationToken);
        }

        public async Task<bool> TryCreateLoginSessionAsync(UserSession session, string? upgradedPasswordHash,
            CancellationToken cancellationToken)
        {
            // Keep the account check valid until the session is committed.
            await using var transaction = await _context.Database
                .BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken);

            var isCurrent = upgradedPasswordHash is null
                ? await IsTokenCurrentAsync(session.UserId, session.AuthVersion, cancellationToken)
                : await TryUpdatePasswordHashAsync(session.UserId, session.AuthVersion, upgradedPasswordHash,
                    incrementAuthVersion: false, cancellationToken);
            if (!isCurrent)
                return false;

            _context.UserSessions.Add(session);
            await _context.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            return true;
        }

        private IQueryable<UserSession> ActiveSessionsByHash(byte[] tokenHash)
        {
            return _context.UserSessions.Where(session =>
                session.RefreshTokenHash == tokenHash &&
                session.RevokedAt == null &&
                session.ExpiresAt > DateTime.UtcNow &&
                !session.User.IsBlocked &&
                session.AuthVersion == session.User.AuthVersion);
        }

        public Task<UserSession?> GetActiveSessionByRefreshTokenHashAsync(byte[] tokenHash, CancellationToken cancellationToken)
        {
            return ActiveSessionsByHash(tokenHash)
                .AsNoTracking()
                .Include(session => session.User)
                .SingleOrDefaultAsync(cancellationToken);
        }

        public async Task<bool> TryRotateRefreshTokenAsync(UserSession session, byte[] newTokenHash, DateTime refreshedAtUtc,
            DateTime expiresAtUtc, CancellationToken cancellationToken)
        {
            var affectedRows = await ActiveSessionsByHash(session.RefreshTokenHash)
                .Where(current => current.Id == session.Id &&
                    current.UserId == session.UserId && current.AuthVersion == session.AuthVersion)
                .ExecuteUpdateAsync(setters => setters
                    .SetProperty(current => current.RefreshTokenHash, newTokenHash)
                    .SetProperty(current => current.LastRefreshedAt, refreshedAtUtc)
                    .SetProperty(current => current.ExpiresAt, expiresAtUtc), cancellationToken);

            return affectedRows == 1;
        }

        public async Task<User> CreateAsync(User user, CancellationToken cancellationToken)
        {
            user.Id = 0;
            _context.Users.Add(user);
            await _context.SaveChangesAsync(cancellationToken);

            return user;
        }
        public async Task<bool> UpdateRoleAsync(int id, string role, CancellationToken cancellationToken)
        {
            var affectedRows = await _context.Users.Where(user => user.Id == id)
                .ExecuteUpdateAsync(setters => setters
                    .SetProperty(user => user.Role, role)
                    .SetProperty(user => user.AuthVersion,
                        user => user.Role == role ? user.AuthVersion : user.AuthVersion + 1), cancellationToken);
            return affectedRows > 0;
        }

        public async Task<bool> UpdateBlockStatusAsync(int id, bool isBlocked, CancellationToken cancellationToken)
        {
            var affectedRows = await _context.Users.Where(user => user.Id == id)
                .ExecuteUpdateAsync(setters => setters
                    .SetProperty(user => user.IsBlocked, isBlocked)
                    .SetProperty(user => user.AuthVersion,
                        user => isBlocked && !user.IsBlocked ? user.AuthVersion + 1 : user.AuthVersion), cancellationToken);
            return affectedRows > 0;
        }
        public async Task<bool> DeleteAsync(int id, CancellationToken cancellationToken)
        {
            var user = await _context.Users.FirstOrDefaultAsync(ing => ing.Id == id, cancellationToken);
            if (user == null)
                return false;
            _context.Users.Remove(user);
            await _context.SaveChangesAsync(cancellationToken);

            return true;
        }

        public async Task<bool> TryUpdatePasswordHashAsync(int id, int expectedAuthVersion, string passwordHash,
            bool incrementAuthVersion, CancellationToken cancellationToken)
        {
            var affectedRows = await _context.Users
                .Where(user => user.Id == id && !user.IsBlocked && user.AuthVersion == expectedAuthVersion)
                .ExecuteUpdateAsync(setters =>
                {
                    setters.SetProperty(user => user.PasswordHash, passwordHash);
                    if (incrementAuthVersion)
                    {
                        setters.SetProperty(user => user.AuthVersion, user => user.AuthVersion + 1);
                    }
                }, cancellationToken);

            return affectedRows > 0;
        }

    }
}
