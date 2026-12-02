using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Configuration;
using Moq;
using RecipeBox.Common;
using RecipeBox.DTOs.User;
using RecipeBox.Models;
using RecipeBox.Repository.Interfaces;
using RecipeBox.Services;
using RecipeBox.Services.Interfaces;

namespace RecipeBox.Tests.UnitTests
{
    public class UserPasswordChangeTests
    {
        private const int UserId = 42;
        private const string OriginalHash = "original-hash";
        private const string NewHash = "new-hash";
        private readonly User _user = new("tester@example.test", UserRoles.User) { Id = UserId, PasswordHash = OriginalHash };
        private readonly Guid _sessionId = Guid.NewGuid();
        private readonly UserSession _session;
        private readonly ChangePasswordRequest _request = new()
        {
            CurrentPassword = Guid.NewGuid().ToString("N"),
            NewPassword = Guid.NewGuid().ToString("N")
        };
        private readonly Mock<IUserRepository> _repository = new();
        private readonly Mock<IPasswordHasher<User>> _hasher = new();
        private readonly Mock<IJwtTokenService> _tokens = new();
        private readonly Mock<ICurrentUserService> _currentUser = new();
        private readonly UserService _service;

        public UserPasswordChangeTests()
        {
            _session = new UserSession { Id = _sessionId, UserId = UserId, AuthVersion = 1, User = _user, RefreshTokenHash = [1] };
            _currentUser.SetupGet(user => user.IsAuthenticated).Returns(true);
            _currentUser.SetupGet(user => user.UserId).Returns(UserId);
            _currentUser.SetupGet(user => user.AuthVersion).Returns(1);
            _currentUser.SetupGet(user => user.SessionId).Returns(_sessionId);
            _repository.Setup(repo => repo.GetCurrentSessionAsync(UserId, 1, _sessionId, CancellationToken.None))
                .ReturnsAsync(_session);
            _hasher.Setup(hasher => hasher.VerifyHashedPassword(_user, OriginalHash, _request.CurrentPassword))
                .Returns(PasswordVerificationResult.Success);
            var configuration = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?> { ["Sessions:RefreshTokenIdleDays"] = "30" })
                .Build();
            _service = new UserService(_repository.Object, _hasher.Object, _tokens.Object, _currentUser.Object, configuration);
        }

        [Theory]
        [InlineData(8)]
        [InlineData(40)]
        public async Task ChangePassword_WithValidPassword_IssuesTokenForSavedVersion(int length)
        {
            _request.NewPassword = new string('n', length);
            var save = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            _hasher.Setup(hasher => hasher.HashPassword(_user, _request.NewPassword)).Returns(NewHash);
            _repository.Setup(repo => repo.TryChangePasswordAsync(_session, NewHash, It.IsAny<byte[]>(),
                It.IsAny<DateTime>(), It.IsAny<DateTime>(), CancellationToken.None))
                .Returns(save.Task);
            var expiresAt = DateTime.UtcNow.AddMinutes(5);
            _tokens.Setup(tokens => tokens.GenerateToken(It.Is<User>(user =>
                user.Id == UserId && user.AuthVersion == 2 && user.PasswordHash == NewHash), _sessionId))
                .Returns(("replacement-token", expiresAt));

            var pendingResult = _service.ChangePasswordAsync(_request, CancellationToken.None);

            Assert.False(pendingResult.IsCompleted);
            Assert.Equal(1, _user.AuthVersion);
            Assert.Equal(OriginalHash, _user.PasswordHash);
            _tokens.Verify(tokens => tokens.GenerateToken(It.IsAny<User>(), It.IsAny<Guid>()), Times.Never);
            save.SetResult(true);
            var result = await pendingResult;

            Assert.True(result.IsSuccess);
            Assert.NotNull(result.Value);
            Assert.Equal("replacement-token", result.Value.AccessToken);
            Assert.Equal(expiresAt, result.Value.ExpiresAtUtc);
            Assert.Equal(2, _user.AuthVersion);
            Assert.NotNull(result.Value.RefreshToken);
            _repository.Verify(repo => repo.TryChangePasswordAsync(_session, NewHash, It.Is<byte[]>(hash => hash.Length == 32),
                It.IsAny<DateTime>(), It.IsAny<DateTime>(), CancellationToken.None), Times.Once);
        }

        [Fact]
        public async Task ChangePassword_WithIncorrectCurrentPassword_IsRejected()
        {
            _hasher.Setup(hasher => hasher.VerifyHashedPassword(_user, OriginalHash, _request.CurrentPassword))
                .Returns(PasswordVerificationResult.Failed);

            await AssertRejectedBeforeWriteAsync(ErrorType.Unauthorized);
        }

        [Fact]
        public async Task ChangePassword_WithIdenticalPassword_IsRejected()
        {
            _request.NewPassword = _request.CurrentPassword;

            await AssertRejectedBeforeWriteAsync(ErrorType.Validation);
        }

