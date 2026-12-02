using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using RecipeBox.Common;
using RecipeBox.Data;
using RecipeBox.DTOs.User;
using RecipeBox.Models;
using RecipeBox.Repository.Interfaces;
using System.Globalization;
using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using static RecipeBox.Tests.IntegrationTests.CustomWebAppFactory;

namespace RecipeBox.Tests.IntegrationTests
{
    public class RefreshTokenTests
    {
        [Fact]
        public async Task Refresh_RotatesTokensAndExtendsTheExistingSession()
        {
            await using var defaultFactory = new CustomWebAppFactory();
            await using var factory = defaultFactory.WithWebHostBuilder(builder =>
                builder.ConfigureAppConfiguration((_, configuration) => configuration.AddInMemoryCollection(
                    new Dictionary<string, string?> { ["Sessions:RefreshTokenIdleDays"] = "7" })));
            using var client = factory.CreateClient();
            var (id, credentials) = await RegisterAsync(client);
            await using var scope = factory.Services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<DBContextRecipeBox>();
            var users = scope.ServiceProvider.GetRequiredService<IUserRepository>();
            Assert.True(await users.UpdateRoleAsync(id, UserRoles.Admin, CancellationToken.None));
            var login = await LoginAsync(client, credentials);
            Assert.NotNull(login.RefreshToken);
            var oldSession = await db.UserSessions.AsNoTracking().SingleAsync();
            var previousExpiry = DateTime.UtcNow.AddMinutes(5);
            await db.UserSessions.ExecuteUpdateAsync(setters => setters.SetProperty(session => session.ExpiresAt, previousExpiry));
            var beforeRefresh = DateTime.UtcNow;

            using var response = await SendRefreshAsync(client, login.RefreshToken);

            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var refreshed = await response.Content.ReadFromJsonAsync<LoginUserResponse>();
            Assert.NotNull(refreshed);
            Assert.NotNull(refreshed.RefreshToken);
            Assert.NotEqual(login.RefreshToken, refreshed.RefreshToken);
            Assert.NotEqual(login.AccessToken, refreshed.AccessToken);
            Assert.Equal("Bearer", refreshed.TokenType);
            Assert.Equal(login.Email, refreshed.Email);
            Assert.Equal(UserRoles.Admin, refreshed.Role);
            Assert.Equal(DateTimeKind.Utc, refreshed.ExpiresAtUtc.Kind);
            Assert.True(refreshed.ExpiresAtUtc > beforeRefresh);
            Assert.Equal(DateTimeKind.Utc, Assert.IsType<DateTime>(refreshed.RefreshTokenExpiresAtUtc).Kind);

            var session = await db.UserSessions.AsNoTracking().SingleAsync();
            Assert.Equal(oldSession.Id, session.Id);
            Assert.Equal(oldSession.CreatedAt, session.CreatedAt);
            Assert.Equal(id, session.UserId);
            Assert.Equal(oldSession.AuthVersion, session.AuthVersion);
            Assert.Equal(Hash(refreshed.RefreshToken), session.RefreshTokenHash);
            Assert.InRange(session.LastRefreshedAt, beforeRefresh, DateTime.UtcNow);
            Assert.True(session.ExpiresAt > previousExpiry);
            Assert.Equal(session.LastRefreshedAt.AddDays(7), session.ExpiresAt);
            Assert.Equal(session.ExpiresAt, refreshed.RefreshTokenExpiresAtUtc);

            var handler = new JwtSecurityTokenHandler();
            var jwt = handler.ReadJwtToken(refreshed.AccessToken);
            Assert.NotEmpty(jwt.Id);
            Assert.NotEqual(handler.ReadJwtToken(login.AccessToken).Id, jwt.Id);
            Assert.Equal(session.Id, ReadSessionId(jwt));
            Assert.Equal(id.ToString(CultureInfo.InvariantCulture),
                jwt.Claims.Single(claim => claim.Type == ClaimTypes.NameIdentifier).Value);
            Assert.Equal(UserRoles.Admin, jwt.Claims.Single(claim => claim.Type == ClaimTypes.Role).Value);
            Assert.Equal(session.AuthVersion.ToString(CultureInfo.InvariantCulture),
                jwt.Claims.Single(claim => claim.Type == nameof(User.AuthVersion)).Value);
            using var protectedRequest = new HttpRequestMessage(HttpMethod.Get, $"/api/users/{id}");
            protectedRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", refreshed.AccessToken);
            using var protectedResponse = await client.SendAsync(protectedRequest);
            Assert.Equal(HttpStatusCode.OK, protectedResponse.StatusCode);

            using var oldTokenResponse = await SendRefreshAsync(client, login.RefreshToken);
            await AssertUnauthorizedAsync(oldTokenResponse);
            using var nextRefresh = await SendRefreshAsync(client, refreshed.RefreshToken);
            Assert.Equal(HttpStatusCode.OK, nextRefresh.StatusCode);
        }

