using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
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
using System.Security.Cryptography;
using System.Text;
using static RecipeBox.Tests.IntegrationTests.CustomWebAppFactory;

namespace RecipeBox.Tests.IntegrationTests
{
    public class JwtAuthenticationTests
    {
        [Fact]
        public async Task Login_ReturnsBothTokensAndPersistsMatchingSession()
        {
            await using var defaultFactory = new CustomWebAppFactory();
            await using var factory = defaultFactory.WithWebHostBuilder(builder =>
                builder.ConfigureAppConfiguration((_, configuration) => configuration.AddInMemoryCollection(
                    new Dictionary<string, string?> { ["Sessions:RefreshTokenIdleDays"] = "7" })));
            using var client = factory.CreateClient();
            var (id, credentials) = await RegisterAsync(client);
            await using var scope = factory.Services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<DBContextRecipeBox>();
            var users = scope.ServiceProvider.GetRequiredService<IUserService>();
            Assert.True((await users.ChangeRoleAsync(id, UserRoles.Admin, CancellationToken.None)).IsSuccess);
            var originalUser = await db.Users.SingleAsync(user => user.Id == id);
            var legacyHash = await SetLegacyPasswordHashAsync(db, originalUser, credentials.Password);
            var userAgent = "RecipeBox.Tests/" + new string('a', Constraints.UserAgentMaxLength);
            client.DefaultRequestHeaders.UserAgent.ParseAdd(userAgent);
            var beforeLogin = DateTime.UtcNow;

            var login = await LoginAsync(client, credentials);

            var afterLogin = DateTime.UtcNow;
            var session = await db.UserSessions.AsNoTracking().SingleAsync();
            var savedUser = await db.Users.AsNoTracking().SingleAsync(user => user.Id == id);
            Assert.NotNull(login.RefreshToken);
            Assert.Matches("^[A-Za-z0-9_-]+$", login.RefreshToken);
            Assert.Equal(32, Base64UrlEncoder.DecodeBytes(login.RefreshToken).Length);
            Assert.Equal(SHA256.HashData(Encoding.UTF8.GetBytes(login.RefreshToken)), session.RefreshTokenHash);
            Assert.Equal(id, session.UserId);
            Assert.Equal(originalUser.AuthVersion, session.AuthVersion);
            Assert.Equal(session.AuthVersion, savedUser.AuthVersion);
            Assert.NotEqual(legacyHash, savedUser.PasswordHash);
            Assert.Equal(userAgent[..Constraints.UserAgentMaxLength], session.UserAgent);
            Assert.InRange(session.CreatedAt, beforeLogin, afterLogin);
            Assert.Equal(session.CreatedAt, session.LastRefreshedAt);
            Assert.Null(session.RevokedAt);
            var refreshExpiresAt = Assert.IsType<DateTime>(login.RefreshTokenExpiresAtUtc);
            Assert.Equal(DateTimeKind.Utc, refreshExpiresAt.Kind);
            Assert.Equal(session.CreatedAt.AddDays(7), session.ExpiresAt);
            Assert.Equal(session.ExpiresAt, refreshExpiresAt);
            Assert.Equal(DateTimeKind.Utc, login.ExpiresAtUtc.Kind);
            Assert.InRange(login.ExpiresAtUtc, beforeLogin.AddMinutes(5), afterLogin.AddMinutes(5));
            Assert.Equal(id.ToString(CultureInfo.InvariantCulture), ReadClaim(login.AccessToken, ClaimTypes.NameIdentifier));
            Assert.Equal(session.AuthVersion.ToString(CultureInfo.InvariantCulture),
                ReadClaim(login.AccessToken, nameof(User.AuthVersion)));
            Assert.Equal(session.Id, Guid.Parse(ReadClaim(login.AccessToken, "SessionId")));
            Assert.Equal(HttpStatusCode.OK, await GetUserStatusAsync(client, id, login.AccessToken));
        }

