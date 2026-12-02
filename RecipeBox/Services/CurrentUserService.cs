using RecipeBox.Common;
using RecipeBox.Models;
using RecipeBox.Services.Interfaces;
using System.Security.Claims;

namespace RecipeBox.Services
{
    public class CurrentUserService: ICurrentUserService
    {
        private readonly IHttpContextAccessor _httpContextAccessor;

        public CurrentUserService(IHttpContextAccessor httpContextAccessor)
        {
            _httpContextAccessor = httpContextAccessor;
        }

        public int? UserId => AccessTokenClaims.ReadPositiveInt(_httpContextAccessor.HttpContext?.User, ClaimTypes.NameIdentifier);
        public int? AuthVersion => AccessTokenClaims.ReadPositiveInt(_httpContextAccessor.HttpContext?.User, nameof(User.AuthVersion));
        public Guid? SessionId => AccessTokenClaims.ReadSessionId(_httpContextAccessor.HttpContext?.User);

        public string? Role
        {
            get
            {
                return _httpContextAccessor
                        .HttpContext?
                        .User
                        .FindFirst(ClaimTypes.Role)?
                        .Value;
            }
        }
        public bool IsAuthenticated
        {
            get
            {
                return _httpContextAccessor
                    .HttpContext?
                    .User
                    .Identity?
                    .IsAuthenticated == true;
            }
        }


    }
}
