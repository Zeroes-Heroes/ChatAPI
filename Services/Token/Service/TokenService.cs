using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using Services.Token.Interface;
using Services.Token.Models;
using Services.Utilities.Models;
using Services.Sessions;
using System.Security.Claims;
using System.Text;
using Services.Extensions;

namespace Services.Token.Service;

public class TokenService(IOptions<AppSettings> appSettings) : ITokenService
{
	private const int AccessTokenTTL = 45;
	private const int RefreshTokenTTL = 60;

	private readonly AppSettings appSettings = appSettings.Value;

	public TokensDTO GenerateTokens(int userId, string deviceId, Guid verificationId)
	{
		DateTime now = DateTime.UtcNow;
		JsonWebTokenHandler handler = new();
		string CreateToken(int minutes) => handler.CreateToken(new SecurityTokenDescriptor
		{
			Subject = new ClaimsIdentity([
				new Claim(ClaimTypes.NameIdentifier, userId.ToString()),
				new Claim(CustomClaimTypes.DeviceId, deviceId),
				new Claim(SessionClaimTypes.VerificationId, verificationId.ToString()),
				new Claim(SessionClaimTypes.TokenPurpose, SessionClaimTypes.BootstrapPurpose),
			]),
			Expires = now.AddMinutes(minutes),
			Issuer = appSettings.TokenIssuer,
			Audience = appSettings.TokenAudience,
			SigningCredentials = GetSigningCredentials()
		});

		return new TokensDTO(CreateToken(AccessTokenTTL), CreateToken(RefreshTokenTTL));
	}

	private SigningCredentials GetSigningCredentials() =>
		new(new SymmetricSecurityKey(Encoding.UTF8.GetBytes(appSettings.TokenSigningKey)),
			SecurityAlgorithms.HmacSha512Signature);
}
