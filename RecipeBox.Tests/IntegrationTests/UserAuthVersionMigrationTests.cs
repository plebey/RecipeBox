using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using RecipeBox.Data;

namespace RecipeBox.Tests.IntegrationTests
{
    public class UserAuthVersionMigrationTests
    {
        [Fact]
        public void SqlServerMigration_AddsNonNullableVersionWithDefaultForExistingUsers()
        {
            var options = new DbContextOptionsBuilder<DBContextRecipeBox>().UseSqlServer().Options;
            using var db = new DBContextRecipeBox(options);
            Assert.False(db.Database.HasPendingModelChanges());

            var script = db.GetService<IMigrator>().GenerateScript(
                "20260907111556_AddUsersAndRecipeOwnership", "20261130130000_AddUserAuthVersion");

            Assert.Matches(@"ALTER TABLE \[Users\] ADD \[AuthVersion\] int NOT NULL DEFAULT \(?1\)?;", script);
        }
    }
}
