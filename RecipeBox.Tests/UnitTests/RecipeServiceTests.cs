using Moq;
using RecipeBox.Common;
using RecipeBox.DTOs.Recipe;
using RecipeBox.DTOs.RecipeIngredients;
using RecipeBox.Models;
using RecipeBox.Repository.Interfaces;
using RecipeBox.Services;
using RecipeBox.Services.Interfaces;

namespace RecipeBox.Tests.UnitTests
{
    public class RecipeServiceTests
    {
        private const int OwnerId = 42;
        private const int OtherUserId = 99;
        private readonly Mock<ICurrentUserService> _currentUser = new();

        public RecipeServiceTests()
        {
            _currentUser.SetupGet(user => user.UserId).Returns(OwnerId);
            _currentUser.SetupGet(user => user.Role).Returns(UserRoles.User);
        }

        public static TheoryData<decimal, bool> IngredientAmountCases => new()
        {
            { -0.001m, false },
            { 0m, false },
            { 0.0009m, false },
            { 0.001m, true },
            { 1.2340m, true },
            { 1.2345m, false },
            { 9_999_999.999m, true },
            { 9_999_999.9991m, false },
            { 10_000_000m, false },
            { 10_000_000.001m, false }
        };

        [Theory]
        [MemberData(nameof(IngredientAmountCases))]
        public async Task Create_ValidatesIngredientAmount(decimal amount, bool shouldAccept)
        {
            var mockRepo = new Mock<IRecipeRepository>();
            mockRepo.Setup(repo => repo.CreateAsync(It.IsAny<Recipe>(), CancellationToken.None))
                    .ReturnsAsync((Recipe recipe, CancellationToken token) => recipe);
            var mockIngrRepo = new Mock<IIngredientRepository>();
            mockIngrRepo.Setup(repo => repo.GetByIdAsync(1, CancellationToken.None))
                        .ReturnsAsync(new Ingredient("Соль", "г"));

            var service = new RecipeService(mockRepo.Object, mockIngrRepo.Object, _currentUser.Object);
            var request = new CreateRecipeRequest
            {
                Name = "Борщ",
                RecipeIngredients = [new CreateRecipeIngredientRequest { IngredientId = 1, Amount = amount }]
            };

            var result = await service.CreateAsync(request, CancellationToken.None);

            Assert.Equal(shouldAccept, result.IsSuccess);
            Assert.Equal<ErrorType?>(shouldAccept ? null : ErrorType.Validation, result.ErrorType);
            if (shouldAccept)
            {
                Assert.NotNull(result.Value);
                Assert.Equal(amount, Assert.Single(result.Value.Ingredients).Amount);
            }
            else
            {
                Assert.Null(result.Value);
            }

            var expectedCalls = shouldAccept ? Times.Once() : Times.Never();
            mockRepo.Verify(repo => repo.CreateAsync(It.IsAny<Recipe>(), CancellationToken.None), expectedCalls);
            mockIngrRepo.Verify(repo => repo.GetByIdAsync(It.IsAny<int>(), CancellationToken.None), expectedCalls);
        }

