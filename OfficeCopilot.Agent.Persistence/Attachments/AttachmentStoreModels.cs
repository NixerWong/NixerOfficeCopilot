using OfficeCopilot.Agent.Client;
using System;
using System.Collections.Generic;

namespace OfficeCopilot.Agent.Persistence.Attachments
{
    public sealed class PersistedAttachmentChunk
    {
        public PersistedAttachmentChunk()
        {
            SectionTitle = string.Empty;
            Content = string.Empty;
        }

        public int Index { get; set; }

        public int? SectionIndex { get; set; }

        public string SectionTitle { get; set; }

        public string Content { get; set; }

        public int CharacterCount { get; set; }
    }

    public sealed class PersistedAttachmentObject
    {
        public PersistedAttachmentObject()
        {
            AttachmentId = string.Empty;
            Sha256 = string.Empty;
            MediaType = string.Empty;
            FileExtension = string.Empty;
            Kind = string.Empty;
            Summary = string.Empty;
            InlineText = string.Empty;
            Chunks = new List<PersistedAttachmentChunk>();
            Metadata = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            ConverterVersion = string.Empty;
        }

        public int SchemaVersion { get; set; } = 1;

        public string AttachmentId { get; set; }

        public string Sha256 { get; set; }

        public long SizeBytes { get; set; }

        public string MediaType { get; set; }

        public string FileExtension { get; set; }

        public string Kind { get; set; }

        public string Summary { get; set; }

        public string InlineText { get; set; }

        public bool NativeInputCandidate { get; set; }

        public bool InlineTextCandidate { get; set; }

        public bool ToolFetchCandidate { get; set; }

        public bool HasSourceBlob { get; set; }

        public string ConverterVersion { get; set; }

        public IList<PersistedAttachmentChunk> Chunks { get; set; }

        public IDictionary<string, string> Metadata { get; set; }
    }

    public sealed class AttachmentWriteRequest
    {
        public AttachmentWriteRequest()
        {
            ReferenceId = string.Empty;
            SourceMessageId = string.Empty;
            DisplayName = string.Empty;
            Kind = string.Empty;
            MediaType = string.Empty;
            FileExtension = string.Empty;
            Summary = string.Empty;
            InlineText = string.Empty;
            DeliveryMode = string.Empty;
            Chunks = new List<PersistedAttachmentChunk>();
            Metadata = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        }

        public string ReferenceId { get; set; }

        public string SourceMessageId { get; set; }

        public string DisplayName { get; set; }

        public string Kind { get; set; }

        public string MediaType { get; set; }

        public string FileExtension { get; set; }

        public long? SizeBytes { get; set; }

        public string Summary { get; set; }

        public string InlineText { get; set; }

        public string DeliveryMode { get; set; }

        public bool NativeInputCandidate { get; set; }

        public bool InlineTextCandidate { get; set; }

        public bool ToolFetchCandidate { get; set; }

        public byte[] SourceBytes { get; set; }

        public IList<PersistedAttachmentChunk> Chunks { get; set; }

        public IDictionary<string, string> Metadata { get; set; }
    }

    public sealed class PersistedAttachmentIndex
    {
        public PersistedAttachmentIndex()
        {
            ConversationId = string.Empty;
            References = new List<AgentAttachmentReference>();
        }

        public int SchemaVersion { get; set; } = 1;

        public string ConversationId { get; set; }

        public IList<AgentAttachmentReference> References { get; set; }
    }
}
