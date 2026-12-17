using System;

namespace OfficeCopilot.Agent.Client
{
    public static class AgentAttachmentStatuses
    {
        public const string Available = "available";
        public const string Missing = "missing";
        public const string Corrupt = "corrupt";
        public const string StorageFailed = "storage_failed";
    }

    /// <summary>
    /// Durable reference to a persisted attachment snapshot. The binary/derived
    /// object lives outside the conversation JSONL and is addressed by
    /// <see cref="AttachmentId"/>; this reference only carries stable metadata.
    /// </summary>
    public sealed class AgentAttachmentReference
    {
        public AgentAttachmentReference()
        {
            AttachmentId = string.Empty;
            ReferenceId = string.Empty;
            SourceMessageId = string.Empty;
            DisplayName = string.Empty;
            Kind = string.Empty;
            MediaType = string.Empty;
            FileExtension = string.Empty;
            Sha256 = string.Empty;
            DeliveryMode = string.Empty;
            Summary = string.Empty;
            Status = string.Empty;
        }

        public string AttachmentId { get; set; }

        public string ReferenceId { get; set; }

        public string SourceMessageId { get; set; }

        public string DisplayName { get; set; }

        public string Kind { get; set; }

        public string MediaType { get; set; }

        public string FileExtension { get; set; }

        public long? SizeBytes { get; set; }

        public string Sha256 { get; set; }

        public string DeliveryMode { get; set; }

        public string Summary { get; set; }

        public string Status { get; set; }
    }
}
