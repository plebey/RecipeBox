using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.IdentityModel.Tokens;
using RecipeBox.Common;
using RecipeBox.Models;
using RecipeBox.Repository.Interfaces;
using System.Security.Claims;
using System.Text;

namespace RecipeBox.Extensions
{
    public static class AuthenticationExtensions
    {
        public static IServiceCollection AddJwtAuthentication
            (this IServiceCollection services,
            IConfiguration configuration
            )
        {
            var jwtKey = configuration["Jwt:Key"]
                ?? throw new InvalidOperationException("JWT key is not configured.");

            var jwtIssuer = configuration["Jwt:Issuer"]
                ?? throw new InvalidOperationException("JWT issuer is not configured.");

            var jwtAudience = configuration["Jwt:Audience"]
                ?? throw new InvalidOperationException("JWT audience is not configured.");

            services
            .AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
            .AddJwtBearer(options =>
            {
                options.TokenValidationParameters = new TokenValidationParameters
                {
                    ValidateIssuer = true,
                    ValidIssuer = jwtIssuer,

                    ValidateAudience = true,
                    ValidAudience = jwtAudience,

                    ValidateLifetime = true,

                    ValidateIssuerSigningKey = true,
                    IssuerSigningKey = new SymmetricSecurityKey(
                        Encoding.UTF8.GetBytes(jwtKey))
                };
                options.Events = new JwtBearerEvents
                {
                    OnTokenValidated = ValidateUserTokenAsync
                };
            });
            return services;
        }

        private static async Task ValidateUserTokenAsync(TokenValidatedContext context)
        {
            if (AccessTokenClaims.ReadPositiveInt(context.Principal, ClaimTypes.NameIdentifier) is not int userId ||
                AccessTokenClaims.ReadPositiveInt(context.Principal, nameof(User.AuthVersion)) is not int authVersion ||
                AccessTokenClaims.ReadSessionId(context.Principal) is not Guid sessionId)
            {
                context.Fail("Invalid access token.");
                return;
            }

            var users = context.HttpContext.RequestServices.GetRequiredService<IUserRepository>();
            if (!await users.IsSessionCurrentAsync(userId, authVersion, sessionId, context.HttpContext.RequestAborted))
            {
                context.Fail("Invalid access token.");
            }
        }

    }
}
