using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Services.DeviceNotificationConfig.Interface;
using Services.DeviceNotificationConfig.Models;

namespace Turbo.Controllers.DeviceNotificationConfig.Controller
{
	[ApiController]
	[Route("[controller]")]
	[Authorize]
	public class NotificationController(IDeviceNotificationConfig deviceNotificationService) : ControllerBase
	{
		[HttpGet]
		public async Task<IActionResult> GetPushNotificationDeviceData(CancellationToken ct)
		{
			var result = await deviceNotificationService.GetDeviceDataForNotification(User, ct);
			if (result.IsSuccess)
			{
				return Ok(result.Data);
			}

			return StatusCode(result.StatusCode, result.Error);
		}

		[HttpPost]
		public async Task<IActionResult> SubscribeForNotification([FromBody] DeviceNotificationDTO deviceData, CancellationToken ct)
		{
			var result = await deviceNotificationService.SubscribeDeviceForNotification(User, deviceData, ct);
			if (result.IsSuccess)
			{
				return Ok();
			}

			return StatusCode(result.StatusCode, result.Error);
		}

		[HttpPut]
		public async Task<IActionResult> ChangeNotificationStatus([FromBody] ChangeStatusRequest request, CancellationToken ct)
		{
			var result = await deviceNotificationService.ChangeDeviceNotificationStatus(User, request, ct);
			if (result.IsSuccess)
			{
				return Ok();
			}

			return StatusCode(result.StatusCode, result.Error);
		}

		[HttpDelete]
		public async Task<IActionResult> UnsubscribeFromNotification(CancellationToken ct)
		{
			var result = await deviceNotificationService.UnsubscribeDeviceFromNotification(User, ct);
			if (result.IsSuccess)
			{
				return NoContent();
			}

			return StatusCode(result.StatusCode, result.Error);
		}
	}
}
