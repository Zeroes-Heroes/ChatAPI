using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Services.User.Interface;
using Services.User.Models;
using Services.Utilities;

namespace Turbo.Controllers.Authorization.Controller;

[ApiController]
[Route("[controller]")]
[Authorize]
public class AuthorizationController(IUserService userService) : ControllerBase
{
	[AllowAnonymous]
	[HttpPost("register")]
	public async Task<ActionResult> Register([FromBody] UserRegisterDTO payload)
	{
		if (!AnonymousRequestLimits.AllowSms(payload.Phone))
			return StatusCode(StatusCodes.Status429TooManyRequests);

		Result result = await userService.Register(payload);

		return StatusCode(result.StatusCode, result.Error);
	}

	[AllowAnonymous]
	[HttpPost("request-sms-code")]
	public async Task<ActionResult> RequestSmsCode([FromBody] RequestSmsCodeDTO code)
	{
		if (!AnonymousRequestLimits.AllowSms(code.Phone))
			return StatusCode(StatusCodes.Status429TooManyRequests);

		Result result = await userService.RequestSmsCode(code);

		return StatusCode(result.StatusCode, result.Error);
	}

	[AllowAnonymous]
	[HttpPost("verify-sms-code")]
	public async Task<ActionResult<SecretLoginCodeDTO>> VerifySmsCode([FromBody] VerifySmsCodeDTO code)
	{
		if (!AnonymousRequestLimits.AllowVerification(code.Phone))
			return StatusCode(StatusCodes.Status429TooManyRequests);

		Result<SecretLoginCodeDTO> result = await userService.VerifySmsCode(code);

		if (result.IsSuccess)
			return result.Data;

		return StatusCode(result.StatusCode, result.Error);
	}

	/// <summary>
	/// Logs in the user if the provided credentials are correct.
	/// Returns the access and refresh tokens.
	/// </summary>
	/// <param name="payload">Login credentials.</param>
	/// <returns>Access and refresh tokens.</returns>
	[AllowAnonymous]
	[HttpPost("login")]
	public async Task<ActionResult<UserLoginResponseDTO>> Login([FromBody] UserLoginDTO payload)
	{
		if (!AnonymousRequestLimits.AllowVerification(payload.Phone))
			return StatusCode(StatusCodes.Status429TooManyRequests);

		Result<UserLoginResponseDTO> result = await userService.Login(payload);

		if (result.IsSuccess)
			return result.Data;

		return StatusCode(result.StatusCode, result.Error);
	}
}
