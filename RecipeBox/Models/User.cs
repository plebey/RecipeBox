using RecipeBox.Common;

namespace RecipeBox.Models
{
    public class User
    {
        public int Id { get; set; }
        public string Email { get; set; }
        public string PasswordHash { get; set; } = null!;
        public string Role { get; set; }
        public bool IsBlocked { get; set; }
        public int AuthVersion { get; private set; } = 1;
        public DateTime CreatedAtUtc { get; init; }
        public List<Recipe> Recipes { get; init; } = new List<Recipe>();
        public List<UserSession> UserSessions { get; init; } = new List<UserSession>();

        private User() { }
        public User(string email, string role)
        {
            Email = email;
            Role = role;
            IsBlocked = false;
            CreatedAtUtc = DateTime.UtcNow;
        }

        internal void ApplyPasswordChange(string passwordHash)
        {
            PasswordHash = passwordHash;
            AuthVersion++;
        }
    }
}
