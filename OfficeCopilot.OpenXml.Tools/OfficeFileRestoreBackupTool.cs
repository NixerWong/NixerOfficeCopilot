using System;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using OfficeCopilot.Agent.Abstractions;

namespace OfficeCopilot.OpenXml.Tools
{
    public sealed class OfficeFileRestoreBackupTool : OpenXmlFileToolBase
    {
        private static readonly ToolDefinition _definition = new ToolDefinition
        {
            Name = "office_file_restore_backup",
            DisplayName = "Restore Office File Backup",
            Description = "Restores a verified Office file backup created by the shared file tools to its recorded original target. If the current target exists, it is backed up before restoration.",
            SourceKind = ToolSourceKind.BuiltIn,
            SourceName = "OpenXml",
            IsReadOnly = false,
            RequiresConfirmation = true,
            RequiresBackup = true,
            AffectsDocument = true,
            RiskLevel = ToolRiskLevels.High,
            MaxWriteEffect = ToolWriteEffectLevels.Modify,
            TimeoutSeconds = 120,
            InputSchemaJson = "{\"type\":\"object\",\"properties\":{\"backupPath\":{\"type\":\"string\",\"description\":\"Path returned by a previous Office file write backup.\"}},\"required\":[\"backupPath\"],\"additionalProperties\":false}"
        };

        public override ToolDefinition Definition => _definition;

        public override Task<ToolExecutionResult> ExecuteAsync(ToolExecutionContext context, ToolExecutionRequest request)
        {
            try
            {
                var args = ParseArguments(request);
                var backupPath = ReadString(args, "backupPath", null);
                string targetPath;
                string safetyBackupPath;
                string errorMessage;
                if (!OfficeFileBackupStore.TryRestore(backupPath, out targetPath, out safetyBackupPath, out errorMessage))
                {
                    return Task.FromResult(Fail(request, errorMessage, "office_file.restore_failed"));
                }

                var content = "Restored the recorded target from backup: " + targetPath;
                if (!string.IsNullOrWhiteSpace(safetyBackupPath))
                {
                    content += Environment.NewLine + "Pre-restore backup: " + safetyBackupPath;
                }

                return Task.FromResult(Success(
                    request,
                    content,
                    JsonConvert.SerializeObject(new { targetPath, backupPath, safetyBackupPath })));
            }
            catch (Exception ex)
            {
                return Task.FromResult(Fail(request, ex.Message, "office_file.restore_failed"));
            }
        }
    }
}
