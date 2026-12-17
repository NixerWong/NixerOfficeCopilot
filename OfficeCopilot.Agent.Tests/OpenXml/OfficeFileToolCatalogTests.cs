using System;
using System.IO;
using System.Linq;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Newtonsoft.Json;
using OfficeCopilot.Agent.Abstractions;
using OfficeCopilot.Agent.Runtime.Turn;
using OfficeCopilot.Host.Excel.Tools;
using OfficeCopilot.Host.PowerPoint.Tools;
using OfficeCopilot.Host.Word.Tools;
using OfficeCopilot.OpenXml.Tools;
using OfficeCopilot.OpenXml.Word;

namespace OfficeCopilot.Agent.Tests.OpenXml
{
    [TestClass]
    public sealed class OfficeFileToolCatalogTests
    {
        private static readonly string[] ExpectedSharedFileToolNames =
        {
            "openxml_file_validate",
            "openxml_file_create",
            "openxml_file_merge",
            "office_file_read",
            "office_file_restore_backup",
            "excel_file_read_range",
            "excel_file_read_table",
            "excel_file_read_chart",
            "excel_file_write_range",
            "excel_file_write_table",
            "excel_file_set_formula",
            "excel_file_add_table",
            "excel_file_insert_rows",
            "excel_file_add_named_range",
            "excel_file_add_validation",
            "excel_file_add_data_bar",
            "excel_file_add_chart",
            "ppt_file_read_text",
            "ppt_file_add_slide",
            "ppt_file_add_textbox",
            "ppt_file_set_shape_text",
            "ppt_file_add_table",
            "ppt_file_add_picture",
            "ppt_file_add_notes",
            "ppt_file_set_background",
            "ppt_file_add_chart",
            "word_file_toc",
            "word_file_watermark",
            "word_file_numbering",
            "word_file_field"
        };

        private string _root;

        [TestInitialize]
        public void Setup()
        {
            _root = Path.Combine(Path.GetTempPath(), "nixer-shared-file-tools-tests", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_root);
        }

        [TestCleanup]
        public void Cleanup()
        {
            if (Directory.Exists(_root))
            {
                Directory.Delete(_root, true);
            }
        }

        [TestMethod]
        public void AllHostCatalogs_RegisterCompleteSharedFileToolSet()
        {
            AssertHostCatalog("excel", ExcelBuiltInToolCatalog.CreateAllAvailableDefinitions(), ExcelToolGroups.File);
            AssertHostCatalog("word", WordBuiltInToolCatalog.CreateAllAvailableDefinitions(), WordToolGroups.File);
            AssertHostCatalog("powerpoint", PowerPointBuiltInToolCatalog.CreateAllAvailableDefinitions(), PowerPointToolGroups.File);
        }

        [TestMethod]
        public void SharedFileTools_RespectHostDefinitionOverrides()
        {
            var options = new ExcelToolCatalogOptions();
            options.DefinitionOverrides.Add(new ToolDefinitionOverride
            {
                ToolName = "office_file_read",
                Description = "custom read description"
            });
            var tools = ExcelBuiltInToolCatalog.CreateFileTools(options);

            var readTool = tools.Single(tool => tool.Definition.Name == "office_file_read");
            Assert.AreEqual("custom read description", readTool.Definition.Description);
        }

        [TestMethod]
        public void FileReadTool_IsReadOnlyAndAllowedInPlanMode()
        {
            var definition = new OfficeFileReadTool().Definition;
            Assert.IsTrue(definition.IsReadOnly);
            Assert.IsFalse(definition.RequiresConfirmation);
            Assert.IsFalse(definition.RequiresBackup);

            var gate = new DefaultPermissionGate();
            gate.SetMode(PermissionMode.Plan);
            Assert.IsTrue(gate.CanExecute(definition.Name, definition.IsReadOnly));
            Assert.IsFalse(gate.CanExecute("word_file_toc", false));
        }

