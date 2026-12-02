using RecipeBox.DTOs;
using RecipeBox.DTOs.User;
using RecipeBox.Models;

namespace RecipeBox.Repository.Interfaces
{
    public interface IUserRepository
    {
        Task<PagedResult<User>> GetAllAsync(CancellationToken cancellationToken, int page, int pageSize, string? name);
        Task<User?> GetByIdAsync(int id, CancellationToken cancellationToken);
        Task<User?> GetByEmailAsync(string email, CancellationToken cancellationToken);
        Task<bool> IsSessionCurrentAsync(int userId, int authVersion, Guid sessionId, CancellationToken cancellationToken);
        Task<UserSession?> GetCurrentSessionAsync(int userId, int authVersion, Guid sessionId, CancellationToken cancellationToken);
        Task<List<UserSessionResponse>> ListActiveSessionsAsync(int userId, int authVersion, Guid currentSessionId,
            CancellationToken cancellationToken);
        Task<bool> RevokeSessionAsync(int userId, Guid sessionId, CancellationToken cancellationToken);
        Task RevokeOtherSessionsAsync(int userId, int authVersion, Guid currentSessionId, CancellationToken cancellationToken);
        Task<bool> TryCreateLoginSessionAsync(UserSession session, string? upgradedPasswordHash,
            CancellationToken cancellationToken);
        Task<UserSession?> GetActiveSessionByRefreshTokenHashAsync(byte[] tokenHash, CancellationToken cancellationToken);
        Task<bool> TryRotateRefreshTokenAsync(UserSession session, byte[] newTokenHash, DateTime refreshedAtUtc,
            DateTime expiresAtUtc, CancellationToken cancellationToken);
        Task<User> CreateAsync(User user, CancellationToken cancellationToken);
        Task<bool> UpdateRoleAsync(int id, string role, CancellationToken cancellationToken);
        Task<bool> UpdateBlockStatusAsync(int id, bool isBlocked, CancellationToken cancellationToken);
        Task<bool> TryChangePasswordAsync(UserSession session, string passwordHash, byte[] refreshTokenHash,
            DateTime refreshedAtUtc, DateTime expiresAtUtc, CancellationToken cancellationToken);
        Task<bool> DeleteAsync(int id, CancellationToken cancellationToken);
        
    }
}
