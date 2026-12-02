using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using RecipeBox.Data;
using RecipeBox.DTOs.User;
using RecipeBox.Repository.Interfaces;
using Serilog;
using Serilog.Core;
using Serilog.Events;
using System.Collections.Concurrent;
using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using static RecipeBox.Tests.IntegrationTests.CustomWebAppFactory;

namespace RecipeBox.Tests.IntegrationTests
{
    public class UserSessionTests
    {
        [Fact]
        public async Task LoginRefreshListLogoutOthersAndLogout_UseTheSameCurrentSessionWithoutLoggingTokens()
        {
            var logs = new RecordedLogs();
            await using var baseFactory = new CustomWebAppFactory();
            await using var factory = baseFactory.WithWebHostBuilder(builder => builder.ConfigureServices(services =>
                services.AddSerilog((_, logger) => logger.MinimumLevel.Debug().WriteTo.Sink(logs), preserveStaticLogger: true)));
            using var client = factory.CreateClient();
            var (userId, credentials) = await RegisterAsync(client);
            var login = await LoginAsync(client, credentials);
            var other = await LoginAsync(client, credentials);
            var another = await LoginAsync(client, credentials);
            var (_, outsideCredentials) = await RegisterAsync(client);
            var outside = await LoginAsync(client, outsideCredentials);
            var refreshed = await RefreshAsync(client, login);
            var currentSessionId = SessionId(refreshed);
            Assert.Equal(SessionId(login), currentSessionId);
            await using var scope = factory.Services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<DBContextRecipeBox>();
            var version = await db.Users.Where(user => user.Id == userId).Select(user => user.AuthVersion).SingleAsync();
            var expiry = (await db.UserSessions.AsNoTracking().SingleAsync(session => session.Id == currentSessionId)).ExpiresAt;

            Assert.Equal(3, (await ListAsync(client, refreshed)).Count);
            await ExpectStatusAsync(client, HttpMethod.Post, "logout-others", refreshed, HttpStatusCode.NoContent);
            Assert.Equal(currentSessionId, Assert.Single(await ListAsync(client, refreshed)).Id);
            Assert.Equal(expiry, (await db.UserSessions.AsNoTracking().SingleAsync(session => session.Id == currentSessionId)).ExpiresAt);
            Assert.Equal(version, await db.Users.Where(user => user.Id == userId).Select(user => user.AuthVersion).SingleAsync());
            foreach (var revoked in new[] { other, another })
                await AssertTokensRejectedAsync(client, revoked);
            Assert.Equal(2, await db.UserSessions.CountAsync(session => session.UserId == userId && session.RevokedAt != null));
            Assert.Equal(SessionId(outside), Assert.Single(await ListAsync(client, outside)).Id);
            var outsideRefresh = await RefreshAsync(client, outside);

            await ExpectStatusAsync(client, HttpMethod.Post, "logout-others", refreshed, HttpStatusCode.NoContent);
            var current = await RefreshAsync(client, refreshed);
            await ExpectStatusAsync(client, HttpMethod.Post, "logout", current, HttpStatusCode.NoContent);
            await AssertTokensRejectedAsync(client, current);
            Assert.NotNull((await db.UserSessions.AsNoTracking().SingleAsync(session => session.Id == currentSessionId)).RevokedAt);

            Assert.Contains(logs.Messages, message => message.Contains("/api/users/logout-others", StringComparison.Ordinal));
            foreach (var pair in new[] { login, other, another, outside, refreshed, outsideRefresh, current })
            {
                Assert.NotNull(pair.RefreshToken);
                var hash = SHA256.HashData(Encoding.UTF8.GetBytes(pair.RefreshToken));
                Assert.True(!logs.Contains(pair.AccessToken) && !logs.Contains(pair.RefreshToken) &&
                    !logs.Contains(Convert.ToHexString(hash)) && !logs.Contains(Convert.ToBase64String(hash)),
                    "Session operations logged a token or a refresh token hash.");
            }
        }

