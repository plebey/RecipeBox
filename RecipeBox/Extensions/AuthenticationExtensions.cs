using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.IdentityModel.Tokens;
using RecipeBox.Models;
using RecipeBox.Repository.Interfaces;
using System.Globalization;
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
            if (!TryReadPositiveIntClaim(context.Principal, ClaimTypes.NameIdentifier, out var userId) ||
                !TryReadPositiveIntClaim(context.Principal, nameof(User.AuthVersion), out var authVersion))
            {
                context.Fail("Invalid access token.");
                return;
            }

            var users = context.HttpContext.RequestServices.GetRequiredService<IUserRepository>();
            if (!await users.IsTokenCurrentAsync(userId, authVersion, context.HttpContext.RequestAborted))
            {
                context.Fail("Invalid access token.");
            }
        }

        private static bool TryReadPositiveIntClaim(ClaimsPrincipal? principal, string claimType, out int value)
        {
            return int.TryParse(principal?.FindFirst(claimType)?.Value,
                NumberStyles.None, CultureInfo.InvariantCulture, out value) && value > 0;
        }
    }
}
