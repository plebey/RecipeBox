using RecipeBox.DTOs;
using RecipeBox.Models;

namespace RecipeBox.Repository.Interfaces
{
    public interface IUserRepository
    {
        Task<PagedResult<User>> GetAllAsync(CancellationToken cancellationToken, int page, int pageSize, string? name);
        Task<User?> GetByIdAsync(int id, CancellationToken cancellationToken);
        Task<User?> GetByEmailAsync(string email, CancellationToken cancellationToken);
        Task<bool> IsTokenCurrentAsync(int id, int authVersion, CancellationToken cancellationToken);
        Task<bool> TryCreateLoginSessionAsync(UserSession session, string? upgradedPasswordHash,
            CancellationToken cancellationToken);
        Task<UserSession?> GetActiveSessionByRefreshTokenHashAsync(byte[] tokenHash, CancellationToken cancellationToken);
        Task<bool> TryRotateRefreshTokenAsync(UserSession session, byte[] newTokenHash, DateTime refreshedAtUtc,
            DateTime expiresAtUtc, CancellationToken cancellationToken);
        Task<User> CreateAsync(User user, CancellationToken cancellationToken);
        Task<bool> UpdateRoleAsync(int id, string role, CancellationToken cancellationToken);
        Task<bool> UpdateBlockStatusAsync(int id, bool isBlocked, CancellationToken cancellationToken);
        Task<bool> TryUpdatePasswordHashAsync(int id, int expectedAuthVersion, string passwordHash,
            bool incrementAuthVersion, CancellationToken cancellationToken);
        Task<bool> DeleteAsync(int id, CancellationToken cancellationToken);
        
    }
}
