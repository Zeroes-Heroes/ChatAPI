using Database.Context;
using Database.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Services.Membership;
using Services.Repositories.User.Interface;
using Services.User.Models;
using Services.Utilities;
using System.Net;

namespace Services.Repositories.User.Repository;

public class UserRepository(AppDbContext dbContext) : IUserRepository
{
	/// <summary>
	/// Adds a new user with a user device, unless the phone already has one. Registrations of the same
	/// phone wait for each other across API replicas: no database constraint keeps a phone to one user.
	/// </summary>
	public async Task<Result> TryRegister(UserRegisterDTO dto, Func<Task<Result>> sendSms)
	{
		await using IDbContextTransaction tx = await dbContext.Database.BeginTransactionAsync();
		await SyncChatIdentity.LockKeyAsync(dbContext, $"user-phone:{dto.Phone}", CancellationToken.None);

		if (await dbContext.Users.AnyAsync(u => u.Phone == dto.Phone))
			return Result.Failure("This number is already in use.");

		Result sent = await sendSms();
		if (!sent.IsSuccess)
			return sent;

		dbContext.UserDevices.Add(new UserDeviceEntity(new UserEntity(dto.Name, dto.Phone), dto.DeviceId));
		await dbContext.SaveChangesAsync();
		await tx.CommitAsync();
		return Result.Success(HttpStatusCode.Created);
	}

	public async Task<Guid> VerifyDeviceAsync(int userId, string deviceId)
	{
		await using IDbContextTransaction tx = await dbContext.Database.BeginTransactionAsync();
		await SyncChatIdentity.LockKeyAsync(dbContext, $"user-device:{userId}:{deviceId}", CancellationToken.None);
		UserDeviceEntity? device = await dbContext.UserDevices.Include(d => d.UserLoginCode)
			.Where(d => d.UserId == userId && d.DeviceId == deviceId)
			.OrderBy(d => d.Id).FirstOrDefaultAsync();
		if (device is null)
		{
			device = new UserDeviceEntity(deviceId) { UserId = userId };
			dbContext.UserDevices.Add(device);
		}

		Guid code = Guid.NewGuid();
		device.IsVerified = true;
		device.VerificationId = Guid.NewGuid();
		device.UserLoginCode ??= new(device.Id, code);
		device.UserLoginCode.SecretLoginCode = code;
		await dbContext.SaveChangesAsync();
		await tx.CommitAsync();
		return code;
	}

	public Task SaveChangesAsync() => dbContext.SaveChangesAsync();

	public Task<UserEntity?> GetUserByEmailAsNoTracking(string email) =>
		dbContext.Users.AsNoTracking().FirstOrDefaultAsync(x => x.Name == email);

	/// <summary>
	/// Returns whether or not a user with the given id exists in the database.
	/// </summary>
	/// <returns>True if the user exists or false if he doesn't.</returns>
	public Task<bool> DoesUserExist(int id) =>
		dbContext.Users.AnyAsync(u => u.Id == id);

	public Task<UserEntity?> GetUserNoTracking(string phone) =>
		dbContext.Users.AsNoTracking().FirstOrDefaultAsync(u => u.Phone == phone);

	public Task<UserDeviceEntity?> GetVerifiedDeviceAsync(UserLoginDTO dto) =>
		dbContext.UserDevices.AsNoTracking().Include(d => d.User)
			.FirstOrDefaultAsync(d => d.IsVerified && d.VerificationId != null
				&& d.DeviceId == dto.DeviceId && d.User!.Phone == dto.Phone
				&& d.UserLoginCode!.SecretLoginCode == dto.SecretLoginCode);

	public Task<UserEntity?> GetUserNoTracking(int userId) =>
		dbContext.Users.AsNoTracking().FirstOrDefaultAsync(u => u.Id == userId);

	/// <summary>
	/// Gets the users which correspond to the given ids.
	/// </summary>
	/// <param name="userIds">The user ids of the users requested.</param>
	/// <returns>Array of user entities.</returns>
	public Task<UserEntity[]> GetUsers(int[] userIds) =>
		dbContext.Users.Where(u => userIds.Contains(u.Id)).ToArrayAsync();

	public Task<string?> GetUserNameById(int userId) =>
		dbContext.Users
			.Where(u => u.Id == userId)
			.Select(u => u.Name)
			.SingleOrDefaultAsync();

	public Task<int> GetUserDeviceIdByDeviceId(string deviceId, int userId) =>
		dbContext.UserDevices
			.Where(p => p.DeviceId == deviceId && p.UserId == userId)
			.Select(p => p.Id)
			.SingleOrDefaultAsync();
}
