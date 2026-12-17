using WhatsAppSalesAutomation.Domain.Common;
using WhatsAppSalesAutomation.Domain.Enums;

namespace WhatsAppSalesAutomation.Domain.Entities.Platform;

/// <summary>One message of a <see cref="PlatformConversation"/>: sent by a platform admin from the platform number, or received on it.</summary>
public class PlatformConversationMessage : BaseEntity
{
    public Guid ConversationId { get; set; }

    public PlatformConversation? Conversation { get; set; }

    public MessageDirection Direction { get; set; }

    /// <summary>What was said. For a template send, the template's text with its values filled in.</summary>
    public string? Body { get; set; }

    /// <summary>Meta's message type for an inbound message ("text", "image", ...).</summary>
    public string MessageType { get; set; } = "text";

    /// <summary>The Meta template name, when this went out as a template.</summary>
    public string? TemplateName { get; set; }

    public MessageStatus Status { get; set; } = MessageStatus.Queued;

    /// <summary>Meta's wamid - how status webhooks and redelivered inbound messages are matched.</summary>
    public string? WhatsAppMessageId { get; set; }

    public string? ErrorMessage { get; set; }

    /// <summary>The platform admin who sent it (outbound only).</summary>
    public Guid? SentByUserId { get; set; }

    public string? SentByEmail { get; set; }

    /// <summary>When it was sent or received, by Meta's clock for an inbound message.</summary>
    public DateTime SentAtUtc { get; set; }

    /// <summary>True for a "send a test message" button press (tenant WhatsApp Settings, platform WhatsApp page, notice template test). Kept for
    /// Delivery Tracking only: never shown in the admin chat and never counted as a conversation message.</summary>
    public bool IsTest { get; set; }

    /// <summary>Where a test message was sent from, in words for the admin (for example "Tenant test (WhatsApp Settings)").</summary>
    public string? TestSource { get; set; }

    /// <summary>The tenant a test message belongs to. Kept on the message itself because the chat number it went to may be linked to another tenant.</summary>
    public Guid? TestTenantId { get; set; }

    /// <summary>When WhatsApp reported the message reached the phone (outbound only; empty for messages sent before this was recorded).</summary>
    public DateTime? DeliveredAtUtc { get; set; }

    /// <summary>When WhatsApp reported the message was read (outbound only).</summary>
    public DateTime? ReadAtUtc { get; set; }

    /// <summary>When WhatsApp reported the message could not be delivered (outbound only).</summary>
    public DateTime? FailedAtUtc { get; set; }
}
