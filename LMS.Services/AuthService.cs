using AutoMapper;
using Domain.Models.Configurations;
using Domain.Models.Entities;
using Domain.Models.Exceptions;
using LMS.Shared.DTOs.AuthDtos;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;
using Service.Contracts;
using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;

namespace LMS.Services;

public class AuthService : IAuthService
{
    private readonly IMapper mapper;
    private readonly UserManager<ApplicationUser> userManager;
    private readonly RoleManager<IdentityRole> roleManager;
    private readonly JwtSettings jwtSettings;
    private ApplicationUser? user;

    public AuthService(
        IMapper mapper,
        UserManager<ApplicationUser> userManager,
        RoleManager<IdentityRole> roleManager,
        IOptions<JwtSettings> jwtSettings
        )
    {
        this.mapper = mapper;
        this.userManager = userManager;
        this.roleManager = roleManager;
        this.jwtSettings = jwtSettings.Value;
    }

    public async Task<TokenDto> CreateTokenAsync(bool addTime)
    {
        SigningCredentials signing = GetSigningCredentials();
        IEnumerable<Claim> claims = await GetClaimsAsync();
        JwtSecurityToken token = GenerateToken(signing, claims);

        ArgumentNullException.ThrowIfNull(user);
        user.RefreshToken = GenerateRefreshToken();

        if (addTime)
            user.RefreshTokenExpireTime = DateTime.UtcNow.AddDays(3);

        var res = await userManager.UpdateAsync(user);
        if (!res.Succeeded)
            throw new InvalidOperationException(string.Join("\n", res.Errors.Select(e => e.Description)));

        var jwt = new JwtSecurityTokenHandler().WriteToken(token);
        return new TokenDto(jwt, user.RefreshToken!);
    }

    private string? GenerateRefreshToken()
    {
        var randomNumber = new byte[32];
        using var rng = RandomNumberGenerator.Create();
        rng.GetBytes(randomNumber);
        return Convert.ToBase64String(randomNumber);
    }

    private JwtSecurityToken GenerateToken(SigningCredentials signing, IEnumerable<Claim> claims)
    {
        var token = new JwtSecurityToken(
                                    issuer: jwtSettings.Issuer,
                                    audience: jwtSettings.Audience,
                                    claims: claims,
                                    expires: DateTime.UtcNow.AddMinutes(Convert.ToDouble(jwtSettings.Expires)),
                                    signingCredentials: signing);

        return token;
    }

    private async Task<IEnumerable<Claim>> GetClaimsAsync()
    {
        ArgumentNullException.ThrowIfNull(user);

        var claims = new List<Claim>()
        {
            new Claim(ClaimTypes.Name, user.UserName!),
            new Claim(ClaimTypes.NameIdentifier, user.Id.ToString()),
            
            //Add more claims here if needed
            //new Claim("FavoriteColor", "Blue") 
        };

        var roles = await userManager.GetRolesAsync(user);
        foreach (var role in roles)
        {
            claims.Add(new Claim(ClaimTypes.Role, role));
        }

        return claims;
    }

    private SigningCredentials GetSigningCredentials()
    {
        var key = Encoding.UTF8.GetBytes(jwtSettings.SecretKey);
        var secret = new SymmetricSecurityKey(key);

        return new SigningCredentials(secret, SecurityAlgorithms.HmacSha256);
    }

    public async Task<IdentityResult> RegisterUserAsync(UserRegistrationDto userRegistrationDto)
    {
        ArgumentNullException.ThrowIfNull(userRegistrationDto);

        const string defaultSelfRegisterRole = "Student";

        if (!string.IsNullOrWhiteSpace(userRegistrationDto.Role) &&
            !string.Equals(userRegistrationDto.Role, defaultSelfRegisterRole, StringComparison.OrdinalIgnoreCase))
        {
            return IdentityResult.Failed(new IdentityError
            {
                Code = "ForbiddenRole",
                Description = "Self-registration is only permitted for the Student role."
            });
        }

        if (!await roleManager.RoleExistsAsync(defaultSelfRegisterRole))
            return IdentityResult.Failed(new IdentityError { Description = "Role does not exist" });

        var user = mapper.Map<ApplicationUser>(userRegistrationDto);
        var result = await userManager.CreateAsync(user, userRegistrationDto.Password);

        if (!result.Succeeded) return result;

        result = await userManager.AddToRoleAsync(user, defaultSelfRegisterRole);

        return result;
    }

