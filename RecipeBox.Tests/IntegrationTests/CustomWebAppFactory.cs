using Microsoft.AspNetCore.Hosting;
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
using RecipeBox.Models;
using RecipeBox.Services.Interfaces;
using System.Net.Http.Headers;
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
                db.Database.EnsureCreated();
                return host;
            }
            catch
            {
                host.Dispose();
                throw;
            }
        }

        public HttpClient CreateAuthenticatedClient(string role = UserRoles.User)
        {
            using var scope = Services.CreateScope();
            var tokens = scope.ServiceProvider.GetRequiredService<IJwtTokenService>();
            var user = new User("tester@example.test", role) { Id = 1 };
            var (token, _) = tokens.GenerateToken(user);

            var client = CreateClient();
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
            return client;
        }
    }
}
