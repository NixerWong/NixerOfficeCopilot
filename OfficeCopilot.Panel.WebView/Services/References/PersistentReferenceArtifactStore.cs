using OfficeCopilot.Agent.Client;
using OfficeCopilot.Agent.Persistence.Attachments;
using OfficeCopilot.Panel.Abstractions;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace OfficeCopilot.Panel.WebView.Services.References
{
    internal interface IReferenceArtifactStoreWithDiagnostics
    {
        bool TryGetDetailed(
            string conversationId,
            string referenceId,
            out PreparedReference reference,
            out string errorCode,
            out string errorMessage);
    }

    internal sealed class PersistentReferenceArtifactStore :
        IReferenceArtifactStore,
        IAttachmentWorkingCopyStore,
        IReferenceArtifactStoreWithDiagnostics
    {
        private readonly Func<string> _hostApplicationNameProvider;
        private readonly Func<string> _rootDirectoryProvider;
        private readonly object _syncRoot = new object();
        private PersistentAttachmentStore _store;

        public PersistentReferenceArtifactStore(
            Func<string> hostApplicationNameProvider,
            Func<string> rootDirectoryProvider = null)
        {
            _hostApplicationNameProvider = hostApplicationNameProvider;
            _rootDirectoryProvider = rootDirectoryProvider;
        }

        public PersistentReferenceArtifactStore(PersistentAttachmentStore store)
        {
            _store = store ?? throw new ArgumentNullException(nameof(store));
        }

        public IList<AgentAttachmentReference> CommitReferences(
            string conversationId,
            string sourceMessageId,
            IEnumerable<PreparedReference> references,
            Func<PreparedReference, string> deliveryModeSelector)
        {
            var result = new List<AgentAttachmentReference>();
            if (references == null)
            {
                return result;
            }

            var store = GetStore();
            foreach (var reference in references)
            {
                if (reference == null || string.IsNullOrWhiteSpace(reference.ReferenceId))
                {
                    continue;
                }

                var deliveryMode = deliveryModeSelector == null
                    ? string.Empty
                    : (deliveryModeSelector(reference) ?? string.Empty);
                try
                {
                    var request = BuildWriteRequest(reference, sourceMessageId, deliveryMode);
                    var committed = store.CommitReference(conversationId, request);
                    result.Add(committed);
                }
                catch (Exception ex)
                {
                    PanelTrace.Write("[PersistentReferenceArtifactStore] Commit failed. ReferenceId="
                        + reference.ReferenceId + " Error=" + ex.Message);
                    result.Add(new AgentAttachmentReference
                    {
                        ReferenceId = reference.ReferenceId,
                        SourceMessageId = sourceMessageId ?? string.Empty,
                        DisplayName = reference.DisplayName ?? string.Empty,
                        Kind = reference.Kind.ToString(),
                        MediaType = reference.MimeType ?? string.Empty,
                        FileExtension = reference.FileExtension ?? string.Empty,
                        SizeBytes = reference.SizeBytes,
                        DeliveryMode = deliveryMode,
                        Summary = reference.Summary ?? string.Empty,
                        Status = AgentAttachmentStatuses.StorageFailed
                    });
                }
            }

            var committedReferences = result
                .Where(item => item != null
                    && !string.IsNullOrWhiteSpace(item.AttachmentId)
                    && string.Equals(item.Status, AgentAttachmentStatuses.Available, StringComparison.OrdinalIgnoreCase))
                .ToList();
            if (committedReferences.Count > 0)
            {
                try
                {
                    store.SaveConversationReferences(conversationId, committedReferences);
                }
                catch (Exception ex)
                {
                    PanelTrace.Write("[PersistentReferenceArtifactStore] Save conversation index failed. ConversationId="
                        + (conversationId ?? string.Empty) + " Error=" + ex.Message);
                }
            }

            return result;
        }

        public void Save(string conversationId, IEnumerable<PreparedReference> references)
        {
            CommitReferences(
                conversationId,
                string.Empty,
                references,
                reference => ReferenceDeliveryMode.ToolFetch.ToString());
        }

        public bool TryGet(string conversationId, string referenceId, out PreparedReference reference)
        {
            string errorCode;
            string errorMessage;
            return TryGetDetailed(conversationId, referenceId, out reference, out errorCode, out errorMessage);
        }

        public bool TryPrepareWorkingCopy(
            string conversationId,
            string referenceId,
            out string workingPath,
            out string displayName,
            out string errorCode,
            out string errorMessage)
        {
            workingPath = string.Empty;
            displayName = string.Empty;
            PreparedReference reference;
            if (!TryGetDetailed(conversationId, referenceId, out reference, out errorCode, out errorMessage)
                || reference == null)
            {
                return false;
            }

            if (!GetStore().TryPrepareWorkingCopy(
                    conversationId,
                    referenceId,
                    out workingPath,
                    out errorCode,
                    out errorMessage))
            {
                return false;
            }

            displayName = reference.DisplayName ?? string.Empty;
            return true;
        }

        public bool TryGetDetailed(
            string conversationId,
            string referenceId,
            out PreparedReference reference,
            out string errorCode,
            out string errorMessage)
        {
            reference = null;
            errorCode = string.Empty;
            errorMessage = string.Empty;

            AgentAttachmentReference attachmentReference;
            if (!GetStore().TryGetReference(conversationId, referenceId, out attachmentReference, out errorCode, out errorMessage))
            {
                return false;
            }

            if (attachmentReference == null || string.IsNullOrWhiteSpace(attachmentReference.AttachmentId))
            {
                errorCode = AgentAttachmentStatuses.StorageFailed;
                errorMessage = "The attachment reference has no durable object.";
                return false;
            }

            PersistedAttachmentObject persistedObject;
            if (!GetStore().TryGetObject(attachmentReference.AttachmentId, out persistedObject, out errorCode, out errorMessage))
            {
                return false;
            }

            reference = ConvertToPreparedReference(attachmentReference, persistedObject);
            return reference != null;
        }

        public IReadOnlyList<PreparedReference> GetAll(string conversationId)
        {
            var result = new List<PreparedReference>();
            var references = GetStore().GetConversationReferences(conversationId);
            foreach (var item in references)
            {
                if (item == null || string.IsNullOrWhiteSpace(item.ReferenceId))
                {
                    continue;
                }

                PreparedReference prepared;
                string errorCode;
                string errorMessage;
                if (TryGetDetailed(conversationId, item.ReferenceId, out prepared, out errorCode, out errorMessage)
                    && prepared != null)
                {
                    result.Add(prepared);
                }
            }

            return result;
        }

        private PersistentAttachmentStore GetStore()
        {
            if (_store != null)
            {
                return _store;
            }

            lock (_syncRoot)
            {
                if (_store == null)
                {
                    var hostApplicationName = _hostApplicationNameProvider == null
                        ? string.Empty
                        : _hostApplicationNameProvider() ?? string.Empty;
                    var rootDirectory = _rootDirectoryProvider == null
                        ? string.Empty
                        : _rootDirectoryProvider() ?? string.Empty;
                    _store = new PersistentAttachmentStore(rootDirectory, hostApplicationName);
                }

                return _store;
            }
        }

        private PreparedReference ConvertToPreparedReference(
            AgentAttachmentReference attachmentReference,
            PersistedAttachmentObject persistedObject)
        {
            var prepared = new PreparedReference
            {
                ReferenceId = attachmentReference.ReferenceId ?? string.Empty,
                DisplayName = !string.IsNullOrWhiteSpace(attachmentReference.DisplayName)
                    ? attachmentReference.DisplayName
                    : persistedObject.Summary,
                Kind = ParseKind(persistedObject.Kind),
                MimeType = !string.IsNullOrWhiteSpace(attachmentReference.MediaType)
                    ? attachmentReference.MediaType
                    : persistedObject.MediaType,
                FileExtension = !string.IsNullOrWhiteSpace(attachmentReference.FileExtension)
                    ? attachmentReference.FileExtension
                    : persistedObject.FileExtension,
                SizeBytes = attachmentReference.SizeBytes ?? persistedObject.SizeBytes,
                Summary = !string.IsNullOrWhiteSpace(persistedObject.Summary)
                    ? persistedObject.Summary
                    : attachmentReference.Summary,
                InlineText = persistedObject.InlineText ?? string.Empty,
                NativeInputCandidate = persistedObject.NativeInputCandidate,
                InlineTextCandidate = persistedObject.InlineTextCandidate,
                ToolFetchCandidate = persistedObject.ToolFetchCandidate,
                Chunks = new List<PreparedReferenceChunk>(),
                Metadata = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            };

            if (persistedObject.Chunks != null)
            {
                foreach (var chunk in persistedObject.Chunks)
                {
                    if (chunk == null)
                    {
                        continue;
                    }

                    prepared.Chunks.Add(new PreparedReferenceChunk
                    {
                        Index = chunk.Index,
                        SectionIndex = chunk.SectionIndex,
                        SectionTitle = chunk.SectionTitle ?? string.Empty,
                        Content = chunk.Content ?? string.Empty,
                        CharacterCount = chunk.CharacterCount
                    });
                }
            }

            if (persistedObject.Metadata != null)
            {
                foreach (var pair in persistedObject.Metadata)
                {
                    if (!string.IsNullOrWhiteSpace(pair.Key))
                    {
                        prepared.Metadata[pair.Key] = pair.Value ?? string.Empty;
                    }
                }
            }

            if (persistedObject.HasSourceBlob && !string.IsNullOrWhiteSpace(attachmentReference.AttachmentId))
            {
                var blobPath = GetStore().GetBlobPathForAttachment(attachmentReference.AttachmentId, out var exists);
                if (exists && !string.IsNullOrWhiteSpace(blobPath))
                {
                    prepared.Metadata["localPath"] = blobPath;
                    prepared.Metadata["sourceSha256"] = persistedObject.Sha256 ?? string.Empty;
                }
            }

            return prepared;
        }

        private static AttachmentWriteRequest BuildWriteRequest(
            PreparedReference reference,
            string sourceMessageId,
            string deliveryMode)
        {
            var request = new AttachmentWriteRequest
            {
                ReferenceId = reference.ReferenceId ?? string.Empty,
                SourceMessageId = sourceMessageId ?? string.Empty,
                DisplayName = reference.DisplayName ?? string.Empty,
                Kind = reference.Kind.ToString(),
                MediaType = reference.MimeType ?? string.Empty,
                FileExtension = reference.FileExtension ?? string.Empty,
                SizeBytes = reference.SizeBytes,
                Summary = reference.Summary ?? string.Empty,
                InlineText = reference.InlineText ?? string.Empty,
                NativeInputCandidate = reference.NativeInputCandidate,
                InlineTextCandidate = reference.InlineTextCandidate,
                ToolFetchCandidate = reference.ToolFetchCandidate,
                DeliveryMode = deliveryMode ?? string.Empty,
                Chunks = new List<PersistedAttachmentChunk>(),
                Metadata = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            };

            if (reference.Chunks != null)
            {
                foreach (var chunk in reference.Chunks)
                {
                    if (chunk == null)
                    {
                        continue;
                    }

                    request.Chunks.Add(new PersistedAttachmentChunk
                    {
                        Index = chunk.Index,
                        SectionIndex = chunk.SectionIndex,
                        SectionTitle = chunk.SectionTitle ?? string.Empty,
                        Content = chunk.Content ?? string.Empty,
                        CharacterCount = chunk.CharacterCount
                    });
                }
            }

            if (reference.Metadata != null)
            {
                foreach (var pair in reference.Metadata)
                {
                    if (!string.IsNullOrWhiteSpace(pair.Key))
                    {
                        request.Metadata[pair.Key] = pair.Value ?? string.Empty;
                    }
                }
            }

            string localPath;
            if (reference.Metadata != null
                && reference.Metadata.TryGetValue("localPath", out localPath)
                && !string.IsNullOrWhiteSpace(localPath)
                && File.Exists(localPath))
            {
                request.SourceBytes = File.ReadAllBytes(localPath);
            }

            return request;
        }

        private static ReferenceItemKind ParseKind(string kind)
        {
            ReferenceItemKind parsed;
            return Enum.TryParse(kind, true, out parsed) ? parsed : ReferenceItemKind.Unknown;
        }
    }
}