    public async Task<bool> ValidateUserAsync(UserAuthDto userDto)
    {
        ArgumentNullException.ThrowIfNull(userDto);

        if (string.IsNullOrWhiteSpace(userDto.Email) || string.IsNullOrEmpty(userDto.Password))
            return false;

        user = await userManager.FindByEmailAsync(userDto.Email);
        if (user is null)
            return false;

        if (userManager.SupportsUserLockout && await userManager.IsLockedOutAsync(user))
            return false;

        var passwordValid = await userManager.CheckPasswordAsync(user, userDto.Password);
        if (!passwordValid)
        {
            if (userManager.SupportsUserLockout)
                await userManager.AccessFailedAsync(user);

            return false;
        }

        if (userManager.SupportsUserLockout)
            await userManager.ResetAccessFailedCountAsync(user);

        var roles = await userManager.GetRolesAsync(user);
        return roles.Count > 0;
    }

    public async Task<TokenDto> RefreshTokenAsync(TokenDto token)
    {
        ArgumentNullException.ThrowIfNull(token);

        if (string.IsNullOrWhiteSpace(token.AccessToken) || string.IsNullOrWhiteSpace(token.RefreshToken))
            throw new TokenValidationException();

        ClaimsPrincipal principal = GetPrincipalFromExpiredToken(token.AccessToken);
        var userId = principal.FindFirstValue(ClaimTypes.NameIdentifier);
        ApplicationUser? user = !string.IsNullOrWhiteSpace(userId)
            ? await userManager.FindByIdAsync(userId)
            : (!string.IsNullOrWhiteSpace(principal.Identity?.Name)
                ? await userManager.FindByNameAsync(principal.Identity.Name)
                : null);

        if (user == null ||
            string.IsNullOrEmpty(user.RefreshToken) ||
            user.RefreshTokenExpireTime <= DateTime.UtcNow ||
            (userManager.SupportsUserLockout && await userManager.IsLockedOutAsync(user)) ||
            !FixedTimeEquals(user.RefreshToken, token.RefreshToken))
        {
            throw new TokenValidationException();
        }

        var roles = await userManager.GetRolesAsync(user);
        if (roles.Count == 0)
            throw new TokenValidationException();

        this.user = user;

        return await CreateTokenAsync(addTime: false);
    }

    private static bool FixedTimeEquals(string expected, string actual)
    {
        var expectedBytes = Encoding.UTF8.GetBytes(expected);
        var actualBytes = Encoding.UTF8.GetBytes(actual);
        return CryptographicOperations.FixedTimeEquals(expectedBytes, actualBytes);
    }

    private ClaimsPrincipal GetPrincipalFromExpiredToken(string accessToken)
    {
        var tokenValidationParameters = new TokenValidationParameters
        {
            ValidateIssuer = true,
            ValidateAudience = true,
            ValidateLifetime = false,
            ValidateIssuerSigningKey = true,
            ValidIssuer = jwtSettings.Issuer,
            ValidAudience = jwtSettings.Audience,
            IssuerSigningKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(jwtSettings.SecretKey))
        };

        var tokenHandler = new JwtSecurityTokenHandler();

        ClaimsPrincipal principal = tokenHandler.ValidateToken(accessToken, tokenValidationParameters, out SecurityToken securityToken);

        if (securityToken is not JwtSecurityToken jwtSecurityToken || !jwtSecurityToken.Header.Alg.Equals(SecurityAlgorithms.HmacSha256, StringComparison.InvariantCultureIgnoreCase))
        {
            throw new SecurityTokenException("Invalid token");
        }

        return principal;
    }
}
