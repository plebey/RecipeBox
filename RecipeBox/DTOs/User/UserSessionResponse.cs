namespace RecipeBox.DTOs.User
{
    public class UserSessionResponse
    {
        public Guid Id { get; init; }
        public DateTime CreatedAt { get; init; }
        public DateTime LastRefreshedAt { get; init; }
        public DateTime ExpiresAt { get; init; }
        public string? UserAgent { get; init; }
        public bool IsCurrent { get; init; }
    }
}
