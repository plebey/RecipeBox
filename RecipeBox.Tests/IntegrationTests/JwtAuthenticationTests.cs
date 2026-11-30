using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.Tokens;
using RecipeBox.Common;
using RecipeBox.Data;
using RecipeBox.DTOs.User;
using RecipeBox.Models;
using RecipeBox.Repository.Interfaces;
using RecipeBox.Services.Interfaces;
using System.Globalization;
using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text;

namespace RecipeBox.Tests.IntegrationTests
{
    public class JwtAuthenticationTests
    {
        [Fact]
        public async Task ChangePassword_ReturnsUsableJwtAndRevokesTokensOnAllDevices()
        {
            await using var factory = new CustomWebAppFactory();
            using var client = factory.CreateClient();
            var (id, credentials) = await RegisterAsync(client);
            await using var scope = factory.Services.CreateAsyncScope();
            var users = scope.ServiceProvider.GetRequiredService<IUserService>();
            var db = scope.ServiceProvider.GetRequiredService<DBContextRecipeBox>();
            Assert.True((await users.ChangeRoleAsync(id, UserRoles.Admin, CancellationToken.None)).IsSuccess);
            var originalUser = await db.Users.AsNoTracking().SingleAsync(user => user.Id == id);
            var login = await LoginAsync(client, credentials);
            var configuration = scope.ServiceProvider.GetRequiredService<IConfiguration>();
            var otherDeviceToken = SignToken(configuration, id, originalUser.AuthVersion.ToString(CultureInfo.InvariantCulture));
            Assert.NotEqual(login.AccessToken, otherDeviceToken);
            Assert.Equal(HttpStatusCode.OK, await GetUserStatusAsync(client, id, login.AccessToken));
            Assert.Equal(HttpStatusCode.OK, await GetUserStatusAsync(client, id, otherDeviceToken));
            var newPassword = Guid.NewGuid().ToString("N");

            using var response = await SendPasswordChangeAsync(client, credentials.Password, newPassword, login.AccessToken);

            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var replacement = await response.Content.ReadFromJsonAsync<LoginUserResponse>();
            Assert.NotNull(replacement);
            Assert.Equal("Bearer", replacement.TokenType);
            Assert.Equal(credentials.Email, replacement.Email);
            Assert.Equal(UserRoles.Admin, replacement.Role);
            var updatedUser = await db.Users.AsNoTracking().SingleAsync(user => user.Id == id);
            Assert.NotEqual(originalUser.PasswordHash, updatedUser.PasswordHash);
            Assert.Equal(originalUser.AuthVersion + 1, updatedUser.AuthVersion);
            Assert.Equal(updatedUser.AuthVersion.ToString(CultureInfo.InvariantCulture),
                ReadClaim(replacement.AccessToken, nameof(User.AuthVersion)));
            Assert.Equal(HttpStatusCode.OK, await GetUserStatusAsync(client, id, replacement.AccessToken));
            Assert.Equal(HttpStatusCode.Unauthorized, await GetUserStatusAsync(client, id, login.AccessToken));
            Assert.Equal(HttpStatusCode.Unauthorized, await GetUserStatusAsync(client, id, otherDeviceToken));

            using var oldPasswordLogin = await client.PostAsJsonAsync("/api/users/login", credentials);
            Assert.Equal(HttpStatusCode.Unauthorized, oldPasswordLogin.StatusCode);
            credentials.Password = newPassword;
            var newPasswordLogin = await LoginAsync(client, credentials);
            Assert.Equal(HttpStatusCode.OK, await GetUserStatusAsync(client, id, newPasswordLogin.AccessToken));
        }

        [Theory]
        [InlineData(true, null, HttpStatusCode.Unauthorized)]
        [InlineData(false, null, HttpStatusCode.BadRequest)]
        [InlineData(false, "short", HttpStatusCode.BadRequest)]
        public async Task ChangePassword_WithInvalidInput_PreservesHashAndVersion(
            bool wrongCurrentPassword, string? newPassword, HttpStatusCode status)
        {
            await using var factory = new CustomWebAppFactory();
            using var client = factory.CreateClient();
            var (id, credentials) = await RegisterAsync(client);
            var login = await LoginAsync(client, credentials);
            await using var scope = factory.Services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<DBContextRecipeBox>();
            var originalUser = await db.Users.AsNoTracking().SingleAsync(user => user.Id == id);
            var currentPassword = wrongCurrentPassword ? credentials.Password + "x" : credentials.Password;

            using var response = await SendPasswordChangeAsync(client, currentPassword,
                newPassword ?? credentials.Password, login.AccessToken);

            Assert.Equal(status, response.StatusCode);
            var savedUser = await db.Users.AsNoTracking().SingleAsync(user => user.Id == id);
            Assert.Equal(originalUser.PasswordHash, savedUser.PasswordHash);
            Assert.Equal(originalUser.AuthVersion, savedUser.AuthVersion);
        }

