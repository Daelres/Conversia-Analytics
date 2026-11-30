using Conversia.Application.DTOs.Auth;
using Conversia.Application.Exceptions;
using Conversia.Application.Interfaces;
using Conversia.Domain.Entities;
using Conversia.Domain.Interfaces;

namespace Conversia.Application.Services;

public class AuthService : IAuthService
{
    /// <summary>
    /// The answer to a registration with an email that is already taken. It does not say that the email exists (the status, 409, still
    /// tells the cases apart: hiding it fully needs an email-verification step, a product decision not taken yet).
    /// </summary>
    public const string RegistrationRefusedMessage = "No se pudo completar el registro con esos datos. Si ya tienes una cuenta, inicia sesión.";

    private readonly ITenantRepository _tenantRepository;
    private readonly IUserRepository _userRepository;
    private readonly IPasswordHasherService _passwordHasherService;
    private readonly IJwtTokenService _jwtTokenService;
    private readonly ITenantLoginThrottle _throttle;
    private readonly AdminLoginDecoy _decoy;

    public AuthService(
        ITenantRepository tenantRepository,
        IUserRepository userRepository,
        IPasswordHasherService passwordHasherService,
        IJwtTokenService jwtTokenService,
        ITenantLoginThrottle throttle,
        AdminLoginDecoy decoy)
    {
        _tenantRepository = tenantRepository;
        _userRepository = userRepository;
        _passwordHasherService = passwordHasherService;
        _jwtTokenService = jwtTokenService;
        _throttle = throttle;
        _decoy = decoy;
    }

    public async Task<AuthResponse> RegisterTenantAsync(RegisterTenantRequest request, CancellationToken cancellationToken = default)
    {
        // Hashed before the email is looked at, so a taken email does not answer faster than a free one.
        var hashedPassword = _passwordHasherService.HashPassword(request.Password);
        if (await _userRepository.ExistsByEmailAsync(request.Email, cancellationToken))
        {
            throw new DuplicateEmailException(RegistrationRefusedMessage);
        }

        var tenant = Tenant.Create(request.TenantName);
        var user = User.Create(tenant.Id, request.Email, hashedPassword, isOwner: true);

        await _tenantRepository.AddAsync(tenant, cancellationToken);
        try
        {
            await _userRepository.AddAsync(user, cancellationToken);
        }
        catch (DuplicateEmailException)
        {
            // Lost the race on the unique index to a concurrent registration: the same answer as the pre-check.
            throw new DuplicateEmailException(RegistrationRefusedMessage);
        }

        var token = _jwtTokenService.GenerateToken(user.Id, tenant.Id, isOwner: true);

        return new AuthResponse
        {
            Token = token,
            UserId = user.Id,
            TenantId = tenant.Id,
            IsOwner = true
        };
    }

    public Task<AuthResponse> LoginAsync(LoginRequest request, CancellationToken cancellationToken = default)
        => LoginAsync(request, null, cancellationToken);

    public async Task<AuthResponse> LoginAsync(LoginRequest request, string? clientAddress, CancellationToken cancellationToken = default)
    {
        // An account that failed too often is refused before anything else is looked at, known or not: the answer is the same for every email.
        if (_throttle.RetryAfter(request.Email, clientAddress) is { } wait)
        {
            throw new LoginThrottledException(wait);
        }

        var user = await _userRepository.GetByEmailAsync(request.Email, cancellationToken);

        // An unknown email is verified against the decoy hash, so it costs one verification like a wrong password and the response time
        // does not tell the cases apart.
        var verified = _passwordHasherService.VerifyPassword(user?.PasswordHash ?? _decoy.Hash, request.Password);
        if (user is null || !verified)
        {
            _throttle.RecordFailure(request.Email, clientAddress);
            throw new InvalidCredentialsException();
        }

        _throttle.Reset(request.Email, clientAddress);

        var token = _jwtTokenService.GenerateToken(user.Id, user.TenantId, user.IsOwner);

        return new AuthResponse
        {
            Token = token,
            UserId = user.Id,
            TenantId = user.TenantId,
            IsOwner = user.IsOwner
        };
    }
}