        [TestMethod]
        public void OfficeFileBackupStore_RestoresRecordedTargetAndPreservesCurrentVersion()
        {
            var targetPath = Path.Combine(_root, "book.xlsx");
            var original = new byte[] { 1, 2, 3 };
            File.WriteAllBytes(targetPath, original);
            var backupPath = OfficeFileBackupStore.CreateBackup(targetPath, "Word", "conversation-1", "message-1", "excel_file_write_range");
            CollectionAssert.AreEqual(original, File.ReadAllBytes(backupPath));
            Assert.IsTrue(OfficeFileBackupStore.IsManagedBackupPath(backupPath));
            Assert.IsFalse(OfficeFileBackupStore.IsManagedBackupPath(targetPath));

            var current = new byte[] { 7, 8, 9 };
            File.WriteAllBytes(targetPath, current);
            Assert.IsTrue(OfficeFileBackupStore.TryGetTargetPath(backupPath, out var recordedTarget, out var errorMessage), errorMessage);
            Assert.AreEqual(targetPath, recordedTarget);

            Assert.IsTrue(
                OfficeFileBackupStore.TryRestore(backupPath, out var restoredTarget, out var safetyBackupPath, out errorMessage),
                errorMessage);
            Assert.AreEqual(targetPath, restoredTarget);
            CollectionAssert.AreEqual(original, File.ReadAllBytes(targetPath));
            Assert.IsTrue(File.Exists(safetyBackupPath));
            CollectionAssert.AreEqual(current, File.ReadAllBytes(safetyBackupPath));

            File.Delete(backupPath + ".json");
            File.Delete(backupPath);
            File.Delete(safetyBackupPath + ".json");
            File.Delete(safetyBackupPath);
        }

        [TestMethod]
        public void OfficeFileBackupStore_RejectsUntrackedOrTamperedBackups()
        {
            var targetPath = Path.Combine(_root, "book.xlsx");
            File.WriteAllBytes(targetPath, new byte[] { 1, 2, 3 });
            var backupPath = OfficeFileBackupStore.CreateBackup(targetPath, "Excel", "conversation-2", "message-2", "excel_file_write_range");
            File.WriteAllBytes(backupPath, new byte[] { 4, 5, 6 });

            Assert.IsFalse(OfficeFileBackupStore.TryGetTargetPath(backupPath, out var ignoredTarget, out var errorMessage));
            StringAssert.Contains(errorMessage, "integrity");
            Assert.IsFalse(OfficeFileBackupStore.TryGetTargetPath(targetPath, out ignoredTarget, out errorMessage));

            File.Delete(backupPath + ".json");
            File.Delete(backupPath);
        }

        [TestMethod]
        public void WordFileTools_ExecuteWithExplicitPathWithoutWordHost()
        {
            var path = Path.Combine(_root, "report.docx");
            WordDocumentEngine.CreateBlank(path);
            var tool = new WordFileTocTool();

            var result = Execute(tool, "{\"filePath\":" + JsonConvert.SerializeObject(path) + "}");

            Assert.IsTrue(result.Success, result.ErrorMessage);
            StringAssert.Contains(result.Content, path);

            var missingPath = Execute(tool, "{}");
            Assert.IsFalse(missingPath.Success);
            Assert.AreEqual("word.file_toc_invalid_arguments", missingPath.ErrorCode);
        }

        [TestMethod]
        public void WordFileWriteTools_RejectFileLockedByAnotherProcess()
        {
            var path = Path.Combine(_root, "locked.docx");
            WordDocumentEngine.CreateBlank(path);
            var tool = new WordFileTocTool();

            ToolExecutionResult result;
            using (new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                result = Execute(tool, "{\"filePath\":" + JsonConvert.SerializeObject(path) + "}");
            }

            Assert.IsFalse(result.Success);
            StringAssert.Contains(result.ErrorMessage, "open in another program");
        }

        private static ToolExecutionResult Execute(IAgentTool tool, string argumentsJson)
        {
            return tool.ExecuteAsync(
                new ToolExecutionContext(),
                new ToolExecutionRequest
                {
                    ToolName = tool.Definition.Name,
                    ArgumentsJson = argumentsJson
                }).GetAwaiter().GetResult();
        }

        private static void AssertHostCatalog(string hostKind, ToolDefinition[] definitions, string expectedGroupName)
        {
            var names = definitions.Select(definition => definition.Name).ToList();
            foreach (var expected in ExpectedSharedFileToolNames)
            {
                Assert.IsTrue(names.Contains(expected), hostKind + " catalog is missing " + expected);
            }

            var shared = definitions
                .Where(definition => ExpectedSharedFileToolNames.Contains(definition.Name, StringComparer.Ordinal))
                .ToList();
            Assert.AreEqual(ExpectedSharedFileToolNames.Length, shared.Count, hostKind + " registered a shared file tool more than once");

            foreach (var definition in shared)
            {
                string groupName;
                Assert.IsTrue(ToolCatalogBuilder.TryGetGroupName(definition, out groupName), definition.Name);
                Assert.AreEqual(expectedGroupName, groupName, definition.Name);
            }
        }
    }
}
