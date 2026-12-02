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
            var gate = new RotationGate();

            try
            {
                await using var defaultFactory = new CustomWebAppFactory();
                await using var factory = defaultFactory.WithWebHostBuilder(builder => builder.ConfigureServices(services =>
                {
                    services.RemoveAll<IDbContextOptionsConfiguration<DBContextRecipeBox>>();
                    services.AddDbContext<DBContextRecipeBox>(database => database
                        .UseSqlServer(connection.ConnectionString)
                        .AddInterceptors(gate));
                }));
                using var client = factory.CreateClient();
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
            }
            finally
            {
                await db.Database.EnsureDeletedAsync();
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