        [Fact]
        public async Task ChangePassword_WithoutJwt_ReturnsUnauthorized()
        {
            await using var factory = new CustomWebAppFactory();
            using var client = factory.CreateClient();

            using var response = await SendPasswordChangeAsync(client, Guid.NewGuid().ToString("N"),
                Guid.NewGuid().ToString("N"), token: null);

            Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        }

        [Fact]
        public async Task ChangePassword_WhenDatabaseRejectsUpdate_PreservesHashAndVersion()
        {
            await using var factory = new CustomWebAppFactory();
            using var client = factory.CreateClient();
            var (id, credentials) = await RegisterAsync(client);
            var login = await LoginAsync(client, credentials);
            await using var scope = factory.Services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<DBContextRecipeBox>();
            var originalUser = await db.Users.AsNoTracking().SingleAsync(user => user.Id == id);
            await db.Database.ExecuteSqlRawAsync("""
                CREATE TRIGGER RejectPasswordUpdate
                BEFORE UPDATE OF PasswordHash ON Users
                BEGIN
                    SELECT RAISE(ABORT, 'Simulated password update failure');
                END;
                """);

            using var response = await SendPasswordChangeAsync(client, credentials.Password,
                Guid.NewGuid().ToString("N"), login.AccessToken);

            Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
            Assert.DoesNotContain("accessToken", await response.Content.ReadAsStringAsync());
            var savedUser = await db.Users.AsNoTracking().SingleAsync(user => user.Id == id);
            Assert.Equal(originalUser.PasswordHash, savedUser.PasswordHash);
            Assert.Equal(originalUser.AuthVersion, savedUser.AuthVersion);
            Assert.Equal(HttpStatusCode.Forbidden, await GetUserStatusAsync(client, id, login.AccessToken));
        }

        [Fact]
        public async Task PasswordChange_PreventsStalePasswordChangeAndLoginRehashFromOverwritingHash()
        {
            await using var factory = new CustomWebAppFactory();
            using var client = factory.CreateClient();
            var (id, credentials) = await RegisterAsync(client);
            var login = await LoginAsync(client, credentials);
            await using var scope = factory.Services.CreateAsyncScope();
            var users = scope.ServiceProvider.GetRequiredService<IUserRepository>();
            var originalUser = await users.GetByIdAsync(id, CancellationToken.None);
            Assert.NotNull(originalUser);
            using var response = await SendPasswordChangeAsync(client, credentials.Password,
                Guid.NewGuid().ToString("N"), login.AccessToken);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var changedUser = await users.GetByIdAsync(id, CancellationToken.None);
            Assert.NotNull(changedUser);

            Assert.False(await users.TryUpdatePasswordHashAsync(id, originalUser.AuthVersion, originalUser.PasswordHash,
                incrementAuthVersion: true, CancellationToken.None));
            Assert.False(await users.TryUpdatePasswordHashAsync(id, originalUser.AuthVersion, originalUser.PasswordHash,
                incrementAuthVersion: false, CancellationToken.None));

            var finalUser = await users.GetByIdAsync(id, CancellationToken.None);
            Assert.NotNull(finalUser);
            Assert.Equal(changedUser.PasswordHash, finalUser.PasswordHash);
            Assert.Equal(originalUser.AuthVersion + 1, finalUser.AuthVersion);
        }

        [Fact]
        public async Task RoleChange_RevokesOldJwtAndLoginUsesNewRoleAndVersion()
        {
            await using var factory = new CustomWebAppFactory();
            using var client = factory.CreateClient();
            var (id, credentials) = await RegisterAsync(client);
            var originalLogin = await LoginAsync(client, credentials);
            Assert.Equal("1", ReadClaim(originalLogin.AccessToken, nameof(User.AuthVersion)));
            Assert.Equal(HttpStatusCode.Forbidden, await GetUserStatusAsync(client, id, originalLogin.AccessToken));

            await using var scope = factory.Services.CreateAsyncScope();
            var users = scope.ServiceProvider.GetRequiredService<IUserService>();
            Assert.True((await users.ChangeRoleAsync(id, UserRoles.Admin, CancellationToken.None)).IsSuccess);
            Assert.True((await users.ChangeRoleAsync(id, UserRoles.Admin, CancellationToken.None)).IsSuccess);

            Assert.Equal(HttpStatusCode.Unauthorized, await GetUserStatusAsync(client, id, originalLogin.AccessToken));
            var newLogin = await LoginAsync(client, credentials);
            Assert.Equal(UserRoles.Admin, newLogin.Role);
            Assert.Equal(UserRoles.Admin, ReadClaim(newLogin.AccessToken, ClaimTypes.Role));
            Assert.Equal("2", ReadClaim(newLogin.AccessToken, nameof(User.AuthVersion)));
            Assert.Equal(HttpStatusCode.OK, await GetUserStatusAsync(client, id, newLogin.AccessToken));
        }

