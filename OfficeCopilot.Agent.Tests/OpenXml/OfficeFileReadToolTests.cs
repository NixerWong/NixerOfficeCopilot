using System;
using System.IO;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using OfficeCopilot.Agent.Abstractions;
using OfficeCopilot.OpenXml.Excel;
using OfficeCopilot.OpenXml.PowerPoint;
using OfficeCopilot.OpenXml.Tools;
using OfficeCopilot.OpenXml.Word;

namespace OfficeCopilot.Agent.Tests.OpenXml
{
    [TestClass]
    public sealed class OfficeFileReadToolTests
    {
        private string _root;
        private string _wordPath;
        private string _workbookPath;
        private string _presentationPath;

        [TestInitialize]
        public void Setup()
        {
            _root = Path.Combine(Path.GetTempPath(), "nixer-office-file-read-tests", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_root);
            _wordPath = CreateWordFixture();
            _workbookPath = CreateWorkbookFixture();
            _presentationPath = CreatePresentationFixture();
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
        public void ReadsDocxXlsxAndPptxFilesByPath()
        {
            var tool = new OfficeFileReadTool();

            var word = Execute(tool, _wordPath);
            Assert.IsTrue(word.Success, word.ErrorMessage);
            StringAssert.Contains(word.Content, "First section body");
            StringAssert.Contains(word.Content, "Headings: Summary; Details");
            var wordJson = JObject.Parse(word.StructuredContentJson);
            Assert.AreEqual("docx", (string)wordJson["format"]);
            Assert.IsTrue((int)wordJson["sectionCount"] >= 2);

            var workbook = Execute(tool, _workbookPath);
            Assert.IsTrue(workbook.Success, workbook.ErrorMessage);
            StringAssert.Contains(workbook.Content, "Region");
            StringAssert.Contains(workbook.Content, "Revenue");
            Assert.AreEqual("xlsx", (string)JObject.Parse(workbook.StructuredContentJson)["format"]);

            var presentation = Execute(tool, _presentationPath);
            Assert.IsTrue(presentation.Success, presentation.ErrorMessage);
            StringAssert.Contains(presentation.Content, "Quarterly Sales");
            StringAssert.Contains(presentation.Content, "North revenue reached 1250");
            Assert.AreEqual("pptx", (string)JObject.Parse(presentation.StructuredContentJson)["format"]);
        }

        [TestMethod]
        public void SectionIndex_ReadsOneSectionAcrossFormats()
        {
            var tool = new OfficeFileReadTool();

            var word = Execute(tool, _wordPath, 2);
            Assert.IsTrue(word.Success, word.ErrorMessage);
            StringAssert.Contains(word.Content, "Second section body");
            Assert.IsFalse(word.Content.Contains("First section body"));
            var wordJson = JObject.Parse(word.StructuredContentJson);
            Assert.AreEqual(2, (int)wordJson["sectionIndex"]);
            Assert.AreEqual("Details", (string)wordJson["sectionTitle"]);

            var workbook = Execute(tool, _workbookPath, 1);
            Assert.IsTrue(workbook.Success, workbook.ErrorMessage);
            StringAssert.Contains(workbook.Content, "Region");
            Assert.AreEqual("Sheet1", (string)JObject.Parse(workbook.StructuredContentJson)["sectionTitle"]);

            var presentation = Execute(tool, _presentationPath, 3);
            Assert.IsTrue(presentation.Success, presentation.ErrorMessage);
            StringAssert.Contains(presentation.Content, "Ship the release");
            Assert.IsFalse(presentation.Content.Contains("North revenue reached 1250"));
            Assert.AreEqual("Next Steps", (string)JObject.Parse(presentation.StructuredContentJson)["sectionTitle"]);
        }

        [TestMethod]
        public void SectionIndex_InvalidAndOutOfRangeReturnClearErrors()
        {
            var tool = new OfficeFileReadTool();

            var invalid = tool.ExecuteAsync(
                new ToolExecutionContext(),
                new ToolExecutionRequest
                {
                    ToolName = tool.Definition.Name,
                    ArgumentsJson = "{\"filePath\":" + JsonConvert.SerializeObject(_wordPath) + ",\"sectionIndex\":0}"
                }).GetAwaiter().GetResult();
            Assert.IsFalse(invalid.Success);
            Assert.AreEqual("office_file.read_invalid_arguments", invalid.ErrorCode);

            var missingSection = Execute(tool, _wordPath, 99);
            Assert.IsFalse(missingSection.Success);
            Assert.AreEqual("office_file.read_section_not_found", missingSection.ErrorCode);
        }

        [TestMethod]
        public void MissingUnsupportedAndCorruptFiles_ReturnClearErrors()
        {
            var tool = new OfficeFileReadTool();

            var missing = Execute(tool, Path.Combine(_root, "missing.docx"));
            Assert.IsFalse(missing.Success);
            Assert.AreEqual("office_file.read_not_found", missing.ErrorCode);

            var textPath = Path.Combine(_root, "notes.txt");
            File.WriteAllText(textPath, "not an office file");
            var unsupported = Execute(tool, textPath);
            Assert.IsFalse(unsupported.Success);
            Assert.AreEqual("office_file.unsupported_format", unsupported.ErrorCode);

            var corruptPath = Path.Combine(_root, "corrupt.docx");
            File.WriteAllText(corruptPath, "not a zip package");
            var corrupt = Execute(tool, corruptPath);
            Assert.IsFalse(corrupt.Success);
            Assert.AreEqual("office_file.read_failed", corrupt.ErrorCode);
        }

        [TestMethod]
        public void MaxCharsAndIncludeOutline_ControlOutput()
        {
            var tool = new OfficeFileReadTool();

            var full = Execute(tool, _wordPath);
            Assert.IsTrue(full.Success, full.ErrorMessage);
            StringAssert.Contains(full.Content, "Headings:");

            var noOutline = tool.ExecuteAsync(
                new ToolExecutionContext(),
                new ToolExecutionRequest
                {
                    ToolName = tool.Definition.Name,
                    ArgumentsJson = "{\"filePath\":" + JsonConvert.SerializeObject(_wordPath) + ",\"includeOutline\":false}"
                }).GetAwaiter().GetResult();
            Assert.IsTrue(noOutline.Success, noOutline.ErrorMessage);
            Assert.IsFalse(noOutline.Content.Contains("Headings:"));

            var limited = tool.ExecuteAsync(
                new ToolExecutionContext(),
                new ToolExecutionRequest
                {
                    ToolName = tool.Definition.Name,
                    ArgumentsJson = "{\"filePath\":" + JsonConvert.SerializeObject(_wordPath) + ",\"maxChars\":60}"
                }).GetAwaiter().GetResult();
            Assert.IsTrue(limited.Success, limited.ErrorMessage);
            Assert.IsTrue(limited.Content.Length <= 60, "Output length was " + limited.Content.Length);
            StringAssert.Contains(limited.Content.ToLowerInvariant(), "truncated");
            Assert.IsTrue((bool)JObject.Parse(limited.StructuredContentJson)["truncated"]);
        }

        [TestMethod]
        public void OversizedFile_ReturnsTooLarge()
        {
            var oversizedPath = Path.Combine(_root, "oversized.xlsx");
            using (var stream = new FileStream(oversizedPath, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                stream.SetLength(50L * 1024 * 1024 + 1);
            }

            var result = Execute(new OfficeFileReadTool(), oversizedPath);
            Assert.IsFalse(result.Success);
            Assert.AreEqual("office_file.read_too_large", result.ErrorCode);
        }

        private ToolExecutionResult Execute(OfficeFileReadTool tool, string filePath, int? sectionIndex = null)
        {
            var arguments = new JObject
            {
                ["filePath"] = filePath
            };
            if (sectionIndex.HasValue)
            {
                arguments["sectionIndex"] = sectionIndex.Value;
            }

            return tool.ExecuteAsync(
                new ToolExecutionContext(),
                new ToolExecutionRequest
                {
                    ToolName = tool.Definition.Name,
                    ArgumentsJson = arguments.ToString(Formatting.None)
                }).GetAwaiter().GetResult();
        }

        private string CreateWordFixture()
        {
            var path = Path.Combine(_root, "report.docx");
            WordDocumentEngine.CreateBlank(path);
            using (var engine = new WordDocumentEngine(path, true))
            {
                engine.WritePartXml(
                    "/word/document.xml",
                    "<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>"
                    + "<w:document xmlns:w=\"http://schemas.openxmlformats.org/wordprocessingml/2006/main\"><w:body>"
                    + "<w:p><w:pPr><w:pStyle w:val=\"Heading1\"/></w:pPr><w:r><w:t>Summary</w:t></w:r></w:p>"
                    + "<w:p><w:r><w:t>First section body</w:t></w:r></w:p>"
                    + "<w:p><w:pPr><w:pStyle w:val=\"Heading1\"/></w:pPr><w:r><w:t>Details</w:t></w:r></w:p>"
                    + "<w:p><w:r><w:t>Second section body</w:t></w:r></w:p>"
                    + "<w:sectPr/></w:body></w:document>");
                engine.Save();
            }
            return path;
        }

        private string CreateWorkbookFixture()
        {
            var path = Path.Combine(_root, "sales.xlsx");
            ExcelDocumentEngine.CreateBlank(path);
            using (var engine = new ExcelDocumentEngine(path, true))
            {
                engine.WriteCell("Sheet1", 1, 1, "Region");
                engine.WriteCell("Sheet1", 1, 2, "Revenue");
                engine.WriteCell("Sheet1", 2, 1, "North");
                engine.WriteCell("Sheet1", 2, 2, "1250");
                engine.Save();
            }
            return path;
        }

        private string CreatePresentationFixture()
        {
            var path = Path.Combine(_root, "quarterly.pptx");
            PowerPointDocumentEngine.CreateBlank(path);
            using (var engine = new PowerPointDocumentEngine(path, true))
            {
                engine.AddSlide("Quarterly Sales", "North revenue reached 1250 in Q1.");
                engine.AddSlide("Next Steps", "Ship the release next week.");
                engine.Save();
            }
            return path;
        }
    }
}
