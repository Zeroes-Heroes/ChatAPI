using System.ComponentModel.DataAnnotations;
using System.Text;
using System.Text.RegularExpressions;

namespace Services.Utilities.Attributes;

public class PhoneAttribute : ValidationAttribute
{
	private static readonly string pattern = @"^\+[0-9]+\z";

	protected override ValidationResult? IsValid(object? value, ValidationContext validationContext)
	{
		if (value is null)
			return new ValidationResult("The value cannot be null.");

		string phoneNumber = value.ToString()!;

		return IsValidPhoneNumber(phoneNumber)
			? ValidationResult.Success
			: new ValidationResult("The phone number is not valid.");
	}

	public static bool IsValidPhoneNumber(string phone) =>
		Regex.IsMatch(phone, pattern);

	/// <summary>False for text the database cannot hold: a lookup by it fails instead of finding nobody.</summary>
	public static bool CanBeStored(string phone) =>
		!phone.Contains('\0') && string.Equals(phone, Encoding.UTF8.GetString(Encoding.UTF8.GetBytes(phone)), StringComparison.Ordinal);
}
