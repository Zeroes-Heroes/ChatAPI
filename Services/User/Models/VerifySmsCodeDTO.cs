using Services.Utilities.Attributes;
using System.ComponentModel.DataAnnotations;

namespace Services.User.Models;

public class VerifySmsCodeDTO
{
	[Required, StringLength(50)]
	public required string Phone { get; set; }

	[Required, StringLength(100)]
	public required string DeviceId { get; set; }

	[Required, StringLength(maximumLength: 6, MinimumLength = 6), NumbersOnly]
	public required string SmsVerificationCode { get; set; }
}
