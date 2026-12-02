using Microsoft.AspNetCore.Identity;
using RecipeBox.Common;
using RecipeBox.DTOs;
using RecipeBox.DTOs.Recipe;
using RecipeBox.DTOs.RecipeIngredients;
using RecipeBox.DTOs.User;
using RecipeBox.Models;
using RecipeBox.Repository.Interfaces;
using RecipeBox.Services.Interfaces;

namespace RecipeBox.Services
{
    public class UserService: IUserService
    {
        private readonly IUserRepository _repository;
        private readonly IJwtTokenService _jwtTokenService;
        private readonly IPasswordHasher<User> _passwordHasher;
        private readonly ICurrentUserService _currentUserService;
        private readonly IConfiguration _configuration;

        public UserService(IUserRepository userRepository,  
                            IPasswordHasher<User> passwordHasher,
                            IJwtTokenService jwtTokenService,
                            ICurrentUserService currentUserService,
                            IConfiguration configuration)
        {
            _repository = userRepository;
            _passwordHasher = passwordHasher;
            _jwtTokenService = jwtTokenService;
            _currentUserService = currentUserService;
            _configuration = configuration;
        }

        private UserResponse BuildUserResponse(User user)
        {
            UserResponse response = new();
            response.Id = user.Id;
            response.Email = user.Email;
            response.Role = user.Role;
            response.IsBlocked = user.IsBlocked;
            response.CreatedAtUtc = user.CreatedAtUtc;
      
            return response;
        }

        public async Task<Result<PagedResult<UserResponse>>> GetAllAsync(CancellationToken cancellationToken, int page, int pageSize, string? email)
        {
            if (page <= 0)
            {
                return Result<PagedResult<UserResponse>>.Failure(
                    ErrorType.Validation,
                    "Page must be greater than 0.");
            }

            if (pageSize <= 0 || pageSize > 100)
            {
                return Result<PagedResult<UserResponse>>.Failure(
                    ErrorType.Validation,
                    "Page size must be between 1 and 100.");
            }

            if (!string.IsNullOrWhiteSpace(email))
            {
                email = email.Trim();
            }

            List<UserResponse> userRes = new List<UserResponse>();
            var pagedUsers = await _repository.GetAllAsync(cancellationToken, page, pageSize, email);

            foreach (User user in pagedUsers.Items)
            {
                userRes.Add(BuildUserResponse(user));
            }
            var userResPaged = new PagedResult<UserResponse>()
            {
                Items = userRes,
                Page = pagedUsers.Page,
                PageSize = pagedUsers.PageSize,
                TotalCount = pagedUsers.TotalCount
            };

            return Result<PagedResult<UserResponse>>.Success(userResPaged);
        }
        public async Task<Result<UserResponse>> GetByIdAsync(int id, CancellationToken cancellationToken)
        {
            if (id <= 0)
                return Result<UserResponse>.Failure(ErrorType.Validation,
                                                      $"Id must be greater than 0.");
            var res = await _repository.GetByIdAsync(id, cancellationToken);
            if (res == null)
                return Result<UserResponse>.Failure(ErrorType.NotFound,
                                                      $"User with id {id} not found.");
            return Result<UserResponse>.Success(BuildUserResponse(res));
        }

        private bool ValidateEmailPassLength(string email, string pass)
        {
            return email.Length <= Constraints.UserEmailMaxLength && HasValidPasswordLength(pass);
        }

        private static bool HasValidPasswordLength(string password)
        {
            return password.Length is >= Constraints.UserPasswordMinLength and <= Constraints.UserPasswordMaxLength;
        }

