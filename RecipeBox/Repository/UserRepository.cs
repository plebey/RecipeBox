using Microsoft.EntityFrameworkCore;
using RecipeBox.Data;
using RecipeBox.DTOs;
using RecipeBox.DTOs.User;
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

        private IQueryable<User> CurrentUsers(int id, int authVersion) =>
            _context.Users.Where(user => user.Id == id && !user.IsBlocked && user.AuthVersion == authVersion);

        public Task<bool> IsSessionCurrentAsync(int userId, int authVersion, Guid sessionId, CancellationToken cancellationToken) =>
            CurrentSession(userId, authVersion, sessionId).AnyAsync(cancellationToken);

        public Task<UserSession?> GetCurrentSessionAsync(int userId, int authVersion, Guid sessionId, CancellationToken cancellationToken) =>
            CurrentSession(userId, authVersion, sessionId)
                .AsNoTracking().Include(session => session.User).SingleOrDefaultAsync(cancellationToken);

        public async Task<bool> TryCreateLoginSessionAsync(UserSession session, string? upgradedPasswordHash,
            CancellationToken cancellationToken)
        {
            // Keep the account check valid until the session is committed.
            await using var transaction = await _context.Database
                .BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken);

            var users = CurrentUsers(session.UserId, session.AuthVersion);
            var isCurrent = upgradedPasswordHash is null
                ? await users.AnyAsync(cancellationToken)
                : await users.ExecuteUpdateAsync(setters =>
                    setters.SetProperty(user => user.PasswordHash, upgradedPasswordHash), cancellationToken) == 1;
            if (!isCurrent)
                return false;

            _context.UserSessions.Add(session);
            await _context.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            return true;
        }

        private IQueryable<UserSession> UnexpiredSessions() =>
            _context.UserSessions.Where(session => session.RevokedAt == null && session.ExpiresAt > DateTime.UtcNow);

        private IQueryable<UserSession> ActiveSessions() =>
            UnexpiredSessions().Where(session => !session.User.IsBlocked && session.AuthVersion == session.User.AuthVersion);

        private IQueryable<UserSession> CurrentSession(int userId, int authVersion, Guid sessionId) =>
            ActiveSessions().Where(session =>
                session.Id == sessionId && session.UserId == userId && session.AuthVersion == authVersion);

        public Task<List<UserSessionResponse>> ListActiveSessionsAsync(int userId, int authVersion, Guid currentSessionId,
            CancellationToken cancellationToken)
        {
            return ActiveSessions().AsNoTracking()
                .Where(session => session.UserId == userId && session.AuthVersion == authVersion)
                .OrderByDescending(session => session.LastRefreshedAt)
                .ThenBy(session => session.Id)
                .Select(session => new UserSessionResponse
                {
                    Id = session.Id,
                    CreatedAt = DateTime.SpecifyKind(session.CreatedAt, DateTimeKind.Utc),
                    LastRefreshedAt = DateTime.SpecifyKind(session.LastRefreshedAt, DateTimeKind.Utc),
                    ExpiresAt = DateTime.SpecifyKind(session.ExpiresAt, DateTimeKind.Utc),
                    UserAgent = session.UserAgent,
                    IsCurrent = session.Id == currentSessionId
                })
                .ToListAsync(cancellationToken);
        }

        public async Task<bool> RevokeSessionAsync(int userId, Guid sessionId, CancellationToken cancellationToken)
        {
            var sessions = _context.UserSessions.Where(session => session.UserId == userId && session.Id == sessionId);
            return await SetRevokedAtAsync(sessions, cancellationToken) == 1;
        }

        public Task RevokeOtherSessionsAsync(int userId, int authVersion, Guid currentSessionId,
            CancellationToken cancellationToken)
        {
            var sessions = ActiveSessions().Where(session =>
                session.UserId == userId && session.AuthVersion == authVersion && session.Id != currentSessionId);
            return SetRevokedAtAsync(sessions, cancellationToken);
        }

        private static Task<int> SetRevokedAtAsync(IQueryable<UserSession> sessions, CancellationToken cancellationToken)
        {
            var now = DateTime.UtcNow;
            // Preserve the first revocation and satisfy the timestamp constraint for newly created sessions.
            return sessions.ExecuteUpdateAsync(setters => setters.SetProperty(session => session.RevokedAt,
                session => session.RevokedAt ?? (session.CreatedAt > now ? session.CreatedAt : now)), cancellationToken);
        }

        public Task<UserSession?> GetActiveSessionByRefreshTokenHashAsync(byte[] tokenHash, CancellationToken cancellationToken)
        {
            return ActiveSessions().Where(session => session.RefreshTokenHash == tokenHash)
                .AsNoTracking()
                .Include(session => session.User)
                .SingleOrDefaultAsync(cancellationToken);
        }

        public async Task<bool> TryRotateRefreshTokenAsync(UserSession session, byte[] newTokenHash, DateTime refreshedAtUtc,
            DateTime expiresAtUtc, CancellationToken cancellationToken)
        {
            // Hold the account read lock before writing the session, in the same order as password changes.
            await using var transaction = await _context.Database
                .BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken);
            if (!await CurrentUsers(session.UserId, session.AuthVersion).AnyAsync(cancellationToken))
                return false;

            var affectedRows = await CurrentSession(session.UserId, session.AuthVersion, session.Id)
                .Where(current => current.RefreshTokenHash == session.RefreshTokenHash)
                .ExecuteUpdateAsync(setters => setters
                    .SetProperty(current => current.RefreshTokenHash, newTokenHash)
                    .SetProperty(current => current.LastRefreshedAt, refreshedAtUtc)
                    .SetProperty(current => current.ExpiresAt, expiresAtUtc), cancellationToken);

            if (affectedRows != 1)
                return false;

            await transaction.CommitAsync(cancellationToken);
            return true;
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

        public async Task<bool> TryChangePasswordAsync(UserSession session, string passwordHash, byte[] refreshTokenHash,
            DateTime refreshedAtUtc, DateTime expiresAtUtc, CancellationToken cancellationToken)
        {
            await using var transaction = await _context.Database.BeginTransactionAsync(cancellationToken);
            var updatedUsers = await CurrentUsers(session.UserId, session.AuthVersion)
                .ExecuteUpdateAsync(setters => setters
                    .SetProperty(user => user.PasswordHash, passwordHash)
                    .SetProperty(user => user.AuthVersion, user => user.AuthVersion + 1), cancellationToken);
            if (updatedUsers != 1)
                return false;

            var updatedSessions = await UnexpiredSessions()
                .Where(current => current.Id == session.Id && current.UserId == session.UserId &&
                    current.AuthVersion == session.AuthVersion && current.RefreshTokenHash == session.RefreshTokenHash)
                .ExecuteUpdateAsync(setters => setters
                    .SetProperty(current => current.AuthVersion, current => current.AuthVersion + 1)
                    .SetProperty(current => current.RefreshTokenHash, refreshTokenHash)
                    .SetProperty(current => current.LastRefreshedAt, refreshedAtUtc)
                    .SetProperty(current => current.ExpiresAt, expiresAtUtc), cancellationToken);
            if (updatedSessions != 1)
                return false;

            await transaction.CommitAsync(cancellationToken);
            return true;
        }

    }
}
