using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using RecipeBox.Common;
using RecipeBox.Data;
using RecipeBox.DTOs.Ingredients;
using RecipeBox.Models;
using System.Net;
using System.Net.Http.Json;

namespace RecipeBox.Tests.IntegrationTests
{
    public class IngredientApiTests
    {
        [Fact]
        public async Task CreateIngredient_WithValidData_Returns201()
        {
            await using var factory = new CustomWebAppFactory();
            using var client = await factory.CreateAuthenticatedClientAsync();
            var request = new CreateIngredientRequest { Name = "Sugar", Unit = "kg" };

            using var response = await client.PostAsJsonAsync("/api/ingredients", request);

            Assert.Equal(HttpStatusCode.Created, response.StatusCode);
            Assert.NotNull(response.Headers.Location);
            var created = await response.Content.ReadFromJsonAsync<IngredientResponse>();
            Assert.NotNull(created);
            Assert.Equal(request.Name, created.Name);
            Assert.Equal(request.Unit, created.Unit);

            await using var scope = factory.Services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<DBContextRecipeBox>();
            var ingredient = await db.Ingredients.SingleAsync();
            Assert.Equal(ingredient.Id, created.Id);
            Assert.Equal(request.Name, ingredient.Name);
            Assert.Equal(request.Unit, ingredient.Unit);
        }

        [Fact]
        public async Task CreateIngredient_WithDuplicateName_ReturnsErrorConflict()
        {
            await using var factory = new CustomWebAppFactory();
            using var client = await factory.CreateAuthenticatedClientAsync();
            var request = new CreateIngredientRequest { Name = "Sugar", Unit = "kg" };

            using var firstResponse = await client.PostAsJsonAsync("/api/ingredients", request);
            Assert.Equal(HttpStatusCode.Created, firstResponse.StatusCode);
            using var secondResponse = await client.PostAsJsonAsync("/api/ingredients", request);
            Assert.Equal(HttpStatusCode.Conflict, secondResponse.StatusCode);

            await using var scope = factory.Services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<DBContextRecipeBox>();
            var ingredient = await db.Ingredients.SingleAsync();
            Assert.Equal(request.Name, ingredient.Name);
        }

        [Fact]
        public async Task CreateIngredient_WithEmptyName_ReturnsErrorValidation()
        {
            await using var factory = new CustomWebAppFactory();
            using var client = await factory.CreateAuthenticatedClientAsync();
            var request = new CreateIngredientRequest { Name = "    ", Unit = "kg" };

            using var response = await client.PostAsJsonAsync("/api/ingredients", request);

            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            await using var scope = factory.Services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<DBContextRecipeBox>();
            Assert.False(await db.Ingredients.AnyAsync());
        }

        [Fact]
        public async Task CreateIngredient_WithoutToken_Returns401AndDoesNotSave()
        {
            await using var factory = new CustomWebAppFactory();
            using var client = factory.CreateClient();
            var request = new CreateIngredientRequest { Name = "Sugar", Unit = "kg" };

            using var response = await client.PostAsJsonAsync("/api/ingredients", request);

            Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
            Assert.Contains(response.Headers.WwwAuthenticate, header => header.Scheme == "Bearer");
            await using var scope = factory.Services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<DBContextRecipeBox>();
            Assert.False(await db.Ingredients.AnyAsync());
        }

        [Theory]
        [InlineData(UserRoles.User, HttpStatusCode.Forbidden, true)]
        [InlineData(UserRoles.Admin, HttpStatusCode.NoContent, false)]
        public async Task DeleteIngredient_WithRole_EnforcesAdminOnly(
            string role, HttpStatusCode expectedStatus, bool ingredientRemains)
        {
            await using var factory = new CustomWebAppFactory();
            using var client = await factory.CreateAuthenticatedClientAsync(role);
            await using var scope = factory.Services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<DBContextRecipeBox>();
            var ingredient = new Ingredient("Sugar", "kg");
            db.Ingredients.Add(ingredient);
            await db.SaveChangesAsync();

            using var response = await client.DeleteAsync($"/api/ingredients/{ingredient.Id}");

            Assert.Equal(expectedStatus, response.StatusCode);
            Assert.Equal(ingredientRemains, await db.Ingredients.AnyAsync(item => item.Id == ingredient.Id));
        }
    }
}
