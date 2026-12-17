using OfficeCopilot.Agent.Client;
using OfficeCopilot.Agent.Persistence.Jsonl;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace OfficeCopilot.Agent.Persistence.Attachments
{
    /// <summary>
    /// Content-addressed, host-scoped storage for attachment snapshots and their
    /// prepared metadata. Conversation JSONL files only reference attachment IDs;
    /// binary/text payloads live here so they survive Broker and Office restarts.
    /// </summary>
    public sealed class PersistentAttachmentStore
    {
        public const string ObjectMissingErrorCode = "attachment.object_missing";
        public const string BlobMissingErrorCode = "attachment.blob_missing";
        public const string IntegrityFailedErrorCode = "attachment.integrity_failed";
        public const string IoFailedErrorCode = "attachment.io_failed";
        public const string ReferenceNotFoundErrorCode = "attachment.reference_not_found";

        private static readonly JsonSerializerOptions JsonOptions = new JsonSerializerOptions
        {
            WriteIndented = false,
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            PropertyNameCaseInsensitive = true,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
            Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
        };

        private readonly string _attachmentsRoot;

        public PersistentAttachmentStore(string rootDirectory, string hostApplicationName)
        {
            _attachmentsRoot = ResolveAttachmentsRoot(rootDirectory, hostApplicationName);
        }

        /// <summary>For tests or tooling that already resolved the final attachments directory.</summary>
        internal PersistentAttachmentStore(string attachmentsRoot, bool explicitRoot)
        {
            if (string.IsNullOrWhiteSpace(attachmentsRoot))
            {
                throw new ArgumentException("Attachments root must be provided.", nameof(attachmentsRoot));
            }

            _attachmentsRoot = attachmentsRoot;
        }

        public string AttachmentsRootDirectory
        {
            get { return _attachmentsRoot; }
        }

        /// <summary>
        /// Creates or reopens a conversation-scoped editable copy without changing the snapshot.
        /// </summary>
        public bool TryPrepareWorkingCopy(
            string conversationId,
            string referenceId,
            out string workingPath,
            out string errorCode,
            out string errorMessage)
        {
            workingPath = string.Empty;
            errorCode = string.Empty;
            errorMessage = string.Empty;

            if (string.IsNullOrWhiteSpace(conversationId))
            {
                errorCode = ReferenceNotFoundErrorCode;
                errorMessage = "A conversationId is required to prepare an attachment.";
                return false;
            }

            AgentAttachmentReference reference;
            if (!TryGetReference(conversationId, referenceId, out reference, out errorCode, out errorMessage))
            {
                return false;
            }

            var extension = (reference.FileExtension ?? string.Empty).Trim().ToLowerInvariant();
            if (extension != ".docx" && extension != ".xlsx" && extension != ".pptx")
            {
                errorCode = "attachment.unsupported_edit_format";
                errorMessage = "Only .docx, .xlsx and .pptx attachments can be prepared for editing.";
                return false;
            }

            byte[] snapshot;
            if (!TryReadBlob(reference.AttachmentId, out snapshot, out errorCode, out errorMessage))
            {
                return false;
            }

            var conversationKey = ComputeSha256Hex(Encoding.UTF8.GetBytes(conversationId.Trim().ToUpperInvariant()));
            var workspaceKey = ComputeSha256Hex(Encoding.UTF8.GetBytes(
                conversationKey + ":" + reference.ReferenceId.Trim().ToUpperInvariant()
                + ":" + reference.AttachmentId)).Substring(0, 32);
            var directory = Path.Combine(_attachmentsRoot, "workspaces", workspaceKey);
            var path = Path.Combine(directory, "attachment" + extension);
            var marker = Path.Combine(directory, "initialized");
            string tempPath = null;
            try
            {
                Directory.CreateDirectory(directory);
                if (!File.Exists(path))
                {
                    if (File.Exists(marker))
                    {
                        errorCode = "attachment.working_copy_missing";
                        errorMessage = "The existing attachment working copy is missing.";
                        return false;
                    }

                    tempPath = Path.Combine(directory, Guid.NewGuid().ToString("N") + ".tmp");
                    using (var stream = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    {
                        stream.Write(snapshot, 0, snapshot.Length);
                        stream.Flush(true);
                    }

                    try
                    {
                        File.Move(tempPath, path);
                        tempPath = null;
                    }
                    catch (IOException)
                    {
                        if (!File.Exists(path))
                        {
                            throw;
                        }
                    }
                }

                using (new FileStream(marker, FileMode.OpenOrCreate, FileAccess.Write, FileShare.ReadWrite))
                {
                }

                workingPath = path;
                return true;
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                errorCode = IoFailedErrorCode;
                errorMessage = "The attachment working copy could not be prepared: " + ex.Message;
                return false;
            }
            finally
            {
                if (tempPath != null && File.Exists(tempPath))
                {
                    File.Delete(tempPath);
                }
            }
        }

        public static string ResolveAttachmentsRoot(string rootDirectory, string hostApplicationName)
        {
            var scope = ConversationScope.ResolveHostScope(hostApplicationName);
            var root = string.IsNullOrWhiteSpace(rootDirectory)
                ? JsonlPaths.DefaultRootDirectory
                : rootDirectory;
            return Path.Combine(root, scope, "attachments");
        }

        public AgentAttachmentReference CommitReference(string conversationId, AttachmentWriteRequest request)
        {
            if (request == null)
            {
                throw new ArgumentNullException(nameof(request));
            }

            if (string.IsNullOrWhiteSpace(request.ReferenceId))
            {
                throw new ArgumentException("ReferenceId is required.", nameof(request));
            }

            var hasSourceBlob = request.SourceBytes != null && request.SourceBytes.Length > 0;
            var sourceBytes = hasSourceBlob ? request.SourceBytes : null;
            var sha256 = hasSourceBlob
                ? ComputeSha256Hex(sourceBytes)
                : ComputeContentHashHex(request);
            var attachmentId = "sha256:" + sha256;
            var sizeBytes = hasSourceBlob
                ? sourceBytes.LongLength
                : (request.SizeBytes ?? (long)Encoding.UTF8.GetByteCount(request.InlineText ?? request.Summary ?? string.Empty));

            if (hasSourceBlob)
            {
                WriteBlobIfNeeded(sha256, sourceBytes, request.FileExtension);
            }

            var persistedObject = new PersistedAttachmentObject
            {
                SchemaVersion = 1,
                AttachmentId = attachmentId,
                Sha256 = sha256,
                SizeBytes = sizeBytes,
                MediaType = request.MediaType ?? string.Empty,
                FileExtension = request.FileExtension ?? string.Empty,
                Kind = request.Kind ?? string.Empty,
                Summary = request.Summary ?? string.Empty,
                InlineText = request.InlineText ?? string.Empty,
                NativeInputCandidate = request.NativeInputCandidate,
                InlineTextCandidate = request.InlineTextCandidate,
                ToolFetchCandidate = request.ToolFetchCandidate,
                HasSourceBlob = hasSourceBlob,
                ConverterVersion = "1",
                Chunks = CloneChunks(request.Chunks),
                Metadata = SanitizeMetadata(request.Metadata)
            };

            WriteObjectIfMissing(persistedObject);

            return new AgentAttachmentReference
            {
                AttachmentId = attachmentId,
                ReferenceId = request.ReferenceId.Trim(),
                SourceMessageId = request.SourceMessageId ?? string.Empty,
                DisplayName = request.DisplayName ?? string.Empty,
                Kind = request.Kind ?? string.Empty,
                MediaType = request.MediaType ?? string.Empty,
                FileExtension = request.FileExtension ?? string.Empty,
                SizeBytes = sizeBytes,
                Sha256 = sha256,
                DeliveryMode = request.DeliveryMode ?? string.Empty,
                Summary = request.Summary ?? string.Empty,
                Status = AgentAttachmentStatuses.Available
            };
        }

        public void SaveConversationReferences(string conversationId, IEnumerable<AgentAttachmentReference> references)
        {
            var normalizedConversationId = NormalizeConversationId(conversationId);
            var index = LoadIndexOrCreate(normalizedConversationId);
            var updated = index.References == null
                ? new List<AgentAttachmentReference>()
                : index.References.ToList();

            if (references != null)
            {
                foreach (var reference in references)
                {
                    if (reference == null || string.IsNullOrWhiteSpace(reference.ReferenceId))
                    {
                        continue;
                    }

                    var existingIndex = updated.FindIndex(item => item != null
                        && string.Equals(item.ReferenceId, reference.ReferenceId, StringComparison.OrdinalIgnoreCase));
                    var clone = CloneReference(reference);
                    if (existingIndex >= 0)
                    {
                        updated[existingIndex] = clone;
                    }
                    else
                    {
                        updated.Add(clone);
                    }
                }
            }

            index.ConversationId = normalizedConversationId;
            index.References = updated;
            WriteIndex(index);
        }

        public bool TryGetReference(
            string conversationId,
            string referenceId,
            out AgentAttachmentReference reference,
            out string errorCode,
            out string errorMessage)
        {
            reference = null;
            errorCode = string.Empty;
            errorMessage = string.Empty;

            if (string.IsNullOrWhiteSpace(referenceId))
            {
                errorCode = ReferenceNotFoundErrorCode;
                errorMessage = "referenceId is required.";
                return false;
            }

            PersistedAttachmentIndex index;
            if (!TryLoadIndex(NormalizeConversationId(conversationId), out index, out errorCode, out errorMessage))
            {
                return false;
            }

            reference = index == null || index.References == null
                ? null
                : index.References.FirstOrDefault(item => item != null
                    && string.Equals(item.ReferenceId, referenceId.Trim(), StringComparison.OrdinalIgnoreCase));
            if (reference == null)
            {
                errorCode = ReferenceNotFoundErrorCode;
                errorMessage = "No attachment with that referenceId is available in the current conversation.";
                return false;
            }

            return true;
        }

        public IReadOnlyList<AgentAttachmentReference> GetConversationReferences(string conversationId)
        {
            PersistedAttachmentIndex index;
            string errorCode;
            string errorMessage;
            if (!TryLoadIndex(NormalizeConversationId(conversationId), out index, out errorCode, out errorMessage)
                || index == null
                || index.References == null)
            {
                return new List<AgentAttachmentReference>();
            }

            return index.References.Where(item => item != null).Select(CloneReference).ToList();
        }

        public bool TryGetObject(
            string attachmentId,
            out PersistedAttachmentObject attachmentObject,
            out string errorCode,
            out string errorMessage)
        {
            attachmentObject = null;
            errorCode = string.Empty;
            errorMessage = string.Empty;

            if (string.IsNullOrWhiteSpace(attachmentId))
            {
                errorCode = ObjectMissingErrorCode;
                errorMessage = "attachmentId is required.";
                return false;
            }

            var path = GetObjectPath(attachmentId);
            if (!File.Exists(path))
            {
                errorCode = ObjectMissingErrorCode;
                errorMessage = "Attachment object is missing: " + attachmentId.Trim();
                return false;
            }

            try
            {
                var json = File.ReadAllText(path, Encoding.UTF8);
                attachmentObject = JsonSerializer.Deserialize<PersistedAttachmentObject>(json, JsonOptions);
                if (attachmentObject == null
                    || string.IsNullOrWhiteSpace(attachmentObject.AttachmentId)
                    || string.IsNullOrWhiteSpace(attachmentObject.Sha256))
                {
                    errorCode = IntegrityFailedErrorCode;
                    errorMessage = "Attachment object metadata is incomplete: " + attachmentId.Trim();
                    attachmentObject = null;
                    return false;
                }

                return true;
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                errorCode = IoFailedErrorCode;
                errorMessage = "Attachment object could not be read: " + ex.Message;
                return false;
            }
            catch (JsonException ex)
            {
                errorCode = IntegrityFailedErrorCode;
                errorMessage = "Attachment object is corrupt: " + ex.Message;
                return false;
            }
        }

        public bool TryReadBlob(
            string attachmentId,
            out byte[] bytes,
            out string errorCode,
            out string errorMessage)
        {
            bytes = null;
            PersistedAttachmentObject attachmentObject;
            if (!TryGetObject(attachmentId, out attachmentObject, out errorCode, out errorMessage))
            {
                return false;
            }

            return TryReadBlob(attachmentObject, out bytes, out errorCode, out errorMessage);
        }

        public bool TryReadBlob(
            PersistedAttachmentObject attachmentObject,
            out byte[] bytes,
            out string errorCode,
            out string errorMessage)
        {
            bytes = null;
            errorCode = string.Empty;
            errorMessage = string.Empty;

            if (attachmentObject == null)
            {
                errorCode = ObjectMissingErrorCode;
                errorMessage = "Attachment object is unavailable.";
                return false;
            }

            if (!attachmentObject.HasSourceBlob)
            {
                errorCode = BlobMissingErrorCode;
                errorMessage = "Attachment has no binary source snapshot.";
                return false;
            }

            var blobPath = GetBlobPath(attachmentObject.Sha256, attachmentObject.FileExtension);
            if (!File.Exists(blobPath))
            {
                errorCode = BlobMissingErrorCode;
                errorMessage = "Attachment data object is missing: " + attachmentObject.AttachmentId;
                return false;
            }

            try
            {
                var data = File.ReadAllBytes(blobPath);
                if (attachmentObject.SizeBytes > 0 && data.LongLength != attachmentObject.SizeBytes)
                {
                    errorCode = IntegrityFailedErrorCode;
                    errorMessage = "Attachment data size does not match its reference.";
                    return false;
                }

                var actualHash = ComputeSha256Hex(data);
                if (!string.Equals(actualHash, attachmentObject.Sha256, StringComparison.OrdinalIgnoreCase))
                {
                    errorCode = IntegrityFailedErrorCode;
                    errorMessage = "Attachment data integrity check failed.";
                    return false;
                }

                bytes = data;
                return true;
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                errorCode = IoFailedErrorCode;
                errorMessage = "Attachment data could not be read: " + ex.Message;
                return false;
            }
        }

        public string GetBlobPathForAttachment(string attachmentId, out bool exists)
        {
            exists = false;
            PersistedAttachmentObject attachmentObject;
            string errorCode;
            string errorMessage;
            if (!TryGetObject(attachmentId, out attachmentObject, out errorCode, out errorMessage)
                || attachmentObject == null
                || !attachmentObject.HasSourceBlob)
            {
                return string.Empty;
            }

            var path = GetBlobPath(attachmentObject.Sha256, attachmentObject.FileExtension);
            exists = File.Exists(path);
            return path;
        }

        private bool TryLoadIndex(
            string conversationId,
            out PersistedAttachmentIndex index,
            out string errorCode,
            out string errorMessage)
        {
            index = null;
            errorCode = string.Empty;
            errorMessage = string.Empty;

            var path = GetConversationIndexPath(conversationId);
            if (!File.Exists(path))
            {
                index = new PersistedAttachmentIndex { ConversationId = conversationId };
                return true;
            }

            try
            {
                var json = File.ReadAllText(path, Encoding.UTF8);
                index = JsonSerializer.Deserialize<PersistedAttachmentIndex>(json, JsonOptions)
                    ?? new PersistedAttachmentIndex { ConversationId = conversationId };
                if (index.References == null)
                {
                    index.References = new List<AgentAttachmentReference>();
                }

                return true;
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                errorCode = IoFailedErrorCode;
                errorMessage = "Attachment index could not be read: " + ex.Message;
                return false;
            }
            catch (JsonException ex)
            {
                errorCode = IntegrityFailedErrorCode;
                errorMessage = "Attachment index is corrupt: " + ex.Message;
                return false;
            }
        }

        private PersistedAttachmentIndex LoadIndexOrCreate(string conversationId)
        {
            PersistedAttachmentIndex index;
            string errorCode;
            string errorMessage;
            if (!TryLoadIndex(conversationId, out index, out errorCode, out errorMessage) || index == null)
            {
                return new PersistedAttachmentIndex { ConversationId = conversationId };
            }

            return index;
        }

        private void WriteIndex(PersistedAttachmentIndex index)
        {
            var path = GetConversationIndexPath(index.ConversationId);
            var json = JsonSerializer.Serialize(index, JsonOptions);
            WriteFileAtomically(path, Encoding.UTF8.GetBytes(json));
        }

        private void WriteObjectIfMissing(PersistedAttachmentObject attachmentObject)
        {
            var path = GetObjectPath(attachmentObject.AttachmentId);
            if (File.Exists(path))
            {
                return;
            }

            var json = JsonSerializer.Serialize(attachmentObject, JsonOptions);
            WriteFileAtomically(path, Encoding.UTF8.GetBytes(json));
        }

        private void WriteBlobIfNeeded(string sha256, byte[] bytes, string fileExtension)
        {
            var path = GetBlobPath(sha256, fileExtension);
            if (File.Exists(path))
            {
                try
                {
                    var existing = File.ReadAllBytes(path);
                    if (existing.LongLength == bytes.LongLength
                        && string.Equals(ComputeSha256Hex(existing), sha256, StringComparison.OrdinalIgnoreCase))
                    {
                        return;
                    }
                }
                catch (IOException)
                {
                    // Fall through and rewrite atomically.
                }
                catch (UnauthorizedAccessException)
                {
                    // Fall through and rewrite atomically.
                }
            }

            WriteFileAtomically(path, bytes);
        }

        private static void WriteFileAtomically(string path, byte[] bytes)
        {
            var directory = Path.GetDirectoryName(path);
            if (!string.IsNullOrWhiteSpace(directory))
            {
                Directory.CreateDirectory(directory);
            }

            var tempPath = path + ".tmp-" + Guid.NewGuid().ToString("N");
            File.WriteAllBytes(tempPath, bytes);
            try
            {
                if (File.Exists(path))
                {
                    File.Replace(tempPath, path, null);
                }
                else
                {
                    File.Move(tempPath, path);
                }
            }
            catch
            {
                try
                {
                    if (File.Exists(tempPath))
                    {
                        File.Delete(tempPath);
                    }
                }
                catch
                {
                }

                throw;
            }
        }

        private string GetObjectPath(string attachmentId)
        {
            return Path.Combine(_attachmentsRoot, "objects", EncodeFileName(attachmentId) + ".json");
        }

        private string GetBlobPath(string sha256, string fileExtension)
        {
            var safeExtension = NormalizeSafeExtension(fileExtension);
            return Path.Combine(_attachmentsRoot, "blobs", EncodeFileName(sha256) + safeExtension);
        }

        private static string NormalizeSafeExtension(string fileExtension)
        {
            var extension = (fileExtension ?? string.Empty).Trim().ToLowerInvariant();
            if (extension.Length == 0)
            {
                return ".bin";
            }

            if (!extension.StartsWith(".", StringComparison.Ordinal))
            {
                extension = "." + extension;
            }

            var builder = new StringBuilder(extension.Length);
            foreach (var ch in extension)
            {
                if (char.IsLetterOrDigit(ch) || ch == '.')
                {
                    builder.Append(ch);
                }
            }

            var safe = builder.ToString();
            return safe.Length <= 1 ? ".bin" : safe;
        }

        private string GetConversationIndexPath(string conversationId)
        {
            return Path.Combine(_attachmentsRoot, "conversations", EncodeFileName(conversationId) + ".json");
        }

        private static string NormalizeConversationId(string conversationId)
        {
            return string.IsNullOrWhiteSpace(conversationId) ? "default" : conversationId.Trim();
        }

        private static string EncodeFileName(string value)
        {
            var safe = string.IsNullOrWhiteSpace(value) ? "unnamed" : value.Trim();
            foreach (var invalid in Path.GetInvalidFileNameChars())
            {
                safe = safe.Replace(invalid, '_');
            }

            return safe;
        }

        private static string ComputeContentHashHex(AttachmentWriteRequest request)
        {
            var builder = new StringBuilder();
            builder.Append(request.Summary ?? string.Empty).Append('\n');
            builder.Append(request.InlineText ?? string.Empty).Append('\n');
            if (request.Chunks != null)
            {
                foreach (var chunk in request.Chunks)
                {
                    if (chunk == null)
                    {
                        continue;
                    }

                    builder.Append(chunk.Index).Append(':').Append(chunk.Content ?? string.Empty).Append('\n');
                }
            }

            return ComputeSha256Hex(Encoding.UTF8.GetBytes(builder.ToString()));
        }

        private static string ComputeSha256Hex(byte[] bytes)
        {
            using (var sha = SHA256.Create())
            {
                var hash = sha.ComputeHash(bytes ?? new byte[0]);
                var builder = new StringBuilder(hash.Length * 2);
                foreach (var b in hash)
                {
                    builder.Append(b.ToString("x2"));
                }

                return builder.ToString();
            }
        }

        private static IList<PersistedAttachmentChunk> CloneChunks(IList<PersistedAttachmentChunk> chunks)
        {
            var result = new List<PersistedAttachmentChunk>();
            if (chunks == null)
            {
                return result;
            }

            foreach (var chunk in chunks)
            {
                if (chunk == null)
                {
                    continue;
                }

                result.Add(new PersistedAttachmentChunk
                {
                    Index = chunk.Index,
                    SectionIndex = chunk.SectionIndex,
                    SectionTitle = chunk.SectionTitle ?? string.Empty,
                    Content = chunk.Content ?? string.Empty,
                    CharacterCount = chunk.CharacterCount
                });
            }

            return result;
        }

        private static IDictionary<string, string> SanitizeMetadata(IDictionary<string, string> metadata)
        {
            var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (metadata == null || metadata.Count == 0)
            {
                return result;
            }

            foreach (var pair in metadata)
            {
                if (string.IsNullOrWhiteSpace(pair.Key))
                {
                    continue;
                }

                if (pair.Key.IndexOf("path", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    continue;
                }

                var value = pair.Value ?? string.Empty;
                if (LooksLikeAbsolutePath(value))
                {
                    continue;
                }

                result[pair.Key] = value;
            }

            return result;
        }

        private static bool LooksLikeAbsolutePath(string value)
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                return false;
            }

            try
            {
                return Path.IsPathRooted(value.Trim());
            }
            catch
            {
                return true;
            }
        }

        private static AgentAttachmentReference CloneReference(AgentAttachmentReference source)
        {
            if (source == null)
            {
                return null;
            }

            return new AgentAttachmentReference
            {
                AttachmentId = source.AttachmentId ?? string.Empty,
                ReferenceId = source.ReferenceId ?? string.Empty,
                SourceMessageId = source.SourceMessageId ?? string.Empty,
                DisplayName = source.DisplayName ?? string.Empty,
                Kind = source.Kind ?? string.Empty,
                MediaType = source.MediaType ?? string.Empty,
                FileExtension = source.FileExtension ?? string.Empty,
                SizeBytes = source.SizeBytes,
                Sha256 = source.Sha256 ?? string.Empty,
                DeliveryMode = source.DeliveryMode ?? string.Empty,
                Summary = source.Summary ?? string.Empty,
                Status = source.Status ?? string.Empty
            };
        }
    }
}
