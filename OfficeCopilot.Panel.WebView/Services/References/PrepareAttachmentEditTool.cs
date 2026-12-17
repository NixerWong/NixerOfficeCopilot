using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using OfficeCopilot.Agent.Abstractions;
using OfficeCopilot.Panel.Abstractions;
using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace OfficeCopilot.Panel.WebView.Services.References
{
    internal sealed class PrepareAttachmentEditTool : IAgentTool
    {
        private const string ToolName = "attachment_prepare_edit";

        private static readonly ToolDefinition _definition = new ToolDefinition
        {
            Name = ToolName,
            DisplayName = "Prepare Office attachment for editing",
            Description = "Creates or returns a persistent editable working copy of a .docx, .xlsx or .pptx attachment identified by referenceId. Use the returned filePath with the shared path-based Office tools. The uploaded snapshot and original file are never modified.",
            InputSchemaJson = "{\"type\":\"object\",\"properties\":{\"referenceId\":{\"type\":\"string\",\"description\":\"Exact referenceId from the session attachment context.\"}},\"required\":[\"referenceId\"],\"additionalProperties\":false}",
            RiskLevel = ToolRiskLevels.Low,
            IsReadOnly = true,
            RequiresConfirmation = false,
            RequiresBackup = false,
            AffectsDocument = false,
            TimeoutSeconds = 30,
            Metadata = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                [ToolMetadataKeys.GroupName] = RuntimeToolGroups.Context
            }
        };

        public ToolDefinition Definition => _definition;

        public Task<ToolExecutionResult> ExecuteAsync(ToolExecutionContext context, ToolExecutionRequest request)
        {
            if (context == null)
            {
                return Task.FromResult(ToolExecutionResult.CreateFailure(
                    ToolName, request == null ? string.Empty : request.ToolCallId,
                    "Tool execution context is unavailable.", "attachment.context_missing"));
            }

            JObject arguments;
            try
            {
                arguments = JObject.Parse(string.IsNullOrWhiteSpace(request == null ? null : request.ArgumentsJson)
                    ? "{}"
                    : request.ArgumentsJson);
            }
            catch (JsonException ex)
            {
                return Task.FromResult(ToolExecutionResult.CreateFailure(
                    ToolName, request == null ? string.Empty : request.ToolCallId,
                    "Arguments must be a JSON object containing referenceId.", "attachment.invalid_arguments", ex.Message));
            }

            var referenceId = arguments.Value<string>("referenceId");
            if (string.IsNullOrWhiteSpace(referenceId))
            {
                return Task.FromResult(ToolExecutionResult.CreateFailure(
                    ToolName, request == null ? string.Empty : request.ToolCallId,
                    "referenceId is required.", "attachment.reference_id_required"));
            }

            var store = context.GetService<IAttachmentWorkingCopyStore>();
            if (store == null)
            {
                return Task.FromResult(ToolExecutionResult.CreateFailure(
                    ToolName, request == null ? string.Empty : request.ToolCallId,
                    "Attachment editing is unavailable in this panel.", "attachment.working_copy_unavailable"));
            }

            string path;
            string displayName;
            string errorCode;
            string errorMessage;
            if (!store.TryPrepareWorkingCopy(
                    context.ConversationId,
                    referenceId.Trim(),
                    out path,
                    out displayName,
                    out errorCode,
                    out errorMessage))
            {
                return Task.FromResult(ToolExecutionResult.CreateFailure(
                    ToolName, request == null ? string.Empty : request.ToolCallId,
                    errorMessage, string.IsNullOrWhiteSpace(errorCode) ? "attachment.working_copy_failed" : errorCode));
            }

            return Task.FromResult(ToolExecutionResult.CreateSuccess(
                ToolName,
                request == null ? string.Empty : request.ToolCallId,
                "Prepared a persistent working copy for " + displayName + ". Working copy: " + path + ". Edit this copy; the uploaded snapshot and original file remain unchanged. After editing, read the same filePath to verify the result.",
                JsonConvert.SerializeObject(new
                {
                    referenceId = referenceId.Trim(),
                    displayName,
                    filePath = path,
                    format = System.IO.Path.GetExtension(path).TrimStart('.').ToLowerInvariant(),
                    originalModified = false
                })));
        }
    }
}
