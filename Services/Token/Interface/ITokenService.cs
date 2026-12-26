using Services.Token.Models;

namespace Services.Token.Interface;

public interface ITokenService
{
	TokensDTO GenerateTokens(int userId, string deviceId, Guid verificationId);
}