        public async Task<Result<UserResponse>> RegisterUserAsync(CreateUserRequest user, CancellationToken cancellationToken)
        {
            if (string.IsNullOrWhiteSpace(user.Email) || string.IsNullOrWhiteSpace(user.Password))
            {
                return Result<UserResponse>.Failure(ErrorType.Validation,
                               "Email and Password must not be empty.");
            }
            var email = user.Email.Trim();

            if (!ValidateEmailPassLength(email, user.Password))
            {
                return Result<UserResponse>.Failure(ErrorType.Validation,
                               "One or more parameters are too long or too short.");
            }

            var duplicate = await _repository.GetByEmailAsync(email, cancellationToken);
            if (duplicate != null)
            {
                return Result<UserResponse>.Failure(ErrorType.Conflict,
                               "Email already exists.");
            }

            User newUser = new User(email, UserRoles.User);
            var passwordHash = _passwordHasher.HashPassword(newUser, user.Password);
            newUser.PasswordHash = passwordHash;

            return Result<UserResponse>.Success(BuildUserResponse(await _repository.CreateAsync(newUser, cancellationToken)));

        }

        private LoginUserResponse BuildTokenResponse(User user, Guid sessionId, string refreshToken, DateTime refreshExpiresAtUtc)
        {
            var (jwtToken, expiresAtUtc) = _jwtTokenService.GenerateToken(user, sessionId);
            return new LoginUserResponse()
            {
                AccessToken = jwtToken,
                Email = user.Email,
                ExpiresAtUtc = expiresAtUtc,
                Role = user.Role,
                RefreshToken = refreshToken,
                RefreshTokenExpiresAtUtc = refreshExpiresAtUtc
            };
        }

        private int GetRefreshTokenIdleDays()
        {
            var idleDays = _configuration.GetValue<int>("Sessions:RefreshTokenIdleDays");
            if (idleDays <= 0)
                throw new InvalidOperationException("Sessions:RefreshTokenIdleDays must be greater than zero.");
            return idleDays;
        }

        public async Task<Result<LoginUserResponse>> LoginAsync(LoginUserRequest loginUserRequest, string? userAgent,
            CancellationToken cancellationToken)
        {
            if (string.IsNullOrWhiteSpace(loginUserRequest.Email) || string.IsNullOrWhiteSpace(loginUserRequest.Password))
            {
                return Result<LoginUserResponse>.Failure(ErrorType.Validation,
                               "Email and Password must not be empty.");
            }

            var email = loginUserRequest.Email.Trim();
            if (!ValidateEmailPassLength(email, loginUserRequest.Password))
            {
                return Result<LoginUserResponse>.Failure(ErrorType.Validation,
                               "One or more parameters are too long or too short.");
            }
            var user = await _repository.GetByEmailAsync(email, cancellationToken);
            if (user == null || user.IsBlocked)
                return Result<LoginUserResponse>.Failure(ErrorType.Unauthorized,
                                                      $"Invalid email or password.");


            var verificationResult = _passwordHasher.VerifyHashedPassword(user, 
                                                                            user.PasswordHash, 
                                                                            loginUserRequest.Password);
            if (verificationResult == PasswordVerificationResult.Failed)
                return Result<LoginUserResponse>.Failure(ErrorType.Unauthorized,
                                                      $"Invalid email or password.");
            var upgradedPasswordHash = verificationResult == PasswordVerificationResult.SuccessRehashNeeded
                ? _passwordHasher.HashPassword(user, loginUserRequest.Password)
                : null;

            var idleDays = GetRefreshTokenIdleDays();
            var createdAt = DateTime.UtcNow;
            var (refreshToken, refreshTokenHash) = RefreshTokenGenerator.Generate();
            var session = new UserSession
            {
                Id = Guid.NewGuid(),
                UserId = user.Id,
                RefreshTokenHash = refreshTokenHash,
                AuthVersion = user.AuthVersion,
                CreatedAt = createdAt,
                LastRefreshedAt = createdAt,
                ExpiresAt = createdAt.AddDays(idleDays),
                UserAgent = string.IsNullOrWhiteSpace(userAgent)
                    ? null
                    : userAgent[..Math.Min(userAgent.Length, Constraints.UserAgentMaxLength)]
            };

            var response = BuildTokenResponse(user, session.Id, refreshToken, session.ExpiresAt);
            if (!await _repository.TryCreateLoginSessionAsync(session, upgradedPasswordHash, cancellationToken))
                return Result<LoginUserResponse>.Failure(ErrorType.Unauthorized, "Invalid email or password.");

            return Result<LoginUserResponse>.Success(response);
        }