        [Theory]
        [MemberData(nameof(IngredientAmountCases))]
        public async Task Update_ValidatesIngredientAmount(decimal amount, bool shouldAccept)
        {
            var mockRepo = new Mock<IRecipeRepository>();
            mockRepo.Setup(repo => repo.GetByIdAsync(1, CancellationToken.None))
                    .ReturnsAsync(new Recipe(OwnerId, "Борщ") { Id = 1 });
            mockRepo.Setup(repo => repo.UpdateAsync(1, It.IsAny<Recipe>(), CancellationToken.None))
                    .ReturnsAsync((int id, Recipe recipe, CancellationToken token) =>
                    {
                        Assert.Equal(amount, Assert.Single(recipe.RecipeIngredients).Amount);
                        return true;
                    });
            var mockIngrRepo = new Mock<IIngredientRepository>();
            mockIngrRepo.Setup(repo => repo.GetByIdAsync(1, CancellationToken.None))
                        .ReturnsAsync(new Ingredient("Соль", "г"));

            var service = new RecipeService(mockRepo.Object, mockIngrRepo.Object, _currentUser.Object);
            var request = new UpdateRecipeRequest
            {
                Name = "Борщ",
                RecipeIngredients = [new CreateRecipeIngredientRequest { IngredientId = 1, Amount = amount }]
            };

            var result = await service.UpdateAsync(1, request, CancellationToken.None);

            Assert.Equal(shouldAccept, result.IsSuccess);
            Assert.Equal<ErrorType?>(shouldAccept ? null : ErrorType.Validation, result.ErrorType);
            var expectedCalls = shouldAccept ? Times.Once() : Times.Never();
            mockRepo.Verify(repo => repo.UpdateAsync(It.IsAny<int>(), It.IsAny<Recipe>(), CancellationToken.None), expectedCalls);
            mockIngrRepo.Verify(repo => repo.GetByIdAsync(It.IsAny<int>(), CancellationToken.None), expectedCalls);
        }

        // проверить корректность построения респонза? например, что ингредиенты в рецепте и в респонзе одни и те же
        [Fact]
        public async Task Create_WithTwoIngredients_ReturnsRecipeWithExactTwoIngredients()
        {
            var mockRepo = new Mock<IRecipeRepository>();
            var mockIngrRepo = new Mock<IIngredientRepository>();
            mockRepo.Setup(repo => repo.CreateAsync(It.IsAny<Recipe>(), CancellationToken.None))
                    .ReturnsAsync((Recipe i, CancellationToken token) => i);
            mockIngrRepo.Setup(s => s.GetByIdAsync(1, CancellationToken.None))
                           .ReturnsAsync(new Ingredient("Ингред1", "Кг."));
            mockIngrRepo.Setup(s => s.GetByIdAsync(3, CancellationToken.None))
                           .ReturnsAsync(new Ingredient("Ингред3", "г."));

            var service = new RecipeService(mockRepo.Object, mockIngrRepo.Object, _currentUser.Object);
            var recIngReq = new List<CreateRecipeIngredientRequest>();
            recIngReq.Add(new CreateRecipeIngredientRequest { IngredientId = 1, Amount = 2.0m });
            recIngReq.Add(new CreateRecipeIngredientRequest { IngredientId = 3, Amount = 2.0m });
            var recReq = new CreateRecipeRequest { Name = "Борщ", RecipeIngredients = recIngReq };

            var res = await service.CreateAsync(recReq, CancellationToken.None);

            Assert.True(res.IsSuccess);
            Assert.NotNull(res.Value);
            Assert.Collection(res.Value.Ingredients,
                ingredient =>
                {
                    Assert.Equal(1, ingredient.IngredientId);
                    Assert.Equal("Ингред1", ingredient.IngredientName);
                    Assert.Equal("Кг.", ingredient.Unit);
                    Assert.Equal(2.0m, ingredient.Amount);
                },
                ingredient =>
                {
                    Assert.Equal(3, ingredient.IngredientId);
                    Assert.Equal("Ингред3", ingredient.IngredientName);
                    Assert.Equal("г.", ingredient.Unit);
                    Assert.Equal(2.0m, ingredient.Amount);
                });
            mockRepo.Verify(repo => repo.CreateAsync(
                It.Is<Recipe>(recipe => recipe.UserId == OwnerId), CancellationToken.None), Times.Once);
            mockIngrRepo.Verify(s => s.GetByIdAsync(It.IsAny<int>(), CancellationToken.None), Times.Exactly(2));

        }

