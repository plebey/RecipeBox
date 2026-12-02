using Microsoft.AspNetCore.Hosting;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using RecipeBox.Data;
using RecipeBox.DTOs.User;
using System.Data.Common;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using static RecipeBox.Tests.IntegrationTests.CustomWebAppFactory;

namespace RecipeBox.Tests.IntegrationTests
{
    public class SqlServerRefreshConcurrencyTests
    {
        [SqlServerFact]
        public async Task ConcurrentRefreshes_WithTheSameToken_AllowExactlyOneRotation()
        {
            var gate = new RotationGate();
            await WithSqlServerAsync(gate, async (client, db) =>
            {
                var (_, credentials) = await RegisterAsync(client);
                var login = await LoginAsync(client, credentials);
                Assert.NotNull(login.RefreshToken);
                var request = new RefreshTokenRequest { RefreshToken = login.RefreshToken };

                var first = client.PostAsJsonAsync("/api/users/refresh", request);
                var second = client.PostAsJsonAsync("/api/users/refresh", request);
                var responses = await Task.WhenAll(first, second);
                using var firstResponse = responses[0];
                using var secondResponse = responses[1];

                Assert.Equal(2, gate.Attempts);
                var success = Assert.Single(responses, response => response.StatusCode == HttpStatusCode.OK);
                var rejected = Assert.Single(responses, response => response.StatusCode == HttpStatusCode.Unauthorized);
                Assert.Equal("Invalid refresh token.", await rejected.Content.ReadAsStringAsync());
                var winner = await success.Content.ReadFromJsonAsync<LoginUserResponse>();
                Assert.NotNull(winner);
                Assert.NotNull(winner.RefreshToken);
                Assert.NotEqual(login.RefreshToken, winner.RefreshToken);
                var session = await db.UserSessions.AsNoTracking().SingleAsync();
                Assert.Equal(SHA256.HashData(Encoding.UTF8.GetBytes(winner.RefreshToken)), session.RefreshTokenHash);
            });
        }

        [SqlServerFact]
        public Task Logout_WhileRefreshWaitsToWrite_PreventsRotation() => RevokeWhileRefreshingAsync(logoutOthers: false);

        [SqlServerFact]
        public Task LogoutOthers_WhileRefreshWaitsToWrite_PreventsRotation() => RevokeWhileRefreshingAsync(logoutOthers: true);

        private static Task RevokeWhileRefreshingAsync(bool logoutOthers)
        {
            var gate = new PausedRotation();
            return WithSqlServerAsync(gate, async (client, db) =>
            {
                var (_, credentials) = await RegisterAsync(client);
                var target = await LoginAsync(client, credentials);
                var caller = logoutOthers ? await LoginAsync(client, credentials) : target;
                Assert.NotNull(target.RefreshToken);
                var hash = SHA256.HashData(Encoding.UTF8.GetBytes(target.RefreshToken));
                var refresh = client.PostAsJsonAsync("/api/users/refresh",
                    new RefreshTokenRequest { RefreshToken = target.RefreshToken });
                HttpStatusCode revokeStatus;
                try
                {
                    await gate.WaitUntilReadyAsync();
                    var path = logoutOthers ? "/api/users/logout-others" : "/api/users/logout";
                    using var request = new HttpRequestMessage(HttpMethod.Post, path);
                    request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", caller.AccessToken);
                    using var response = await client.SendAsync(request);
                    revokeStatus = response.StatusCode;
                }
                finally
                {
                    gate.Release();
                }

                using var refreshResponse = await refresh;
                Assert.Equal(HttpStatusCode.NoContent, revokeStatus);
                Assert.Equal(HttpStatusCode.Unauthorized, refreshResponse.StatusCode);
                var session = await db.UserSessions.AsNoTracking().SingleAsync(session => session.RefreshTokenHash == hash);
                Assert.NotNull(session.RevokedAt);
            });
        }

        private static async Task WithSqlServerAsync(DbCommandInterceptor interceptor, Func<HttpClient, DBContextRecipeBox, Task> run)
        {
            // Always create a new database, regardless of the catalog in the supplied connection string.
            var connection = new SqlConnectionStringBuilder(
                Environment.GetEnvironmentVariable(SqlServerFactAttribute.ConnectionStringVariable))
            {
                InitialCatalog = $"RecipeBox_Refresh_{Guid.NewGuid():N}",
                AttachDBFilename = string.Empty,
                Pooling = false
            };
            var options = new DbContextOptionsBuilder<DBContextRecipeBox>().UseSqlServer(connection.ConnectionString).Options;
            await using var db = new DBContextRecipeBox(options);

            try
            {
                await using var defaultFactory = new CustomWebAppFactory();
                await using var factory = defaultFactory.WithWebHostBuilder(builder => builder.ConfigureServices(services =>
                {
                    services.RemoveAll<IDbContextOptionsConfiguration<DBContextRecipeBox>>();
                    services.AddDbContext<DBContextRecipeBox>(database => database
                        .UseSqlServer(connection.ConnectionString)
                        .AddInterceptors(interceptor));
                }));
                using var client = factory.CreateClient();
                await run(client, db);
            }
            finally
            {
                await db.Database.EnsureDeletedAsync();
            }
        }

        private sealed class PausedRotation : DbCommandInterceptor
        {
            private readonly TaskCompletionSource _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
            private readonly TaskCompletionSource _released = new(TaskCreationOptions.RunContinuationsAsynchronously);

            public Task WaitUntilReadyAsync() => _ready.Task.WaitAsync(TimeSpan.FromSeconds(20));
            public void Release() => _released.TrySetResult();

            public override async ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command,
                CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
            {
                if (eventData.CommandSource == CommandSource.ExecuteUpdate &&
                    command.CommandText.Contains("[LastRefreshedAt]", StringComparison.Ordinal))
                {
                    _ready.TrySetResult();
                    await _released.Task.WaitAsync(TimeSpan.FromSeconds(20), cancellationToken);
                }
                return result;
            }
        }

        private sealed class RotationGate : DbCommandInterceptor
        {
            private readonly TaskCompletionSource _bothRequestsReady = new(TaskCreationOptions.RunContinuationsAsynchronously);
            private int _attempts;

            public int Attempts => Volatile.Read(ref _attempts);

            public override async ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command,
                CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
            {
                if (eventData.CommandSource != CommandSource.ExecuteUpdate)
                    return result;

                // Both requests must have read the original hash before either UPDATE runs.
                if (Interlocked.Increment(ref _attempts) == 2)
                    _bothRequestsReady.SetResult();

                await _bothRequestsReady.Task.WaitAsync(TimeSpan.FromSeconds(20), cancellationToken);
                return result;
            }
        }
    }

    public sealed class SqlServerFactAttribute : FactAttribute
    {
        internal const string ConnectionStringVariable = "RECIPEBOX_TEST_SQLSERVER";

        public SqlServerFactAttribute()
        {
            if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(ConnectionStringVariable)))
                Skip = $"Set {ConnectionStringVariable} to run against an isolated SQL Server instance.";
        }
    }
}
