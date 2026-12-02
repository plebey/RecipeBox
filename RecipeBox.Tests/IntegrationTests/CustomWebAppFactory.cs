using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using RecipeBox.Common;
using RecipeBox.Data;
using RecipeBox.DTOs.User;
using RecipeBox.Models;
using RecipeBox.Repository.Interfaces;
using RecipeBox.Services.Interfaces;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;

namespace RecipeBox.Tests.IntegrationTests
{
    internal class CustomWebAppFactory : WebApplicationFactory<Program>
    {
        public CustomWebAppFactory()
        {
            ClientOptions.BaseAddress = new Uri("https://localhost");
            ClientOptions.AllowAutoRedirect = false;
        }

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<IDbContextOptionsConfiguration<DBContextRecipeBox>>();
                services.AddSingleton<SqliteConnection>(_ =>
                {
                    var connection = new SqliteConnection("Data Source=:memory:;Foreign Keys=True");
                    connection.Open();
                    return connection;
                });
                services.AddDbContext<DBContextRecipeBox>((provider, options) =>
                    options.UseSqlite(provider.GetRequiredService<SqliteConnection>()));
            });
        }

        protected override IHost CreateHost(IHostBuilder builder)
        {
            // Program reads the JWT settings before building the host.
            builder.ConfigureHostConfiguration(configuration =>
                configuration.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["ConnectionStrings:DefaultConnection"] = string.Empty,
                    ["Jwt:Key"] = Convert.ToHexString(RandomNumberGenerator.GetBytes(32)),
                    ["Jwt:Issuer"] = "RecipeBox.Tests",
                    ["Jwt:Audience"] = "RecipeBox.Tests",
                    ["Jwt:ExpiresMinutes"] = "5"
                }));

            var host = base.CreateHost(builder);
            try
            {
                using var scope = host.Services.CreateScope();
                var db = scope.ServiceProvider.GetRequiredService<DBContextRecipeBox>();
                if (db.Database.IsSqlite())
                    db.Database.EnsureCreated();
                return host;
            }
            catch
            {
                host.Dispose();
                throw;
            }
        }

        public static async Task<(int Id, LoginUserRequest Credentials)> RegisterAsync(HttpClient client)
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

        public static async Task<LoginUserResponse> LoginAsync(HttpClient client, LoginUserRequest credentials)
        {
            using var response = await client.PostAsJsonAsync("/api/users/login", credentials);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var login = await response.Content.ReadFromJsonAsync<LoginUserResponse>();
            Assert.NotNull(login);
            return login;
        }

        public async Task<HttpClient> CreateAuthenticatedClientAsync(string role = UserRoles.User)
        {
            await using var scope = Services.CreateAsyncScope();
            var tokens = scope.ServiceProvider.GetRequiredService<IJwtTokenService>();
            var users = scope.ServiceProvider.GetRequiredService<IUserRepository>();
            var hasher = scope.ServiceProvider.GetRequiredService<IPasswordHasher<User>>();
            var user = new User($"tester-{Guid.NewGuid():N}@example.test", role);
            user.PasswordHash = hasher.HashPassword(user, Guid.NewGuid().ToString("N"));
            await users.CreateAsync(user, CancellationToken.None);
            var (token, _) = tokens.GenerateToken(user);

            var client = CreateClient();
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
            return client;
        }
    }
}
