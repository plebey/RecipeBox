namespace RecipeBox.Models
{
    public class UserSession
    {
        public Guid Id { get; set; }
        public int UserId { get; init; }
        public User User { get; set; } = null!;
        public required byte[] RefreshTokenHash { get; set; }
        public int AuthVersion { get; init; }

        // All session timestamps are stored in UTC.
        public DateTime CreatedAt { get; init; }
        public DateTime LastRefreshedAt { get; set; }
        public DateTime ExpiresAt { get; set; }
        public DateTime? RevokedAt { get; set; }

        public string? UserAgent { get; set; }
    }
}
