namespace RecipeBox.Services.Interfaces
{
    public interface ICurrentUserService
    {
        int? UserId { get; }
        int? AuthVersion { get; }
        Guid? SessionId { get; }
        string? Role { get; }
        bool IsAuthenticated { get; }

    }
}