        [Fact]
        public async Task BlockedUser_IsRejectedEvenWithCurrentVersionAndUnblockingDoesNotRestoreOldJwt()
        {
            await using var factory = new CustomWebAppFactory();
            using var client = factory.CreateClient();
            var (id, credentials) = await RegisterAsync(client);
            await using var scope = factory.Services.CreateAsyncScope();
            var users = scope.ServiceProvider.GetRequiredService<IUserService>();
            var db = scope.ServiceProvider.GetRequiredService<DBContextRecipeBox>();
            var tokens = scope.ServiceProvider.GetRequiredService<IJwtTokenService>();
            Assert.True((await users.ChangeRoleAsync(id, UserRoles.Admin, CancellationToken.None)).IsSuccess);
            var originalLogin = await LoginAsync(client, credentials);
            Assert.Equal(HttpStatusCode.OK, await GetUserStatusAsync(client, id, originalLogin.AccessToken));

            Assert.True((await users.ChangeBlockStatusAsync(id, true, CancellationToken.None)).IsSuccess);
            Assert.True((await users.ChangeBlockStatusAsync(id, true, CancellationToken.None)).IsSuccess);
            var blockedUser = await db.Users.AsNoTracking().SingleAsync(user => user.Id == id);
            Assert.True(blockedUser.IsBlocked);
            Assert.Equal(3, blockedUser.AuthVersion);
            var (matchingVersionToken, _) = tokens.GenerateToken(blockedUser);
            Assert.Equal(HttpStatusCode.Unauthorized, await GetUserStatusAsync(client, id, matchingVersionToken));
            Assert.Equal(HttpStatusCode.Unauthorized, await GetUserStatusAsync(client, id, originalLogin.AccessToken));

            Assert.True((await users.ChangeBlockStatusAsync(id, false, CancellationToken.None)).IsSuccess);
            Assert.Equal(HttpStatusCode.Unauthorized, await GetUserStatusAsync(client, id, originalLogin.AccessToken));
            var newLogin = await LoginAsync(client, credentials);
            Assert.Equal("3", ReadClaim(newLogin.AccessToken, nameof(User.AuthVersion)));
            Assert.Equal(HttpStatusCode.OK, await GetUserStatusAsync(client, id, newLogin.AccessToken));
        }

        [Fact]
        public async Task DeletedUser_JwtIsRejected()
        {
            await using var factory = new CustomWebAppFactory();
            using var client = factory.CreateClient();
            var (id, credentials) = await RegisterAsync(client);
            await using var scope = factory.Services.CreateAsyncScope();
            var users = scope.ServiceProvider.GetRequiredService<IUserService>();
            Assert.True((await users.ChangeRoleAsync(id, UserRoles.Admin, CancellationToken.None)).IsSuccess);
            var login = await LoginAsync(client, credentials);
            Assert.Equal(HttpStatusCode.OK, await GetUserStatusAsync(client, id, login.AccessToken));

            Assert.True((await users.DeleteAsync(id, CancellationToken.None)).IsSuccess);

            Assert.Equal(HttpStatusCode.Unauthorized, await GetUserStatusAsync(client, id, login.AccessToken));
        }

        [Theory]
        [InlineData(true, null)]
        [InlineData(true, "invalid")]
        [InlineData(true, "0")]
        [InlineData(true, "-1")]
        [InlineData(true, "2147483648")]
        [InlineData(false, "2")]
        public async Task SignedJwt_WithMissingOrInvalidClaims_IsRejected(bool includeUserId, string? authVersion)
        {
            await using var factory = new CustomWebAppFactory();
            using var client = factory.CreateClient();
            var (id, _) = await RegisterAsync(client);
            await using var scope = factory.Services.CreateAsyncScope();
            var users = scope.ServiceProvider.GetRequiredService<IUserService>();
            Assert.True((await users.ChangeRoleAsync(id, UserRoles.Admin, CancellationToken.None)).IsSuccess);
            var configuration = scope.ServiceProvider.GetRequiredService<IConfiguration>();
            var token = SignToken(configuration, includeUserId ? id : null, authVersion);

            Assert.Equal(HttpStatusCode.Unauthorized, await GetUserStatusAsync(client, id, token));
        }

