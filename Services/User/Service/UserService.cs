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

	public async Task<Result> Register(UserRegisterDTO dto)
	{
		if (!await userRepo.TryRegister(dto))
			return Result.Failure("This number is already in use.");

		RequestSmsCodeDTO smsCodeDTO = new(dto.Phone, dto.DeviceId);

		await RequestSmsCode(smsCodeDTO);

		return Result.Success(HttpStatusCode.Created);
	}

	public async Task<Result> RequestSmsCode(RequestSmsCodeDTO dto)
	{
		// A user stored under a number that registration refuses keeps signing in with it.
		if (!PhoneAttribute.IsValidPhoneNumber(dto.Phone)
			&& (!PhoneAttribute.CanBeStored(dto.Phone) || await userRepo.GetUserNoTracking(dto.Phone) is null))
			return Result.Failure(InvalidPhone);

		if (EnvironmentHelper.IsDevelopment())
			return Result.Success();

		try
		{
			await VerificationResource.CreateAsync(appSettings.TwillioVerificationSid, dto.Phone, "sms");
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
		UserEntity? user = PhoneAttribute.CanBeStored(dto.Phone)
			? await userRepo.GetUserIncludingDevicesAndLoginCode(dto.Phone)
			: null;

		if (user is null)
			return PhoneAttribute.IsValidPhoneNumber(dto.Phone)
				? Result<SecretLoginCodeDTO>.Failure("User with that phone is not found.", HttpStatusCode.NotFound)
				: Result<SecretLoginCodeDTO>.Failure(InvalidPhone);

		if (!EnvironmentHelper.IsDevelopment())
		{
			VerificationCheckResource verification =
				await VerificationCheckResource.CreateAsync(appSettings.TwillioVerificationSid, dto.SmsVerificationCode, dto.Phone);

			if (verification.Status == "canceled")
				return Result<SecretLoginCodeDTO>.Failure("Wrong sms verification code.");

			if (verification.Status == "pending")
				return Result<SecretLoginCodeDTO>.Failure("Sms code not verified. Try again.");
		}

		user.UserDevices ??= [];

		UserDeviceEntity? userDevice = user.UserDevices.FirstOrDefault(ud => ud.DeviceId == dto.DeviceId);

		// Below code is commented because if you delete the app and install it again
		// and try to login, you will not be able to because the server will return the error.

		//if (userDevice is not null && userDevice.IsVerified)
		//	return Result<SecretLoginCodeDTO>.Failure("Device is already verified", HttpStatusCode.Forbidden);

		Guid secretLoginCode = default;

		if (userDevice is null)
		{
			userDevice = new UserDeviceEntity(dto.DeviceId);
			user.UserDevices.Add(userDevice);
			UserDeviceEntity? previousDevice = user.UserDevices.FirstOrDefault(ud => ud.IsVerified);

			if (previousDevice == null)
				secretLoginCode = Guid.NewGuid();
			else
				secretLoginCode = previousDevice.UserLoginCode!.SecretLoginCode;

			await userRepo.SaveChangesAsync();
			userDevice.UserLoginCode = new(userDevice.Id, secretLoginCode);
			userDevice.IsVerified = true;
			await userRepo.SaveChangesAsync();

			return Result<SecretLoginCodeDTO>.Success(new(secretLoginCode));
		}

		if (userDevice.IsVerified)
			secretLoginCode = userDevice.UserLoginCode!.SecretLoginCode;

		if (!userDevice.IsVerified)
		{
			secretLoginCode = Guid.NewGuid();
			userDevice.UserLoginCode = new(userDevice.Id, secretLoginCode);
			userDevice.IsVerified = true;
		}

		await userRepo.SaveChangesAsync();
		return Result<SecretLoginCodeDTO>.Success(new(secretLoginCode));
	}

	/// <summary>
	/// Used to verify the users credentials. 
	/// Generates access and refresh tokens.
	/// </summary>
	/// <param name="dto">The login credentials.</param>
	/// <returns>Access, refresh tokens and the name of the user.</returns>
	public async Task<Result<UserLoginResponseDTO>> Login(UserLoginDTO dto)
	{
		UserEntity? user = PhoneAttribute.CanBeStored(dto.Phone) ? await userRepo.GetUserNoTracking(dto) : null;

		if (user is null)
			return Result<UserLoginResponseDTO>.Failure("The login credentials are invalid.", HttpStatusCode.Unauthorized);

		return Result<UserLoginResponseDTO>.Success(new(user.Name, await tokenService.GenerateTokens(user!.Id, dto.DeviceId), user.Id));
	}
}