        // проверка при несуществующем ингредиенте (вызов create 0 раз)
        [Fact]
        public async Task Create_WithInvalidIngredients_ReturnsErrorNotFound()
        {
            var mockRepo = new Mock<IRecipeRepository>();
            var mockIngrRepo = new Mock<IIngredientRepository>();
            mockRepo.Setup(repo => repo.CreateAsync(It.IsAny<Recipe>(), CancellationToken.None))
                    .ReturnsAsync((Recipe i, CancellationToken token) => i);
            mockIngrRepo.Setup(s => s.GetByIdAsync(It.IsAny<int>(), CancellationToken.None))
                           .ReturnsAsync((Ingredient?)null);

            var service = new RecipeService(mockRepo.Object, mockIngrRepo.Object, _currentUser.Object);
            var recIngReq = new List<CreateRecipeIngredientRequest>();
            recIngReq.Add(new CreateRecipeIngredientRequest { IngredientId = 1, Amount = 2.0m });
            recIngReq.Add(new CreateRecipeIngredientRequest { IngredientId = 3, Amount = 2.0m });
            var recReq = new CreateRecipeRequest { Name = "Борщ" , RecipeIngredients = recIngReq};

            var res = await service.CreateAsync(recReq, CancellationToken.None);

            Assert.False(res.IsSuccess);
            Assert.Null(res.Value);
            Assert.Equal(ErrorType.NotFound, res.ErrorType);
            mockRepo.Verify(repo => repo.CreateAsync(It.IsAny<Recipe>(), CancellationToken.None), Times.Never);
            mockIngrRepo.Verify(s => s.GetByIdAsync(It.IsAny<int>(), CancellationToken.None), Times.Once);

        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task Create_WithoutIngredients_ReturnsRecipeResponse(bool includeEmptyList)
        {
            var mockRepo = new Mock<IRecipeRepository>();
            var mockIngrRepo = new Mock<IIngredientRepository>();
            mockRepo.Setup(repo => repo.CreateAsync(It.IsAny<Recipe>(), CancellationToken.None))
                    .ReturnsAsync((Recipe i, CancellationToken token) => i);
            mockIngrRepo.Setup(s => s.GetByIdAsync(It.IsAny<int>(), CancellationToken.None))
                           .ReturnsAsync(new Ingredient("Ингред1", "Кг."));

            var service = new RecipeService(mockRepo.Object, mockIngrRepo.Object, _currentUser.Object);
            var recReq = new CreateRecipeRequest
            {
                Name = "Борщ",
                RecipeIngredients = includeEmptyList ? [] : null
            };

            var res = await service.CreateAsync(recReq, CancellationToken.None);

            Assert.True(res.IsSuccess);
            Assert.NotNull(res.Value);
            Assert.Equal("Борщ", res.Value.Name);
            Assert.Empty(res.Value.Ingredients);
            mockRepo.Verify(repo => repo.CreateAsync(It.IsAny<Recipe>(), CancellationToken.None), Times.Once);
            mockIngrRepo.Verify(s => s.GetByIdAsync(It.IsAny<int>(), CancellationToken.None), Times.Never);

        }

        // проверка со всеми корректными данными и заполненным ингредиентом (вызов create 1 раз)
        [Fact]
        public async Task Create_WithIngredients_ReturnsRecipeResponse()
        {
            var mockRepo = new Mock<IRecipeRepository>();
            var mockIngrRepo = new Mock<IIngredientRepository>();
            mockRepo.Setup(repo => repo.CreateAsync(It.IsAny<Recipe>(), CancellationToken.None))
                    .ReturnsAsync((Recipe i, CancellationToken token) => i);
            mockIngrRepo.Setup(s => s.GetByIdAsync(It.IsAny<int>(), CancellationToken.None))
                           .ReturnsAsync(new Ingredient("Ингред1", "Кг."));

            var service = new RecipeService(mockRepo.Object, mockIngrRepo.Object, _currentUser.Object);
            var recIngReq = new List<CreateRecipeIngredientRequest>();
            recIngReq.Add(new CreateRecipeIngredientRequest { IngredientId = 1, Amount = 2.0m });
            recIngReq.Add(new CreateRecipeIngredientRequest { IngredientId = 2, Amount = 3.0m });
            var recReq = new CreateRecipeRequest { Name = "Борщ", RecipeIngredients = recIngReq };

            var res = await service.CreateAsync(recReq, CancellationToken.None);

            Assert.True(res.IsSuccess);
            Assert.NotNull(res.Value);
            Assert.Equal("Борщ", res.Value.Name);
            mockRepo.Verify(repo => repo.CreateAsync(It.IsAny<Recipe>(), CancellationToken.None), Times.Once);
            mockIngrRepo.Verify(s => s.GetByIdAsync(It.IsAny<int>(), CancellationToken.None), Times.Exactly(2));

        }

        // проверка на пустые значения имени и с корректными данными (вызов create 0 раз)
        [Theory]
        [InlineData(null)]
        [InlineData("")]
        [InlineData(" ")]
        [InlineData("   ")]
        public async Task Create_WithEmptyName_ReturnsErrorValidation(string? name)
        {
            var mockRepo = new Mock<IRecipeRepository>();
            var mockIngrRepo = new Mock<IIngredientRepository>();
            mockRepo.Setup(repo => repo.CreateAsync(It.IsAny<Recipe>(), CancellationToken.None))
                    .ReturnsAsync((Recipe i, CancellationToken token) => i);
            mockIngrRepo.Setup(s => s.GetByIdAsync(It.IsAny<int>(), CancellationToken.None))
                           .ReturnsAsync(new Ingredient("Ингред1", "Кг."));

            var service = new RecipeService(mockRepo.Object, mockIngrRepo.Object, _currentUser.Object);
            var recReq = new CreateRecipeRequest { Name = name! };

            var res = await service.CreateAsync(recReq, CancellationToken.None);

            Assert.False(res.IsSuccess);
            Assert.Null(res.Value);
            Assert.Equal(ErrorType.Validation, res.ErrorType);
            mockRepo.Verify(repo => repo.CreateAsync(It.IsAny<Recipe>(), CancellationToken.None), Times.Never);
            mockIngrRepo.Verify(s => s.GetByIdAsync(It.IsAny<int>(), CancellationToken.None), Times.Never);

        }
        // проверка на пустые значения имени и с корректными данными (вызов create 0 раз)
        [Theory]
        [InlineData(null)]
        [InlineData("")]
        [InlineData(" ")]
        public async Task Update_WithEmptyName_ReturnsErrorValidation(string? name)
        {
            var mockRepo = new Mock<IRecipeRepository>();
            mockRepo.Setup(repo => repo.UpdateAsync(It.IsAny<int>(), It.IsAny<Recipe>(), CancellationToken.None))
                    .ReturnsAsync(true);
            var mockIngrRepo = new Mock<IIngredientRepository>();
            mockIngrRepo.Setup(s => s.GetByIdAsync(It.IsAny<int>(), CancellationToken.None))
                           .ReturnsAsync(new Ingredient("Соль", "г"));

            var service = new RecipeService(mockRepo.Object, mockIngrRepo.Object, _currentUser.Object);
            var updRecReq = new UpdateRecipeRequest { Name = name! };

            var res = await service.UpdateAsync(1, updRecReq, CancellationToken.None);

            Assert.False(res.IsSuccess);
            Assert.Equal(ErrorType.Validation, res.ErrorType);
            mockRepo.Verify(repo => repo.UpdateAsync(It.IsAny<int>(), It.IsAny<Recipe>(), CancellationToken.None), Times.Never);
            mockIngrRepo.Verify(s => s.GetByIdAsync(It.IsAny<int>(), CancellationToken.None), Times.Never);
        }
        // проверка при несуществующем ингредиенте (вызов create 0 раз)
        [Fact]
        public async Task Update_WithInvalidIngredient_ReturnsErrorNotFound()
        {
            var mockRepo = new Mock<IRecipeRepository>();
            mockRepo.Setup(repo => repo.GetByIdAsync(1, CancellationToken.None))
                    .ReturnsAsync(new Recipe(OwnerId, "Борщ") { Id = 1 });
            mockRepo.Setup(repo => repo.UpdateAsync(It.IsAny<int>(), It.IsAny<Recipe>(), CancellationToken.None))
                    .ReturnsAsync(false);

            var mockIngrRepo = new Mock<IIngredientRepository>();
            var testIngredient = new Ingredient("Соль", "г");
            mockIngrRepo.Setup(s => s.GetByIdAsync(1, CancellationToken.None))
                           .ReturnsAsync(testIngredient);
            mockIngrRepo.Setup(s => s.GetByIdAsync(3, CancellationToken.None))
                           .ReturnsAsync((Ingredient?)null);

            var service = new RecipeService(mockRepo.Object, mockIngrRepo.Object, _currentUser.Object);
            var ingrReqList = new List<CreateRecipeIngredientRequest>();
            ingrReqList.Add(new CreateRecipeIngredientRequest { IngredientId = 1 , Amount = 1.0m});
            ingrReqList.Add(new CreateRecipeIngredientRequest { IngredientId = 3 , Amount = 1.0m});
            var updRecReq = new UpdateRecipeRequest { Name = "name", RecipeIngredients = ingrReqList };

            var res = await service.UpdateAsync(1, updRecReq, CancellationToken.None);

            Assert.False(res.IsSuccess);
            Assert.Equal(ErrorType.NotFound, res.ErrorType);
            mockRepo.Verify(repo => repo.UpdateAsync(It.IsAny<int>(), It.IsAny<Recipe>(), CancellationToken.None), Times.Never);
            mockIngrRepo.Verify(s => s.GetByIdAsync(It.IsAny<int>(), CancellationToken.None), Times.Exactly(2));
        }
        // проверка со всеми корректными данными (вызов create 1 раз)
        [Theory]
        [InlineData(OwnerId, UserRoles.User)]
        [InlineData(OtherUserId, UserRoles.Admin)]
        public async Task Update_WithValidIngredients_PreservesOwner(int userId, string role)
        {
            _currentUser.SetupGet(user => user.UserId).Returns(userId);
            _currentUser.SetupGet(user => user.Role).Returns(role);
            var mockRepo = new Mock<IRecipeRepository>();
            mockRepo.Setup(repo => repo.GetByIdAsync(1, CancellationToken.None))
                    .ReturnsAsync(new Recipe(OwnerId, "Борщ") { Id = 1 });
            mockRepo.Setup(repo => repo.UpdateAsync(It.IsAny<int>(), It.IsAny<Recipe>(), CancellationToken.None))
                    .ReturnsAsync(true);

            var mockIngrRepo = new Mock<IIngredientRepository>();
            var testIngredient = new Ingredient("Соль", "г");
            mockIngrRepo.Setup(s => s.GetByIdAsync(It.IsAny<int>(), CancellationToken.None))
                           .ReturnsAsync(testIngredient);

            var service = new RecipeService(mockRepo.Object, mockIngrRepo.Object, _currentUser.Object);
            var ingrReqList = new List<CreateRecipeIngredientRequest>();
            ingrReqList.Add(new CreateRecipeIngredientRequest { IngredientId = 1, Amount = 1.0m });
            ingrReqList.Add(new CreateRecipeIngredientRequest { IngredientId = 3, Amount = 1.0m });
            var updRecReq = new UpdateRecipeRequest { Name = "name", RecipeIngredients = ingrReqList };

            var res = await service.UpdateAsync(1, updRecReq, CancellationToken.None);

            Assert.True(res.IsSuccess);
            mockRepo.Verify(repo => repo.UpdateAsync(1, It.Is<Recipe>(recipe =>
                recipe.UserId == OwnerId &&
                recipe.Name == updRecReq.Name &&
                recipe.RecipeIngredients.Count == 2), CancellationToken.None), Times.Once);
            mockIngrRepo.Verify(s => s.GetByIdAsync(It.IsAny<int>(), CancellationToken.None), Times.Exactly(2));
        }

        // проверка на возврат пустого значения при пустом/отсутствующем имени
        [Theory]
        [InlineData(null)]
        [InlineData("")]
        [InlineData(" ")]
        public async Task GetByName_WithEmptyName_ReturnsErrorValidation(string? name)
        {
            var mockRepo = new Mock<IRecipeRepository>();
            mockRepo.Setup(repo => repo.GetByNameAsync(It.IsAny<string>(), CancellationToken.None))
                    .ReturnsAsync(Enumerable.Empty<Recipe>());
            var mockIngrRepo = new Mock<IIngredientRepository>();

            var service = new RecipeService(mockRepo.Object, mockIngrRepo.Object, _currentUser.Object);

            var res = await service.GetByNameAsync(name!, CancellationToken.None);

            Assert.False(res.IsSuccess);
            Assert.Equal(ErrorType.Validation, res.ErrorType);
            mockRepo.Verify(repo => repo.GetByNameAsync(It.IsAny<string>(), CancellationToken.None), Times.Never);
        }

        // проверка на возврат пустого значения при отсутствии совпадений
        [Theory]
        [InlineData("Омлет")]
        public async Task GetByName_WithNoMatches_ReturnsEmptyEnumerableResponse(string name)
        {
            var mockRepo = new Mock<IRecipeRepository>();
            mockRepo.Setup(repo => repo.GetByNameAsync(It.IsAny<string>(), CancellationToken.None))
                    .ReturnsAsync(Enumerable.Empty<Recipe>());
            var mockIngrRepo = new Mock<IIngredientRepository>();

            var service = new RecipeService(mockRepo.Object, mockIngrRepo.Object, _currentUser.Object);

            var res = await service.GetByNameAsync(name, CancellationToken.None);


            Assert.True(res.IsSuccess);
            Assert.NotNull(res.Value);
            Assert.Empty(res.Value);
            mockRepo.Verify(repo => repo.GetByNameAsync(It.IsAny<string>(), CancellationToken.None), Times.Once);
        }


        //ТЕСТ НА ДОБАВЛЕНИЕ 2 ОДИНАКОВЫХ ИНГРЕДИЕНТОВ В РЕЦЕПТ
        [Fact]
        public async Task Create_WithTwoSameIngredients_ReturnsErrorValidation()
        {
            var mockRepo = new Mock<IRecipeRepository>();
            var mockIngrRepo = new Mock<IIngredientRepository>();
            mockRepo.Setup(repo => repo.CreateAsync(It.IsAny<Recipe>(), CancellationToken.None))
                    .ReturnsAsync((Recipe i, CancellationToken token) => i);
            mockIngrRepo.Setup(s => s.GetByIdAsync(It.IsAny<int>(), CancellationToken.None))
                           .ReturnsAsync(new Ingredient("Ингред1", "Кг."));

            var service = new RecipeService(mockRepo.Object, mockIngrRepo.Object, _currentUser.Object);
            var ingrReqList = new List<CreateRecipeIngredientRequest>();
            ingrReqList.Add(new CreateRecipeIngredientRequest { IngredientId = 1, Amount = 1.0m });
            ingrReqList.Add(new CreateRecipeIngredientRequest { IngredientId = 1, Amount = 1.0m });
            var recReq = new CreateRecipeRequest { Name = "recipeName", RecipeIngredients = ingrReqList };

            var res = await service.CreateAsync(recReq, CancellationToken.None);

            Assert.False(res.IsSuccess);
            Assert.Null(res.Value);
            Assert.Equal(ErrorType.Validation, res.ErrorType);
            mockRepo.Verify(repo => repo.CreateAsync(It.IsAny<Recipe>(), CancellationToken.None), Times.Never);
            mockIngrRepo.Verify(s => s.GetByIdAsync(1, CancellationToken.None), Times.Once);
        }

        [Fact]
        public async Task Create_WithoutCurrentUser_ReturnsUnauthorized()
        {
            _currentUser.SetupGet(user => user.UserId).Returns((int?)null);
            var mockRepo = new Mock<IRecipeRepository>();
            var mockIngrRepo = new Mock<IIngredientRepository>();
            var service = new RecipeService(mockRepo.Object, mockIngrRepo.Object, _currentUser.Object);
            var request = new CreateRecipeRequest { Name = "Борщ", RecipeIngredients = [] };

            var result = await service.CreateAsync(request, CancellationToken.None);

            Assert.False(result.IsSuccess);
            Assert.Equal(ErrorType.Unauthorized, result.ErrorType);
            Assert.Null(result.Value);
            mockRepo.Verify(repo => repo.CreateAsync(It.IsAny<Recipe>(), CancellationToken.None), Times.Never);
        }

        [Fact]
        public async Task Update_ByOtherUser_ReturnsForbidden()
        {
            _currentUser.SetupGet(user => user.UserId).Returns(OtherUserId);
            var mockRepo = new Mock<IRecipeRepository>();
            mockRepo.Setup(repo => repo.GetByIdAsync(1, CancellationToken.None))
                    .ReturnsAsync(new Recipe(OwnerId, "Борщ") { Id = 1 });
            var mockIngrRepo = new Mock<IIngredientRepository>();
            var service = new RecipeService(mockRepo.Object, mockIngrRepo.Object, _currentUser.Object);
            var request = new UpdateRecipeRequest { Name = "Суп", RecipeIngredients = [] };

            var result = await service.UpdateAsync(1, request, CancellationToken.None);

            Assert.False(result.IsSuccess);
            Assert.Equal(ErrorType.Forbidden, result.ErrorType);
            mockRepo.Verify(repo => repo.UpdateAsync(It.IsAny<int>(), It.IsAny<Recipe>(), CancellationToken.None), Times.Never);
        }

        [Theory]
        [InlineData(OwnerId, UserRoles.User, true)]
        [InlineData(OtherUserId, UserRoles.Admin, true)]
        [InlineData(OtherUserId, UserRoles.User, false)]
        public async Task Delete_EnforcesOwnershipOrAdminRole(int userId, string role, bool canDelete)
        {
            _currentUser.SetupGet(user => user.UserId).Returns(userId);
            _currentUser.SetupGet(user => user.Role).Returns(role);
            var mockRepo = new Mock<IRecipeRepository>();
            mockRepo.Setup(repo => repo.GetByIdAsync(1, CancellationToken.None))
                    .ReturnsAsync(new Recipe(OwnerId, "Борщ") { Id = 1 });
            mockRepo.Setup(repo => repo.DeleteAsync(1, CancellationToken.None))
                    .ReturnsAsync(true);
            var service = new RecipeService(mockRepo.Object, new Mock<IIngredientRepository>().Object, _currentUser.Object);

            var result = await service.DeleteAsync(1, CancellationToken.None);

            Assert.Equal(canDelete, result.IsSuccess);
            if (canDelete)
            {
                Assert.Null(result.ErrorType);
                mockRepo.Verify(repo => repo.DeleteAsync(1, CancellationToken.None), Times.Once);
            }
            else
            {
                Assert.Equal(ErrorType.Forbidden, result.ErrorType);
                mockRepo.Verify(repo => repo.DeleteAsync(It.IsAny<int>(), CancellationToken.None), Times.Never);
            }
        }
    }
}