        public async Task<Result<LoginUserResponse>> RefreshAsync(string? refreshToken, CancellationToken cancellationToken)
        {
            if (refreshToken is null || !RefreshTokenGenerator.IsValidFormat(refreshToken))
                return InvalidRefreshToken();

            var tokenHash = RefreshTokenGenerator.Hash(refreshToken);
            var session = await _repository.GetActiveSessionByRefreshTokenHashAsync(tokenHash, cancellationToken);
            if (session is null)
                return InvalidRefreshToken();

            var (newRefreshToken, newTokenHash) = RefreshTokenGenerator.Generate();
            var refreshedAt = DateTime.UtcNow;
            var expiresAt = refreshedAt.AddDays(GetRefreshTokenIdleDays());
            if (!await _repository.TryRotateRefreshTokenAsync(session, newTokenHash, refreshedAt, expiresAt, cancellationToken))
                return InvalidRefreshToken();

            return Result<LoginUserResponse>.Success(BuildTokenResponse(session.User, session.Id, newRefreshToken, expiresAt));
        }

        private static Result<LoginUserResponse> InvalidRefreshToken()
        {
            return Result<LoginUserResponse>.Failure(ErrorType.Unauthorized, "Invalid refresh token.");
        }

        private (int UserId, int AuthVersion, Guid SessionId)? GetSessionIdentity()
        {
            if (!_currentUserService.IsAuthenticated ||
                _currentUserService.UserId is not int userId ||
                _currentUserService.AuthVersion is not int authVersion ||
                _currentUserService.SessionId is not Guid sessionId)
                return null;

            return (userId, authVersion, sessionId);
        }

        public async Task<Result> LogoutAsync(CancellationToken cancellationToken)
        {
            if (GetSessionIdentity() is not { } current)
                return Result.Failure(ErrorType.Unauthorized, "Invalid current user.");

            await _repository.RevokeSessionAsync(current.UserId, current.SessionId, cancellationToken);
            return Result.Success();
        }

        public async Task<Result> LogoutOthersAsync(CancellationToken cancellationToken)
        {
            if (GetSessionIdentity() is not { } current)
                return Result.Failure(ErrorType.Unauthorized, "Invalid current user.");

            await _repository.RevokeOtherSessionsAsync(current.UserId, current.AuthVersion, current.SessionId, cancellationToken);
            return Result.Success();
        }

        public async Task<Result<List<UserSessionResponse>>> GetSessionsAsync(CancellationToken cancellationToken)
        {
            if (GetSessionIdentity() is not { } current)
                return Result<List<UserSessionResponse>>.Failure(ErrorType.Unauthorized, "Invalid current user.");

            var sessions = await _repository.ListActiveSessionsAsync(current.UserId, current.AuthVersion,
                current.SessionId, cancellationToken);
            return Result<List<UserSessionResponse>>.Success(sessions);
        }

        public async Task<Result> RevokeSessionAsync(Guid sessionId, CancellationToken cancellationToken)
        {
            if (GetSessionIdentity() is not { } current)
                return Result.Failure(ErrorType.Unauthorized, "Invalid current user.");

            return await _repository.RevokeSessionAsync(current.UserId, sessionId, cancellationToken)
                ? Result.Success()
                : Result.Failure(ErrorType.NotFound, "Session not found.");
        }

        public async Task<Result> DeleteAsync(int id, CancellationToken cancellationToken)
        {
            if (id <= 0)
                return Result.Failure(ErrorType.Validation,
                                                      $"Id must be greater than 0.");
            return await _repository.DeleteAsync(id, cancellationToken) ?
                   Result.Success() :
                   Result.Failure(ErrorType.NotFound,
                                  $"User with id <{id}> was not found.");
        }
        public async Task<Result<UserResponse>> GetByEmailAsync(string email, CancellationToken cancellationToken)
        {
            if (string.IsNullOrWhiteSpace(email))
                return Result<UserResponse>.Failure
                                                (ErrorType.Validation,
                                                "Email must not be empty.");

            email = email.Trim();
            var userByEmail = await _repository.GetByEmailAsync(email, cancellationToken);

            if (userByEmail == null)
                return Result<UserResponse>.Failure(ErrorType.NotFound,
                                                      $"User with email {email} not found.");

            var userRes = BuildUserResponse(userByEmail);

            return Result<UserResponse>.Success(userRes);
        }

