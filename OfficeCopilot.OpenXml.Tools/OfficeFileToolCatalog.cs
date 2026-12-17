using OfficeCopilot.Agent.Abstractions;

namespace OfficeCopilot.OpenXml.Tools
{
    /// <summary>
    /// Creates the complete shared set of path-based Office file tools.
    /// Every host registers this same set inside its own file group so any
    /// Copilot can read, validate, create, merge and edit docx/xlsx/pptx files.
    /// </summary>
    public static class OfficeFileToolCatalog
    {
        public static IAgentTool[] CreateTools()
        {
            return new IAgentTool[]
            {
                new OpenXmlFileValidateTool(),
                new OpenXmlFileCreateTool(),
                new OpenXmlFileMergeTool(),
                new OfficeFileReadTool(),
                new OfficeFileRestoreBackupTool(),
                new ExcelFileReadRangeTool(),
                new ExcelFileReadTableTool(),
                new ExcelFileReadChartTool(),
                new ExcelFileWriteRangeTool(),
                new ExcelFileWriteTableTool(),
                new ExcelFileSetFormulaTool(),
                new ExcelFileAddTableTool(),
                new ExcelFileInsertRowsTool(),
                new ExcelFileAddNamedRangeTool(),
                new ExcelFileAddValidationTool(),
                new ExcelFileAddDataBarTool(),
                new ExcelFileAddChartTool(),
                new PowerPointFileReadTextTool(),
                new PowerPointFileAddSlideTool(),
                new PowerPointFileAddTextBoxTool(),
                new PowerPointFileSetShapeTextTool(),
                new PowerPointFileAddTableTool(),
                new PowerPointFileAddPictureTool(),
                new PowerPointFileAddNotesTool(),
                new PowerPointFileSetBackgroundTool(),
                new PowerPointFileAddChartTool(),
                new WordFileTocTool(),
                new WordFileWatermarkTool(),
                new WordFileNumberingTool(),
                new WordFileFieldTool()
            };
        }
    }
}