        [Theory]
        [InlineData("expired")]
        [InlineData("revoked")]
        [InlineData("blocked")]
        [InlineData("version changed")]
        [InlineData("hash changed")]
        public async Task Refresh_WithInvalidCredential_RejectsBothLookupAndRotation(string state)
        {
            await using var factory = new CustomWebAppFactory();
            using var client = factory.CreateClient();
            var (id, credentials) = await RegisterAsync(client);
            var login = await LoginAsync(client, credentials);
            Assert.NotNull(login.RefreshToken);
            var tokenHash = Hash(login.RefreshToken);
            await using var scope = factory.Services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<DBContextRecipeBox>();
            var users = scope.ServiceProvider.GetRequiredService<IUserRepository>();
            var session = await users.GetActiveSessionByRefreshTokenHashAsync(tokenHash, CancellationToken.None);
            Assert.NotNull(session);
            Assert.Empty(db.ChangeTracker.Entries());
            var now = DateTime.UtcNow;
            var expectedHash = tokenHash;

            switch (state)
            {
                case "expired":
                    await db.UserSessions.ExecuteUpdateAsync(setters => setters
                        .SetProperty(current => current.CreatedAt, now.AddDays(-2))
                        .SetProperty(current => current.LastRefreshedAt, now.AddDays(-2))
                        .SetProperty(current => current.ExpiresAt, now.AddDays(-1)));
                    break;
                case "revoked":
                    await db.UserSessions.ExecuteUpdateAsync(setters => setters.SetProperty(current => current.RevokedAt, now));
                    break;
                case "blocked":
                    await db.Users.ExecuteUpdateAsync(setters => setters.SetProperty(user => user.IsBlocked, true));
                    break;
                case "version changed":
                    Assert.True(await users.UpdateRoleAsync(id, UserRoles.Admin, CancellationToken.None));
                    break;
                case "hash changed":
                    expectedHash = RandomNumberGenerator.GetBytes(32);
                    await db.UserSessions.ExecuteUpdateAsync(setters =>
                        setters.SetProperty(current => current.RefreshTokenHash, expectedHash));
                    break;
            }

            Assert.False(await users.TryRotateRefreshTokenAsync(session, RandomNumberGenerator.GetBytes(32), now,
                now.AddDays(30), CancellationToken.None));
            using var response = await SendRefreshAsync(client, login.RefreshToken);
            await AssertUnauthorizedAsync(response);
            Assert.Equal(expectedHash, (await db.UserSessions.AsNoTracking().SingleAsync()).RefreshTokenHash);
        }