        [Fact]
        public async Task Logout_RevokesOnlyCurrentSession()
        {
            await using var factory = new CustomWebAppFactory();
            using var client = factory.CreateClient();
            var (_, credentials) = await RegisterAsync(client);
            var current = await LoginAsync(client, credentials);
            var other = await LoginAsync(client, credentials);

            await ExpectStatusAsync(client, HttpMethod.Post, "logout", current, HttpStatusCode.NoContent);

            await AssertTokensRejectedAsync(client, current);
            Assert.Equal(SessionId(other), Assert.Single(await ListAsync(client, other)).Id);
            Assert.Equal(SessionId(other), SessionId(await RefreshAsync(client, other)));
        }

        [Fact]
        public async Task ListSessions_UsesOwnerAndActiveStateAndReturnsOnlyPublicFieldsInOrder()
        {
            await using var factory = new CustomWebAppFactory();
            using var client = factory.CreateClient();
            var (_, credentials) = await RegisterAsync(client);
            client.DefaultRequestHeaders.UserAgent.ParseAdd("RecipeBox.Test/5.0");
            var current = await LoginAsync(client, credentials);
            var newer = await LoginAsync(client, credentials);
            var revoked = await LoginAsync(client, credentials);
            var expired = await LoginAsync(client, credentials);
            var stale = await LoginAsync(client, credentials);
            var (_, outsiderCredentials) = await RegisterAsync(client);
            await LoginAsync(client, outsiderCredentials);
            await using var scope = factory.Services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<DBContextRecipeBox>();
            var newerId = SessionId(newer);
            var revokedId = SessionId(revoked);
            var expiredId = SessionId(expired);
            var staleId = SessionId(stale);
            var now = DateTime.UtcNow;
            await db.UserSessions.Where(session => session.Id == newerId)
                .ExecuteUpdateAsync(setters => setters.SetProperty(session => session.LastRefreshedAt, now));
            await db.UserSessions.Where(session => session.Id == revokedId)
                .ExecuteUpdateAsync(setters => setters.SetProperty(session => session.RevokedAt, now));
            await db.UserSessions.Where(session => session.Id == expiredId)
                .ExecuteUpdateAsync(setters => setters
                    .SetProperty(session => session.CreatedAt, now.AddDays(-2))
                    .SetProperty(session => session.LastRefreshedAt, now.AddDays(-2))
                    .SetProperty(session => session.ExpiresAt, now.AddDays(-1)));
            await db.UserSessions.Where(session => session.Id == staleId)
                .ExecuteUpdateAsync(setters => setters.SetProperty(session => session.AuthVersion, 2));

            using var response = await SendAsync(client, HttpMethod.Get, "sessions", current);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var body = await response.Content.ReadAsStringAsync();
            using var json = JsonDocument.Parse(body);
            foreach (var entry in json.RootElement.EnumerateArray())
                Assert.Equal(new[] { "createdAt", "expiresAt", "id", "isCurrent", "lastRefreshedAt", "userAgent" },
                    entry.EnumerateObject().Select(property => property.Name).Order(StringComparer.Ordinal).ToArray());
            var sessions = await response.Content.ReadFromJsonAsync<List<UserSessionResponse>>();
            Assert.NotNull(sessions);
            Assert.Collection(sessions,
                session => { Assert.Equal(newerId, session.Id); Assert.False(session.IsCurrent); },
                session => { Assert.Equal(SessionId(current), session.Id); Assert.True(session.IsCurrent); });
            Assert.All(sessions, session =>
            {
                Assert.Equal("RecipeBox.Test/5.0", session.UserAgent);
                Assert.Equal(DateTimeKind.Utc, session.CreatedAt.Kind);
                Assert.Equal(DateTimeKind.Utc, session.LastRefreshedAt.Kind);
                Assert.Equal(DateTimeKind.Utc, session.ExpiresAt.Kind);
            });
            await ExpectStatusAsync(client, HttpMethod.Post, "logout-others", current, HttpStatusCode.NoContent);
            var untouched = await db.UserSessions.AsNoTracking().Where(session => session.Id == expiredId || session.Id == staleId)
                .ToListAsync();
            Assert.Equal(2, untouched.Count);
            Assert.All(untouched, session => Assert.Null(session.RevokedAt));
        }