        [Theory]
        [InlineData("/api/ingredients")]
        [InlineData("/api/recipes")]
        public async Task PublicEndpoint_AllowsAnonymousRequests(string path)
        {
            await using var factory = new CustomWebAppFactory();
            using var client = factory.CreateClient();

            using var response = await client.GetAsync(path);

            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        }

        [Fact]
        public async Task RoleAndBlockUpdates_FromScopesWithStaleUsers_PreserveBothVersionIncrements()
        {
            await using var factory = new CustomWebAppFactory();
            using var client = factory.CreateClient();
            var (id, _) = await RegisterAsync(client);
            await using var roleScope = factory.Services.CreateAsyncScope();
            await using var blockScope = factory.Services.CreateAsyncScope();
            var roleDb = roleScope.ServiceProvider.GetRequiredService<DBContextRecipeBox>();
            var blockDb = blockScope.ServiceProvider.GetRequiredService<DBContextRecipeBox>();
            Assert.Equal(1, (await roleDb.Users.SingleAsync(user => user.Id == id)).AuthVersion);
            Assert.Equal(1, (await blockDb.Users.SingleAsync(user => user.Id == id)).AuthVersion);

            var roleService = roleScope.ServiceProvider.GetRequiredService<IUserService>();
            var blockService = blockScope.ServiceProvider.GetRequiredService<IUserService>();
            Assert.True((await roleService.ChangeRoleAsync(id, UserRoles.Admin, CancellationToken.None)).IsSuccess);
            Assert.True((await blockService.ChangeBlockStatusAsync(id, true, CancellationToken.None)).IsSuccess);

            var updatedUser = await blockDb.Users.AsNoTracking().SingleAsync(user => user.Id == id);
            Assert.Equal(UserRoles.Admin, updatedUser.Role);
            Assert.True(updatedUser.IsBlocked);
            Assert.Equal(3, updatedUser.AuthVersion);
        }

        private static async Task<(int Id, LoginUserRequest Credentials)> RegisterAsync(HttpClient client)
        {
            var credentials = new LoginUserRequest
            {
                Email = $"tester-{Guid.NewGuid():N}@example.test",
                Password = Guid.NewGuid().ToString("N")
            };
            var request = new CreateUserRequest { Email = credentials.Email, Password = credentials.Password };
            using var response = await client.PostAsJsonAsync("/api/users/register", request);
            Assert.Equal(HttpStatusCode.Created, response.StatusCode);
            var user = await response.Content.ReadFromJsonAsync<UserResponse>();
            Assert.NotNull(user);
            return (user.Id, credentials);
        }

        private static async Task<LoginUserResponse> LoginAsync(HttpClient client, LoginUserRequest credentials)
        {
            using var response = await client.PostAsJsonAsync("/api/users/login", credentials);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var login = await response.Content.ReadFromJsonAsync<LoginUserResponse>();
            Assert.NotNull(login);
            return login;
        }

        private static async Task<HttpStatusCode> GetUserStatusAsync(HttpClient client, int id, string token)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, $"/api/users/{id}");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            using var response = await client.SendAsync(request);
            return response.StatusCode;
        }

        private static async Task<HttpResponseMessage> SendPasswordChangeAsync(HttpClient client, string currentPassword,
            string newPassword, string? token)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, "/api/users/change-password")
            {
                Content = JsonContent.Create(new ChangePasswordRequest
                {
                    CurrentPassword = currentPassword,
                    NewPassword = newPassword
                })
            };
            if (token is not null)
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);

            return await client.SendAsync(request);
        }

        private static string ReadClaim(string token, string type)
        {
            return new JwtSecurityTokenHandler().ReadJwtToken(token).Claims.Single(claim => claim.Type == type).Value;
        }

        private static string SignToken(IConfiguration configuration, int? userId, string? authVersion)
        {
            var claims = new List<Claim> { new(ClaimTypes.Role, UserRoles.Admin) };
            if (userId is int id)
                claims.Add(new Claim(ClaimTypes.NameIdentifier, id.ToString(CultureInfo.InvariantCulture)));
            if (authVersion is not null)
                claims.Add(new Claim(nameof(User.AuthVersion), authVersion));

            var key = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(configuration["Jwt:Key"]!));
            var token = new JwtSecurityToken(configuration["Jwt:Issuer"], configuration["Jwt:Audience"], claims,
                expires: DateTime.UtcNow.AddMinutes(5), signingCredentials: new SigningCredentials(key, SecurityAlgorithms.HmacSha256));
            return new JwtSecurityTokenHandler().WriteToken(token);
        }
    }
}
