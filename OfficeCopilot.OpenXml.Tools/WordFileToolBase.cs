using System;
using OfficeCopilot.OpenXml.Core;
using OfficeCopilot.OpenXml.Word;

namespace OfficeCopilot.OpenXml.Tools
{
    /// <summary>
    /// Base for file-level Word tools. Operates on an explicit .docx path via
    /// <see cref="WordDocumentEngine"/> with no Word host dependency.
    /// </summary>
    public abstract class WordFileToolBase : OpenXmlFileToolBase
    {
        protected static WordDocumentEngine OpenEngine(string filePath, bool editable)
        {
            if (string.IsNullOrWhiteSpace(filePath))
            {
                throw new ArgumentException("A file path is required.");
            }

            DocumentEngineBootstrapper.EnsureRegistered();
            return (WordDocumentEngine)DocumentEngineRegistry.Open(filePath, editable);
        }
    }
}