        [Theory]
        [InlineData(0, false)]
        [InlineData(7, false)]
        [InlineData(41, false)]
        [InlineData(8, true)]
        public async Task ChangePassword_WithInvalidNewPassword_IsRejected(int length, bool whitespace)
        {
            _request.NewPassword = new string(whitespace ? ' ' : 'n', length);

            await AssertRejectedBeforeWriteAsync(ErrorType.Validation);
        }

        [Fact]
        public async Task ChangePassword_WithoutAuthentication_IsRejectedBeforeReadingUser()
        {
            _currentUser.SetupGet(user => user.IsAuthenticated).Returns(false);

            await AssertRejectedBeforeWriteAsync(ErrorType.Unauthorized);

            _repository.Verify(repo => repo.GetCurrentSessionAsync(It.IsAny<int>(), It.IsAny<int>(),
                It.IsAny<Guid>(), It.IsAny<CancellationToken>()), Times.Never);
        }

        [Fact]
        public async Task ChangePassword_WithoutCurrentSession_IsRejected()
        {
            _repository.Setup(repo => repo.GetCurrentSessionAsync(UserId, 1, _sessionId, CancellationToken.None))
                .ReturnsAsync((UserSession?)null);

            await AssertRejectedBeforeWriteAsync(ErrorType.Unauthorized);

            _hasher.Verify(hasher => hasher.VerifyHashedPassword(It.IsAny<User>(), It.IsAny<string>(), It.IsAny<string>()),
                Times.Never);
        }

        [Fact]
        public async Task ChangePassword_WhenVersionChangePreventsSaving_LeavesUserAndTokenUntouched()
        {
            _hasher.Setup(hasher => hasher.HashPassword(_user, _request.NewPassword)).Returns(NewHash);
            _repository.Setup(repo => repo.TryChangePasswordAsync(_session, NewHash, It.IsAny<byte[]>(),
                It.IsAny<DateTime>(), It.IsAny<DateTime>(), CancellationToken.None))
                .ReturnsAsync(false);

            var result = await _service.ChangePasswordAsync(_request, CancellationToken.None);

            Assert.False(result.IsSuccess);
            Assert.Equal(ErrorType.Conflict, result.ErrorType);
            Assert.Null(result.Value);
            Assert.Equal(OriginalHash, _user.PasswordHash);
            Assert.Equal(1, _user.AuthVersion);
            _tokens.Verify(tokens => tokens.GenerateToken(It.IsAny<User>(), It.IsAny<Guid>()), Times.Never);
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task Login_WhenPasswordNeedsRehash_PassesNewHashAndCurrentVersionToSessionSave(bool saved)
        {
            _repository.Setup(repo => repo.GetByEmailAsync(_user.Email, CancellationToken.None)).ReturnsAsync(_user);
            _hasher.Setup(hasher => hasher.VerifyHashedPassword(_user, OriginalHash, _request.CurrentPassword))
                .Returns(PasswordVerificationResult.SuccessRehashNeeded);
            _hasher.Setup(hasher => hasher.HashPassword(_user, _request.CurrentPassword)).Returns(NewHash);
            _repository.Setup(repo => repo.TryCreateLoginSessionAsync(
                It.Is<UserSession>(session => session.UserId == UserId && session.AuthVersion == 1),
                NewHash, CancellationToken.None)).ReturnsAsync(saved);
            _tokens.Setup(tokens => tokens.GenerateToken(_user, It.IsAny<Guid>()))
                .Returns(("login-token", DateTime.UtcNow.AddMinutes(5)));

            var result = await _service.LoginAsync(new LoginUserRequest
            {
                Email = _user.Email,
                Password = _request.CurrentPassword
            }, userAgent: null, CancellationToken.None);

            Assert.Equal(saved, result.IsSuccess);
            Assert.Equal<ErrorType?>(saved ? null : ErrorType.Unauthorized, result.ErrorType);
            Assert.Equal(saved, result.Value is not null);
            Assert.Equal(1, _user.AuthVersion);
            _repository.Verify(repo => repo.TryCreateLoginSessionAsync(
                It.Is<UserSession>(session => session.UserId == UserId && session.AuthVersion == 1),
                NewHash, CancellationToken.None), Times.Once);
        }

        private async Task AssertRejectedBeforeWriteAsync(ErrorType error)
        {
            var result = await _service.ChangePasswordAsync(_request, CancellationToken.None);

            Assert.False(result.IsSuccess);
            Assert.Equal(error, result.ErrorType);
            Assert.Null(result.Value);
            _hasher.Verify(hasher => hasher.HashPassword(It.IsAny<User>(), It.IsAny<string>()), Times.Never);
            _repository.Verify(repo => repo.TryChangePasswordAsync(It.IsAny<UserSession>(), It.IsAny<string>(),
                It.IsAny<byte[]>(), It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()), Times.Never);
            _tokens.Verify(tokens => tokens.GenerateToken(It.IsAny<User>(), It.IsAny<Guid>()), Times.Never);
        }
    }
}
