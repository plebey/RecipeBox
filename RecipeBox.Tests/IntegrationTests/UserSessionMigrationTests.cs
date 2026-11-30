using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using RecipeBox.Common;
using RecipeBox.Data;
using RecipeBox.Models;

namespace RecipeBox.Tests.IntegrationTests
{
    public class UserSessionMigrationTests
    {
        [Fact]
        public void SqlServerMigration_CreatesAndDropsSessionTable()
        {
            const string previousMigration = "20261130130000_AddUserAuthVersion";
            const string sessionMigration = "AddUserSessions";
            var options = new DbContextOptionsBuilder<DBContextRecipeBox>().UseSqlServer().Options;
            using var db = new DBContextRecipeBox(options);
            var migrator = db.GetService<IMigrator>();

            var upScript = migrator.GenerateScript(previousMigration, sessionMigration);

            Assert.Contains("CREATE TABLE [UserSessions]", upScript);
            Assert.Contains("[Id] uniqueidentifier NOT NULL", upScript);
            Assert.Contains("[RefreshTokenHash] varbinary(64) NOT NULL", upScript);
            Assert.Contains("[UserAgent] nvarchar(512) NULL", upScript);
            Assert.Contains("PRIMARY KEY ([Id])", upScript);
            Assert.Contains("FOREIGN KEY ([UserId]) REFERENCES [Users] ([Id]) ON DELETE NO ACTION", upScript);
            Assert.Contains("CONSTRAINT [CK_UserSessions_AuthVersion_Positive] CHECK ([AuthVersion] > 0)", upScript);
            Assert.Contains("CONSTRAINT [CK_UserSessions_Timestamps] CHECK", upScript);
            Assert.Contains("CREATE UNIQUE INDEX [IX_UserSessions_RefreshTokenHash] ON [UserSessions] ([RefreshTokenHash])", upScript);
            Assert.Contains("CREATE INDEX [IX_UserSessions_UserId] ON [UserSessions] ([UserId])", upScript);
            Assert.Contains("CREATE INDEX [IX_UserSessions_ExpiresAt] ON [UserSessions] ([ExpiresAt])", upScript);

            var downScript = migrator.GenerateScript(sessionMigration, previousMigration);

            Assert.Contains("DROP TABLE [UserSessions]", downScript);
        }

        [Fact]
        public async Task UserWithSessions_CannotBeDeleted()
        {
            var options = new DbContextOptionsBuilder<DBContextRecipeBox>()
                .UseSqlite("Data Source=:memory:;Foreign Keys=True")
                .Options;
            await using var db = new DBContextRecipeBox(options);
            await db.Database.OpenConnectionAsync(CancellationToken.None);
            await db.Database.EnsureCreatedAsync(CancellationToken.None);

            var user = new User("owner@example.test", UserRoles.User) { PasswordHash = "test-hash" };
            var createdAt = DateTime.UtcNow;
            foreach (var hashByte in new byte[] { 1, 2 })
            {
                user.UserSessions.Add(new UserSession
                {
                    RefreshTokenHash = [hashByte],
                    AuthVersion = user.AuthVersion,
                    CreatedAt = createdAt,
                    LastRefreshedAt = createdAt,
                    ExpiresAt = createdAt.AddDays(30)
                });
            }

            db.Users.Add(user);
            await db.SaveChangesAsync(CancellationToken.None);
            db.ChangeTracker.Clear();

            var persistedUser = await db.Users.SingleAsync(CancellationToken.None);
            db.Users.Remove(persistedUser);
            var error = await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync(CancellationToken.None));

            Assert.Equal(19, Assert.IsType<SqliteException>(error.InnerException).SqliteErrorCode);
            Assert.Equal(1, await db.Users.CountAsync(CancellationToken.None));
            Assert.Equal(2, await db.UserSessions.CountAsync(CancellationToken.None));
        }
    }
}
