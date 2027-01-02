namespace Services.Hubs.Models;

public class NewMessageCreatedEvent
{
	public NewMessageCreatedEvent(int id, int chatId, int tempId, DateTime createdAt, int recipientCount = 0)
	{
		Id = id;
		ChatId = chatId;
		TempId = tempId;
		CreatedAt = createdAt;
		RecipientCount = recipientCount;
	}

	public NewMessageCreatedEvent()
	{

	}

	public int Id { get; set; }
	public int ChatId { get; set; }
	public int TempId { get; set; }
	public DateTime CreatedAt { get; set; }

	public int RecipientCount { get; set; }
}