        [Fact]
        public async Task Login_TwiceFromSameUserAgent_CreatesIndependentSessions()
        {
            await using var factory = new CustomWebAppFactory();
            using var client = factory.CreateClient();
            client.DefaultRequestHeaders.UserAgent.ParseAdd("RecipeBox.Tests/1.0");
            var (id, credentials) = await RegisterAsync(client);

            var firstLogin = await LoginAsync(client, credentials);
            var secondLogin = await LoginAsync(client, credentials);

            var firstId = Guid.Parse(ReadClaim(firstLogin.AccessToken, "SessionId"));
            var secondId = Guid.Parse(ReadClaim(secondLogin.AccessToken, "SessionId"));
            Assert.NotEqual(firstId, secondId);
            Assert.NotNull(firstLogin.RefreshToken);
            Assert.NotNull(secondLogin.RefreshToken);
            Assert.NotEqual(firstLogin.RefreshToken, secondLogin.RefreshToken);
            await using var scope = factory.Services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<DBContextRecipeBox>();
            var sessionIds = await db.UserSessions.Where(session => session.UserId == id)
                .Select(session => session.Id).ToListAsync();
            Assert.Equal(2, sessionIds.Count);
            Assert.Contains(firstId, sessionIds);
            Assert.Contains(secondId, sessionIds);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task Login_WithIncorrectPasswordOrBlockedUser_DoesNotIssueTokens(bool isBlocked)
        {
            await using var factory = new CustomWebAppFactory();
            using var client = factory.CreateClient();
            var (id, credentials) = await RegisterAsync(client);
            await using var scope = factory.Services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<DBContextRecipeBox>();
            if (isBlocked)
            {
                var users = scope.ServiceProvider.GetRequiredService<IUserService>();
                Assert.True((await users.ChangeBlockStatusAsync(id, true, CancellationToken.None)).IsSuccess);
            }
            else
            {
                credentials.Password += "x";
            }

            using var response = await client.PostAsJsonAsync("/api/users/login", credentials);

            Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
            var body = await response.Content.ReadAsStringAsync();
            Assert.DoesNotContain("\"accessToken\"", body);
            Assert.DoesNotContain("\"refreshToken\"", body);
            Assert.False(await db.UserSessions.AnyAsync());
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task Login_WhenDatabaseRejectsSession_DoesNotIssueTokensOrChangePasswordHash(bool needsRehash)
        {
            await using var factory = new CustomWebAppFactory();
            using var client = factory.CreateClient();
            var (id, credentials) = await RegisterAsync(client);
            await using var scope = factory.Services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<DBContextRecipeBox>();
            var user = await db.Users.SingleAsync(user => user.Id == id);
            var originalHash = needsRehash
                ? await SetLegacyPasswordHashAsync(db, user, credentials.Password)
                : user.PasswordHash;
            await db.Database.ExecuteSqlRawAsync("""
                CREATE TRIGGER RejectSessionInsert
                BEFORE INSERT ON UserSessions
                BEGIN
                    SELECT RAISE(ABORT, 'Simulated session insert failure');
                END;
                """);

            using var response = await client.PostAsJsonAsync("/api/users/login", credentials);

            Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
            var body = await response.Content.ReadAsStringAsync();
            Assert.DoesNotContain("\"accessToken\"", body);
            Assert.DoesNotContain("\"refreshToken\"", body);
            Assert.False(await db.UserSessions.AnyAsync());
            Assert.Equal(originalHash, (await db.Users.AsNoTracking().SingleAsync(user => user.Id == id)).PasswordHash);
        }

        [Fact]
        public async Task SessionSave_WhenAuthVersionChanges_RejectsStaleSession()
        {
            await using var factory = new CustomWebAppFactory();
            using var client = factory.CreateClient();
            var (id, _) = await RegisterAsync(client);
            await using var scope = factory.Services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<DBContextRecipeBox>();
            var users = scope.ServiceProvider.GetRequiredService<IUserRepository>();
            var originalUser = await db.Users.AsNoTracking().SingleAsync(user => user.Id == id);
            var now = DateTime.UtcNow;
            var session = new UserSession
            {
                UserId = id,
                AuthVersion = originalUser.AuthVersion,
                RefreshTokenHash = new byte[32],
                CreatedAt = now,
                LastRefreshedAt = now,
                ExpiresAt = now.AddDays(30)
            };
            Assert.True(await users.UpdateRoleAsync(id, UserRoles.Admin, CancellationToken.None));

            Assert.False(await users.TryCreateLoginSessionAsync(session, upgradedPasswordHash: null, CancellationToken.None));
            Assert.False(await db.UserSessions.AnyAsync());
        }

        [Fact]
        public async Task ChangePassword_RotatesCurrentSessionAndInvalidatesBothOldPairs()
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
            var otherLogin = await LoginAsync(client, credentials);
            var sessionId = Guid.Parse(ReadClaim(login.AccessToken, "SessionId"));
            var oldSession = await db.UserSessions.AsNoTracking().SingleAsync(session => session.Id == sessionId);
            Assert.Equal(HttpStatusCode.OK, await GetUserStatusAsync(client, id, login.AccessToken));
            Assert.Equal(HttpStatusCode.OK, await GetUserStatusAsync(client, id, otherLogin.AccessToken));
            var previousExpiry = DateTime.UtcNow.AddMinutes(5);
            await db.UserSessions.Where(session => session.Id == sessionId)
                .ExecuteUpdateAsync(setters => setters.SetProperty(session => session.ExpiresAt, previousExpiry));
            var newPassword = Guid.NewGuid().ToString("N");

            using var response = await SendPasswordChangeAsync(client, credentials.Password, newPassword, login.AccessToken);

            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var replacement = await response.Content.ReadFromJsonAsync<LoginUserResponse>();
            Assert.NotNull(replacement);
            Assert.NotNull(replacement.RefreshToken);
            Assert.NotEqual(login.RefreshToken, replacement.RefreshToken);
            Assert.True(replacement.ExpiresAtUtc > DateTime.UtcNow);
            Assert.Equal(2, await db.UserSessions.CountAsync(session => session.UserId == id));
            Assert.Equal("Bearer", replacement.TokenType);
            Assert.Equal(credentials.Email, replacement.Email);
            Assert.Equal(UserRoles.Admin, replacement.Role);
            var updatedUser = await db.Users.AsNoTracking().SingleAsync(user => user.Id == id);
            Assert.NotEqual(originalUser.PasswordHash, updatedUser.PasswordHash);
            Assert.Equal(originalUser.AuthVersion + 1, updatedUser.AuthVersion);
            Assert.Equal(updatedUser.AuthVersion.ToString(CultureInfo.InvariantCulture),
                ReadClaim(replacement.AccessToken, nameof(User.AuthVersion)));
            Assert.Equal(sessionId, Guid.Parse(ReadClaim(replacement.AccessToken, "SessionId")));
            var savedSession = await db.UserSessions.AsNoTracking().SingleAsync(session => session.Id == sessionId);
            Assert.Equal(updatedUser.AuthVersion, savedSession.AuthVersion);
            Assert.Equal(oldSession.CreatedAt, savedSession.CreatedAt);
            Assert.Equal(SHA256.HashData(Encoding.UTF8.GetBytes(replacement.RefreshToken)), savedSession.RefreshTokenHash);
            Assert.Equal(savedSession.LastRefreshedAt.AddDays(30), savedSession.ExpiresAt);
            Assert.True(savedSession.ExpiresAt > previousExpiry);
            Assert.Equal(savedSession.ExpiresAt, replacement.RefreshTokenExpiresAtUtc);
            Assert.Equal(HttpStatusCode.OK, await GetUserStatusAsync(client, id, replacement.AccessToken));
            Assert.Equal(HttpStatusCode.Unauthorized, await GetUserStatusAsync(client, id, login.AccessToken));
            Assert.Equal(HttpStatusCode.Unauthorized, await GetUserStatusAsync(client, id, otherLogin.AccessToken));
            Assert.Equal(HttpStatusCode.Unauthorized, await GetRefreshStatusAsync(client, login.RefreshToken));
            Assert.Equal(HttpStatusCode.Unauthorized, await GetRefreshStatusAsync(client, otherLogin.RefreshToken));
            Assert.Equal(HttpStatusCode.OK, await GetRefreshStatusAsync(client, replacement.RefreshToken));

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
            var originalSession = await db.UserSessions.AsNoTracking().SingleAsync();
            var currentPassword = wrongCurrentPassword ? credentials.Password + "x" : credentials.Password;

            using var response = await SendPasswordChangeAsync(client, currentPassword,
                newPassword ?? credentials.Password, login.AccessToken);

            Assert.Equal(status, response.StatusCode);
            var savedUser = await db.Users.AsNoTracking().SingleAsync(user => user.Id == id);
            Assert.Equal(originalUser.PasswordHash, savedUser.PasswordHash);
            Assert.Equal(originalUser.AuthVersion, savedUser.AuthVersion);
            var savedSession = await db.UserSessions.AsNoTracking().SingleAsync();
            Assert.Equal(originalSession.RefreshTokenHash, savedSession.RefreshTokenHash);
            Assert.Equal(originalSession.ExpiresAt, savedSession.ExpiresAt);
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
        public async Task ChangePassword_WhenDatabaseRejectsSessionUpdate_RollsBackPasswordAndVersion()
        {
            await using var factory = new CustomWebAppFactory();
            using var client = factory.CreateClient();
            var (id, credentials) = await RegisterAsync(client);
            var login = await LoginAsync(client, credentials);
            await using var scope = factory.Services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<DBContextRecipeBox>();
            var originalUser = await db.Users.AsNoTracking().SingleAsync(user => user.Id == id);
            var originalSession = await db.UserSessions.AsNoTracking().SingleAsync();
            await db.Database.ExecuteSqlRawAsync("""
                CREATE TRIGGER RejectPasswordSessionUpdate
                BEFORE UPDATE OF RefreshTokenHash ON UserSessions
                BEGIN
                    SELECT RAISE(ABORT, 'Simulated password session update failure');
                END;
                """);

            using var response = await SendPasswordChangeAsync(client, credentials.Password,
                Guid.NewGuid().ToString("N"), login.AccessToken);

            Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
            Assert.DoesNotContain("accessToken", await response.Content.ReadAsStringAsync());
            var savedUser = await db.Users.AsNoTracking().SingleAsync(user => user.Id == id);
            Assert.Equal(originalUser.PasswordHash, savedUser.PasswordHash);
            Assert.Equal(originalUser.AuthVersion, savedUser.AuthVersion);
            var savedSession = await db.UserSessions.AsNoTracking().SingleAsync();
            Assert.Equal(originalSession.AuthVersion, savedSession.AuthVersion);
            Assert.Equal(originalSession.RefreshTokenHash, savedSession.RefreshTokenHash);
            Assert.Equal(originalSession.ExpiresAt, savedSession.ExpiresAt);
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
            var sessionId = Guid.Parse(ReadClaim(login.AccessToken, "SessionId"));
            var stale = await users.GetCurrentSessionAsync(id, 1, sessionId, CancellationToken.None);
            Assert.NotNull(stale);
            using var response = await SendPasswordChangeAsync(client, credentials.Password,
                Guid.NewGuid().ToString("N"), login.AccessToken);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var changedUser = await users.GetByIdAsync(id, CancellationToken.None);
            Assert.NotNull(changedUser);

            var now = DateTime.UtcNow;
            Assert.False(await users.TryChangePasswordAsync(stale, stale.User.PasswordHash,
                RandomNumberGenerator.GetBytes(32), now, now.AddDays(30), CancellationToken.None));
            Assert.False(await users.TryCreateLoginSessionAsync(stale, stale.User.PasswordHash, CancellationToken.None));
            Assert.False(await users.TryRotateRefreshTokenAsync(stale, RandomNumberGenerator.GetBytes(32),
                now, now.AddDays(30), CancellationToken.None));

            var finalUser = await users.GetByIdAsync(id, CancellationToken.None);
            Assert.NotNull(finalUser);
            Assert.Equal(changedUser.PasswordHash, finalUser.PasswordHash);
            Assert.Equal(stale.AuthVersion + 1, finalUser.AuthVersion);
        }

        [Fact]
        public async Task ChangePassword_WithSnapshotBeforeRefresh_RollsBackAndPreservesRotatedHash()
        {
            await using var factory = new CustomWebAppFactory();
            using var client = factory.CreateClient();
            var (id, credentials) = await RegisterAsync(client);
            var login = await LoginAsync(client, credentials);
            await using var scope = factory.Services.CreateAsyncScope();
            var users = scope.ServiceProvider.GetRequiredService<IUserRepository>();
            var sessionId = Guid.Parse(ReadClaim(login.AccessToken, "SessionId"));
            var stale = await users.GetCurrentSessionAsync(id, 1, sessionId, CancellationToken.None);
            Assert.NotNull(stale);
            using var refresh = await client.PostAsJsonAsync("/api/users/refresh",
                new RefreshTokenRequest { RefreshToken = login.RefreshToken });
            Assert.Equal(HttpStatusCode.OK, refresh.StatusCode);
            var pair = await refresh.Content.ReadFromJsonAsync<LoginUserResponse>();
            Assert.NotNull(pair?.RefreshToken);
            var now = DateTime.UtcNow;

            Assert.False(await users.TryChangePasswordAsync(stale, "different-hash", RandomNumberGenerator.GetBytes(32),
                now, now.AddDays(30), CancellationToken.None));

            var current = await users.GetCurrentSessionAsync(id, stale.AuthVersion, sessionId, CancellationToken.None);
            Assert.NotNull(current);
            Assert.Equal(stale.User.PasswordHash, current.User.PasswordHash);
            Assert.Equal(SHA256.HashData(Encoding.UTF8.GetBytes(pair.RefreshToken)), current.RefreshTokenHash);
            Assert.Equal(HttpStatusCode.OK, await GetRefreshStatusAsync(client, pair.RefreshToken));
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
            await db.UserSessions.ExecuteUpdateAsync(setters => setters.SetProperty(session => session.AuthVersion, blockedUser.AuthVersion));
            var (matchingVersionToken, _) = tokens.GenerateToken(blockedUser, Guid.Parse(ReadClaim(originalLogin.AccessToken, "SessionId")));
            Assert.Equal(HttpStatusCode.Unauthorized, await GetUserStatusAsync(client, id, matchingVersionToken));
            Assert.Equal(HttpStatusCode.Unauthorized, await GetUserStatusAsync(client, id, originalLogin.AccessToken));

            Assert.True((await users.ChangeBlockStatusAsync(id, false, CancellationToken.None)).IsSuccess);
            Assert.Equal(HttpStatusCode.Unauthorized, await GetUserStatusAsync(client, id, originalLogin.AccessToken));
            await db.UserSessions.ExecuteUpdateAsync(setters => setters.SetProperty(session => session.AuthVersion, 2));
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

            var db = scope.ServiceProvider.GetRequiredService<DBContextRecipeBox>();
            Assert.Equal(1, await db.UserSessions.Where(session => session.UserId == id).ExecuteDeleteAsync());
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
            var (id, credentials) = await RegisterAsync(client);
            await using var scope = factory.Services.CreateAsyncScope();
            var users = scope.ServiceProvider.GetRequiredService<IUserService>();
            Assert.True((await users.ChangeRoleAsync(id, UserRoles.Admin, CancellationToken.None)).IsSuccess);
            var configuration = scope.ServiceProvider.GetRequiredService<IConfiguration>();
            var login = await LoginAsync(client, credentials);
            var token = SignToken(configuration, includeUserId ? id : null, authVersion,
                ReadClaim(login.AccessToken, "SessionId"));

            Assert.Equal(HttpStatusCode.Unauthorized, await GetUserStatusAsync(client, id, token));
        }

        [Theory]
        [InlineData("revoked")]
        [InlineData("expired")]
        [InlineData("deleted")]
        [InlineData("stale session version")]
        public async Task Jwt_IsRejectedAfterItsSessionBecomesInvalid(string state)
        {
            await using var factory = new CustomWebAppFactory();
            using var client = factory.CreateClient();
            var (id, credentials) = await RegisterAsync(client);
            await using var scope = factory.Services.CreateAsyncScope();
            var users = scope.ServiceProvider.GetRequiredService<IUserRepository>();
            var db = scope.ServiceProvider.GetRequiredService<DBContextRecipeBox>();
            Assert.True(await users.UpdateRoleAsync(id, UserRoles.Admin, CancellationToken.None));
            var login = await LoginAsync(client, credentials);
            var expiry = (await db.UserSessions.AsNoTracking().SingleAsync()).ExpiresAt;

            Assert.Equal(HttpStatusCode.OK, await GetUserStatusAsync(client, id, login.AccessToken));
            Assert.Equal(expiry, (await db.UserSessions.AsNoTracking().SingleAsync()).ExpiresAt);

            var now = DateTime.UtcNow;
            switch (state)
            {
                case "revoked":
                    await db.UserSessions.ExecuteUpdateAsync(setters => setters.SetProperty(session => session.RevokedAt, now));
                    break;
                case "expired":
                    await db.UserSessions.ExecuteUpdateAsync(setters => setters
                        .SetProperty(session => session.CreatedAt, now.AddDays(-2))
                        .SetProperty(session => session.LastRefreshedAt, now.AddDays(-2))
                        .SetProperty(session => session.ExpiresAt, now.AddDays(-1)));
                    break;
                case "deleted":
                    await db.UserSessions.ExecuteDeleteAsync();
                    break;
                case "stale session version":
                    await db.UserSessions.ExecuteUpdateAsync(setters => setters.SetProperty(session => session.AuthVersion, 1));
                    break;
            }

            Assert.Equal(HttpStatusCode.Unauthorized, await GetUserStatusAsync(client, id, login.AccessToken));
        }

        [Theory]
        [InlineData(null)]
        [InlineData("malformed")]
        [InlineData("00000000-0000-0000-0000-000000000000")]
        [InlineData("fe8aed6c-35b1-44ba-ab19-19abe671161d")]
        [InlineData("other user")]
        public async Task SignedJwt_WithInvalidSessionId_IsRejected(string? sessionId)
        {
            await using var factory = new CustomWebAppFactory();
            using var client = factory.CreateClient();
            var (id, _) = await RegisterAsync(client);
            await using var scope = factory.Services.CreateAsyncScope();
            var users = scope.ServiceProvider.GetRequiredService<IUserRepository>();
            Assert.True(await users.UpdateRoleAsync(id, UserRoles.Admin, CancellationToken.None));
            if (sessionId == "other user")
            {
                var (otherId, credentials) = await RegisterAsync(client);
                Assert.True(await users.UpdateRoleAsync(otherId, UserRoles.Admin, CancellationToken.None));
                sessionId = ReadClaim((await LoginAsync(client, credentials)).AccessToken, "SessionId");
            }
            var configuration = scope.ServiceProvider.GetRequiredService<IConfiguration>();
            var token = SignToken(configuration, id, "2", sessionId);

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

        private static async Task<string> SetLegacyPasswordHashAsync(DBContextRecipeBox db, User user, string password)
        {
            var hasher = new PasswordHasher<User>(Options.Create(new PasswordHasherOptions
            {
                CompatibilityMode = PasswordHasherCompatibilityMode.IdentityV2
            }));
            user.PasswordHash = hasher.HashPassword(user, password);
            await db.SaveChangesAsync();
            return user.PasswordHash;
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

        private static async Task<HttpStatusCode> GetRefreshStatusAsync(HttpClient client, string? token)
        {
            using var response = await client.PostAsJsonAsync("/api/users/refresh", new RefreshTokenRequest { RefreshToken = token });
            return response.StatusCode;
        }

        private static string SignToken(IConfiguration configuration, int? userId, string? authVersion, string? sessionId)
        {
            var claims = new List<Claim> { new(ClaimTypes.Role, UserRoles.Admin) };
            if (userId is int id)
                claims.Add(new Claim(ClaimTypes.NameIdentifier, id.ToString(CultureInfo.InvariantCulture)));
            if (authVersion is not null)
                claims.Add(new Claim(nameof(User.AuthVersion), authVersion));
            if (sessionId is not null)
                claims.Add(new Claim("SessionId", sessionId));

            var key = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(configuration["Jwt:Key"]!));
            var token = new JwtSecurityToken(configuration["Jwt:Issuer"], configuration["Jwt:Audience"], claims,
                expires: DateTime.UtcNow.AddMinutes(5), signingCredentials: new SigningCredentials(key, SecurityAlgorithms.HmacSha256));
            return new JwtSecurityTokenHandler().WriteToken(token);
        }
    }
}