        [Theory]
        [InlineData(null)]
        [InlineData("null")]
        [InlineData("{}")]
        [InlineData("{\"refreshToken\":null}")]
        [InlineData("{\"refreshToken\":\"\"}")]
        [InlineData("{\"refreshToken\":\"not-a-token\"}")]
        [InlineData("{\"refreshToken\":\"AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA\"}")]
        public async Task Refresh_WithMissingInvalidOrUnknownToken_ReturnsUnauthorized(string? body)
        {
            await using var factory = new CustomWebAppFactory();
            using var client = factory.CreateClient();
            using var content = body is null ? null : new StringContent(body, Encoding.UTF8, "application/json");

            using var response = await client.PostAsync("/api/users/refresh", content);

            await AssertUnauthorizedAsync(response);
        }

        [Fact]
        public async Task Refresh_OnlyRotatesTheSessionForTheProvidedToken()
        {
            await using var factory = new CustomWebAppFactory();
            using var client = factory.CreateClient();
            var (_, credentials) = await RegisterAsync(client);
            var firstLogin = await LoginAsync(client, credentials);
            var secondLogin = await LoginAsync(client, credentials);
            var otherSessionId = ReadSessionId(new JwtSecurityTokenHandler().ReadJwtToken(secondLogin.AccessToken));
            await using var scope = factory.Services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<DBContextRecipeBox>();
            var otherSession = await db.UserSessions.AsNoTracking().SingleAsync(session => session.Id == otherSessionId);

            using var response = await SendRefreshAsync(client, firstLogin.RefreshToken);

            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var current = await db.UserSessions.AsNoTracking().SingleAsync(session => session.Id == otherSessionId);
            Assert.Equal(otherSession.RefreshTokenHash, current.RefreshTokenHash);
            Assert.Equal(otherSession.LastRefreshedAt, current.LastRefreshedAt);
            Assert.Equal(otherSession.ExpiresAt, current.ExpiresAt);
            Assert.Equal(2, await db.UserSessions.CountAsync());
            using var otherRefresh = await SendRefreshAsync(client, secondLogin.RefreshToken);
            Assert.Equal(HttpStatusCode.OK, otherRefresh.StatusCode);
        }

        [Fact]
        public async Task Refresh_WhenDatabaseRejectsUpdate_ReturnsNoTokensAndKeepsCurrentHash()
        {
            await using var factory = new CustomWebAppFactory();
            using var client = factory.CreateClient();
            var (_, credentials) = await RegisterAsync(client);
            var login = await LoginAsync(client, credentials);
            await using var scope = factory.Services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<DBContextRecipeBox>();
            var original = await db.UserSessions.AsNoTracking().SingleAsync();
            await db.Database.ExecuteSqlRawAsync("""
                CREATE TRIGGER RejectRefreshUpdate
                BEFORE UPDATE OF RefreshTokenHash ON UserSessions
                BEGIN
                    SELECT RAISE(ABORT, 'Simulated rotation failure');
                END;
                """);

            using var response = await SendRefreshAsync(client, login.RefreshToken);

            Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
            var body = await response.Content.ReadAsStringAsync();
            Assert.DoesNotContain("\"accessToken\"", body);
            Assert.DoesNotContain("\"refreshToken\"", body);
            var session = await db.UserSessions.AsNoTracking().SingleAsync();
            Assert.Equal(original.RefreshTokenHash, session.RefreshTokenHash);
            Assert.Equal(original.LastRefreshedAt, session.LastRefreshedAt);
            Assert.Equal(original.ExpiresAt, session.ExpiresAt);
        }

        private static byte[] Hash(string token) => SHA256.HashData(Encoding.UTF8.GetBytes(token));

        private static Guid ReadSessionId(JwtSecurityToken jwt) =>
            Guid.Parse(jwt.Claims.Single(claim => claim.Type == "SessionId").Value);

        private static Task<HttpResponseMessage> SendRefreshAsync(HttpClient client, string? token) =>
            client.PostAsJsonAsync("/api/users/refresh", new RefreshTokenRequest { RefreshToken = token });

        private static async Task AssertUnauthorizedAsync(HttpResponseMessage response)
        {
            Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
            Assert.Equal("Invalid refresh token.", await response.Content.ReadAsStringAsync());
        }
    }
}