        [Fact]
        public async Task RevokeSession_RequiresOwnershipAndCanRevokeCurrentSession()
        {
            await using var factory = new CustomWebAppFactory();
            using var client = factory.CreateClient();
            var (_, credentials) = await RegisterAsync(client);
            var current = await LoginAsync(client, credentials);
            var other = await LoginAsync(client, credentials);
            var (_, outsideCredentials) = await RegisterAsync(client);
            var outside = await LoginAsync(client, outsideCredentials);
            using var foreign = await SendAsync(client, HttpMethod.Delete, $"sessions/{SessionId(outside)}", current);
            using var missing = await SendAsync(client, HttpMethod.Delete, $"sessions/{Guid.NewGuid()}", current);
            Assert.Equal(HttpStatusCode.NotFound, foreign.StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
            Assert.Equal(await missing.Content.ReadAsStringAsync(), await foreign.Content.ReadAsStringAsync());
            Assert.Single(await ListAsync(client, outside));

            var path = $"sessions/{SessionId(other)}";
            await ExpectStatusAsync(client, HttpMethod.Delete, path, current, HttpStatusCode.NoContent);
            await AssertTokensRejectedAsync(client, other);
            await using var scope = factory.Services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<DBContextRecipeBox>();
            var otherId = SessionId(other);
            var firstRevocation = (await db.UserSessions.AsNoTracking().SingleAsync(session => session.Id == otherId)).RevokedAt;
            Assert.NotNull(firstRevocation);
            await ExpectStatusAsync(client, HttpMethod.Delete, path, current, HttpStatusCode.NoContent);
            Assert.Equal(firstRevocation, (await db.UserSessions.AsNoTracking().SingleAsync(session => session.Id == otherId)).RevokedAt);
            Assert.True(Assert.Single(await ListAsync(client, current)).IsCurrent);
            await ExpectStatusAsync(client, HttpMethod.Delete, $"sessions/{SessionId(current)}", current, HttpStatusCode.NoContent);
            await AssertTokensRejectedAsync(client, current);
            Assert.Single(await ListAsync(client, outside));
        }

        [Theory]
        [InlineData("GET", "sessions")]
        [InlineData("POST", "logout")]
        [InlineData("POST", "logout-others")]
        [InlineData("DELETE", "sessions/6592cc72-f500-4428-b70f-e396628598b0")]
        public async Task SessionEndpoints_RequireAuthorization(string method, string path)
        {
            await using var factory = new CustomWebAppFactory();
            using var client = factory.CreateClient();
            using var request = new HttpRequestMessage(new HttpMethod(method), $"/api/users/{path}");
            using var response = await client.SendAsync(request);
            Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task RefreshWithSnapshotBeforeRevocation_CannotRotateRevokedSession(bool logoutOthers)
        {
            await using var factory = new CustomWebAppFactory();
            using var client = factory.CreateClient();
            var (_, credentials) = await RegisterAsync(client);
            var target = await LoginAsync(client, credentials);
            var caller = logoutOthers ? await LoginAsync(client, credentials) : target;
            Assert.NotNull(target.RefreshToken);
            await using var scope = factory.Services.CreateAsyncScope();
            var repository = scope.ServiceProvider.GetRequiredService<IUserRepository>();
            var hash = SHA256.HashData(Encoding.UTF8.GetBytes(target.RefreshToken));
            var before = await repository.GetActiveSessionByRefreshTokenHashAsync(hash, CancellationToken.None);
            Assert.NotNull(before);

            await ExpectStatusAsync(client, HttpMethod.Post, logoutOthers ? "logout-others" : "logout", caller, HttpStatusCode.NoContent);

            var now = DateTime.UtcNow;
            Assert.False(await repository.TryRotateRefreshTokenAsync(before, RandomNumberGenerator.GetBytes(32), now,
                now.AddDays(30), CancellationToken.None));
            var db = scope.ServiceProvider.GetRequiredService<DBContextRecipeBox>();
            var after = await db.UserSessions.AsNoTracking().SingleAsync(session => session.Id == before.Id);
            Assert.NotNull(after.RevokedAt);
            Assert.Equal(hash, after.RefreshTokenHash);
            Assert.Equal(before.ExpiresAt, after.ExpiresAt);
        }

        [Fact]
        public async Task SessionsAfterPasswordChange_ListOnlyTheRetainedSession()
        {
            await using var factory = new CustomWebAppFactory();
            using var client = factory.CreateClient();
            var (_, credentials) = await RegisterAsync(client);
            var login = await LoginAsync(client, credentials);
            await LoginAsync(client, credentials);
            using var request = new HttpRequestMessage(HttpMethod.Post, "/api/users/change-password")
            {
                Content = JsonContent.Create(new ChangePasswordRequest
                {
                    CurrentPassword = credentials.Password,
                    NewPassword = Guid.NewGuid().ToString("N")
                })
            };
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", login.AccessToken);
            using var response = await client.SendAsync(request);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var pair = await response.Content.ReadFromJsonAsync<LoginUserResponse>();
            Assert.NotNull(pair);
            var listed = Assert.Single(await ListAsync(client, pair));
            Assert.Equal(SessionId(login), listed.Id);
            Assert.True(listed.IsCurrent);
        }

        private static Guid SessionId(LoginUserResponse pair) =>
            Guid.Parse(new JwtSecurityTokenHandler().ReadJwtToken(pair.AccessToken).Claims.Single(claim => claim.Type == "SessionId").Value);

        private static async Task<HttpResponseMessage> SendAsync(HttpClient client, HttpMethod method, string path, LoginUserResponse pair)
        {
            using var request = new HttpRequestMessage(method, $"/api/users/{path}");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", pair.AccessToken);
            return await client.SendAsync(request);
        }

        private static async Task ExpectStatusAsync(HttpClient client, HttpMethod method, string path, LoginUserResponse pair,
            HttpStatusCode expected)
        {
            using var response = await SendAsync(client, method, path, pair);
            Assert.Equal(expected, response.StatusCode);
        }

        private static async Task<List<UserSessionResponse>> ListAsync(HttpClient client, LoginUserResponse pair)
        {
            using var response = await SendAsync(client, HttpMethod.Get, "sessions", pair);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var sessions = await response.Content.ReadFromJsonAsync<List<UserSessionResponse>>();
            Assert.NotNull(sessions);
            return sessions;
        }

        private static async Task<LoginUserResponse> RefreshAsync(HttpClient client, LoginUserResponse pair)
        {
            using var response = await SendRefreshAsync(client, pair);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var refreshed = await response.Content.ReadFromJsonAsync<LoginUserResponse>();
            Assert.NotNull(refreshed);
            return refreshed;
        }

        private static async Task AssertTokensRejectedAsync(HttpClient client, LoginUserResponse pair)
        {
            await ExpectStatusAsync(client, HttpMethod.Get, "sessions", pair, HttpStatusCode.Unauthorized);
            using var response = await SendRefreshAsync(client, pair);
            Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        }

        private static Task<HttpResponseMessage> SendRefreshAsync(HttpClient client, LoginUserResponse pair) =>
            client.PostAsJsonAsync("/api/users/refresh", new RefreshTokenRequest { RefreshToken = pair.RefreshToken });

        private sealed class RecordedLogs : ILogEventSink
        {
            public ConcurrentQueue<string> Messages { get; } = new();

            public void Emit(LogEvent logEvent) =>
                Messages.Enqueue($"{logEvent} {string.Join(" ", logEvent.Properties.Values)} {logEvent.Exception}");

            public bool Contains(string value) => Messages.Any(message => message.Contains(value, StringComparison.OrdinalIgnoreCase));
        }
    }
}
