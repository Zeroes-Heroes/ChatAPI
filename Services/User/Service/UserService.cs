using Database.Entities;
using Microsoft.Extensions.Options;
using Services.Repositories.User.Interface;
using Services.Token.Interface;
using Services.User.Interface;
using Services.User.Models;
using Services.Utilities;
using Services.Utilities.Attributes;
using Services.Utilities.Models;
using System.Net;
using Twilio.Exceptions;
using Twilio.Rest.Verify.V2.Service;
using static Services.Utilities.Statics.Twillio;

namespace Services.User.Service;

public class UserService(IUserRepository userRepo, ITokenService tokenService, IOptions<AppSettings> options) : IUserService
{
	private const string InvalidPhone = "The phone number is not valid.";

	private readonly AppSettings appSettings = options.Value;

	public Task<Result> Register(UserRegisterDTO dto) =>
		userRepo.TryRegister(dto, () => RequestSmsCode(new(dto.Phone, dto.DeviceId)));

	public async Task<Result> RequestSmsCode(RequestSmsCodeDTO dto)
	{
		// A user stored under a number that registration refuses keeps signing in with it.
		if (!PhoneAttribute.IsValidPhoneNumber(dto.Phone) && await userRepo.GetUserNoTracking(dto.Phone) is null)
			return Result.Failure(InvalidPhone);

		if (appSettings.ASPNETCORE_ENVIRONMENT == "Development")
			return Result.Success();

		try
		{
			VerificationResource sent = await VerificationResource.CreateAsync(appSettings.TwillioVerificationSid, dto.Phone, "sms");
			if (sent.Status != "pending")
				return Result.Failure("Failed to send sms code.");
		}
		catch (ApiException ex)
		{
			if (ex.Code == ErrorCodeTwillioLimitReached)
				return Result.Failure("You can not send more codes at the moment. Please try again later.");

			if (ex.Code == ErrorCodeTwillioWrongNumber)
				return Result.Failure("Wrong phone number.");

			return Result.Failure("Failed to send sms code.");
		}

		return Result.Success();
	}

	/// <summary>
	/// Verifies the sms code of the user, generates a secret login code and returns it.
	/// </summary>
	/// <returns>A secret login code</returns>
	public async Task<Result<SecretLoginCodeDTO>> VerifySmsCode(VerifySmsCodeDTO dto)
	{
		UserEntity? user = await userRepo.GetUserNoTracking(dto.Phone);

		if (user is null)
			return PhoneAttribute.IsValidPhoneNumber(dto.Phone)
				? Result<SecretLoginCodeDTO>.Failure("User with that phone is not found.", HttpStatusCode.NotFound)
				: Result<SecretLoginCodeDTO>.Failure(InvalidPhone);

		if (appSettings.ASPNETCORE_ENVIRONMENT != "Development")
		{
			try
			{
				VerificationCheckResource verification = await VerificationCheckResource.CreateAsync(
					appSettings.TwillioVerificationSid, dto.SmsVerificationCode, dto.Phone);
				if (verification.Status != "approved")
					return Result<SecretLoginCodeDTO>.Failure("Sms code not verified. Try again.");
			}
			catch (ApiException)
			{
				return Result<SecretLoginCodeDTO>.Failure("Failed to verify sms code.");
			}
		}

		Guid code = await userRepo.VerifyDeviceAsync(user.Id, dto.DeviceId);
		return Result<SecretLoginCodeDTO>.Success(new(code));
	}

	public async Task<Result<UserLoginResponseDTO>> Login(UserLoginDTO dto)
	{
		UserDeviceEntity? device = await userRepo.GetVerifiedDeviceAsync(dto);
		if (device is null)
			return Result<UserLoginResponseDTO>.Failure("SmsVerificationRequired", HttpStatusCode.Unauthorized);

		return Result<UserLoginResponseDTO>.Success(new(device.User!.Name,
			tokenService.GenerateTokens(device.UserId, device.DeviceId, device.VerificationId!.Value), device.UserId));
	}
}
