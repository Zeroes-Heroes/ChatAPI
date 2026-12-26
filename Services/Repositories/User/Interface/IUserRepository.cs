using Database.Entities;
using Services.Repositories.Base.Interface;
using Services.User.Models;
using Services.Utilities;

namespace Services.Repositories.User.Interface;

public interface IUserRepository : IBaseRepository
{
	Task<Result> TryRegister(UserRegisterDTO dto, Func<Task<Result>> sendSms);
	Task<UserEntity?> GetUserNoTracking(string phone);
	Task<UserEntity?> GetUserNoTracking(int userId);
	Task<Guid> VerifyDeviceAsync(int userId, string deviceId);
	Task<bool> DoesUserExist(int id);
	Task<UserDeviceEntity?> GetVerifiedDeviceAsync(UserLoginDTO loginCredentials);
	Task<UserEntity[]> GetUsers(int[] userIds);
	Task<string?> GetUserNameById(int userId);
	Task<int> GetUserDeviceIdByDeviceId(string deviceId, int userId);
}