        public async Task<Result> UpdateEmailAsync(int id, UpdateEmailUserRequest user, CancellationToken cancellationToken)
        {
            return Result.Failure(ErrorType.NotFound,
                               "Not implemented yet.");
        }
        public async Task<Result<LoginUserResponse>> ChangePasswordAsync(ChangePasswordRequest request,
            CancellationToken cancellationToken)
        {
            if (GetSessionIdentity() is not { } current)
                return Result<LoginUserResponse>.Failure(ErrorType.Unauthorized, "Invalid current user.");

            var session = await _repository.GetCurrentSessionAsync(current.UserId, current.AuthVersion,
                current.SessionId, cancellationToken);
            if (session is null)
                return Result<LoginUserResponse>.Failure(ErrorType.Unauthorized, "Invalid current user.");

            var user = session.User;
            if (string.IsNullOrWhiteSpace(request.CurrentPassword) ||
                request.CurrentPassword.Length > Constraints.UserPasswordMaxLength ||
                _passwordHasher.VerifyHashedPassword(user, user.PasswordHash, request.CurrentPassword) == PasswordVerificationResult.Failed)
            {
                return Result<LoginUserResponse>.Failure(ErrorType.Unauthorized, "Invalid current password.");
            }

            if (string.IsNullOrWhiteSpace(request.NewPassword) || !HasValidPasswordLength(request.NewPassword))
            {
                return Result<LoginUserResponse>.Failure(ErrorType.Validation,
                    $"New password must contain between {Constraints.UserPasswordMinLength} and {Constraints.UserPasswordMaxLength} characters and cannot be blank.");
            }

            if (string.Equals(request.CurrentPassword, request.NewPassword, StringComparison.Ordinal))
                return Result<LoginUserResponse>.Failure(ErrorType.Validation, "New password must differ from the current password.");

            var passwordHash = _passwordHasher.HashPassword(user, request.NewPassword);
            var (refreshToken, refreshTokenHash) = RefreshTokenGenerator.Generate();
            var refreshedAt = DateTime.UtcNow;
            var expiresAt = refreshedAt.AddDays(GetRefreshTokenIdleDays());
            if (!await _repository.TryChangePasswordAsync(session, passwordHash, refreshTokenHash, refreshedAt,
                expiresAt, cancellationToken))
            {
                return Result<LoginUserResponse>.Failure(ErrorType.Conflict, "Account or session changed while updating the password.");
            }

            user.ApplyPasswordChange(passwordHash);
            return Result<LoginUserResponse>.Success(BuildTokenResponse(user, current.SessionId, refreshToken, expiresAt));
        }

        public async Task<Result> ChangeRoleAsync(int id, string newRole, CancellationToken cancellationToken)
        {
            if (newRole is not (UserRoles.User or UserRoles.Admin))
            {
                return await _repository.GetByIdAsync(id, cancellationToken) is null
                    ? Result.Failure(ErrorType.NotFound, $"User with id {id} not found.")
                    : Result.Failure(ErrorType.Validation, "Role does not exist.");
            }

            return await _repository.UpdateRoleAsync(id, newRole, cancellationToken)
                ? Result.Success()
                : Result.Failure(ErrorType.NotFound, $"User with id {id} not found.");
        }

        public async Task<Result> ChangeBlockStatusAsync(int id, bool isBlocked, CancellationToken cancellationToken)
        {
            return await _repository.UpdateBlockStatusAsync(id, isBlocked, cancellationToken)
                ? Result.Success()
                : Result.Failure(ErrorType.NotFound, $"User with id {id} not found.");
        }
    }
}
