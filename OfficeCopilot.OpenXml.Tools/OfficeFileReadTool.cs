using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using OfficeCopilot.Agent.Abstractions;
using OfficeCopilot.Documents.Markdown;

namespace OfficeCopilot.OpenXml.Tools
{
    /// <summary>
    /// Reads any supported Office file by path as Markdown using the same
    /// parser as the attachment pipeline. Read-only and host independent.
    /// </summary>
    public sealed class OfficeFileReadTool : OpenXmlFileToolBase
    {
        private const int DefaultMaxChars = 200000;
        private const int MaxAllowedChars = 200000;

        private static readonly ToolDefinition _definition = new ToolDefinition
        {
            Name = "office_file_read",
            DisplayName = "Read Office File",
            Description = "Reads a .docx/.xlsx/.pptx (or legacy .doc/.xls/.ppt) file by path as Markdown using the same parser as attachments, returning an outline and sections. Use sectionIndex (1-based) to read one Word chapter section, Excel worksheet or PowerPoint slide. The file does not need to be open in Office. For uploaded attachments use get_reference_content instead.",
            SourceKind = ToolSourceKind.BuiltIn,
            SourceName = "OpenXml",
            IsReadOnly = true,
            RequiresConfirmation = false,
            RequiresBackup = false,
            AffectsDocument = false,
            RiskLevel = "low",
            TimeoutSeconds = 90,
            InputSchemaJson = "{\"type\":\"object\",\"properties\":{\"filePath\":{\"type\":\"string\",\"description\":\"Path to the .docx/.xlsx/.pptx (or legacy .doc/.xls/.ppt) file.\"},\"sectionIndex\":{\"type\":\"integer\",\"minimum\":1,\"description\":\"Optional 1-based section index (Word chapter section, Excel worksheet, PowerPoint slide).\"},\"maxChars\":{\"type\":\"integer\",\"minimum\":1,\"description\":\"Maximum output characters. Default 200000.\"},\"includeOutline\":{\"type\":\"boolean\",\"description\":\"Include the document outline. Default true.\"}},\"required\":[\"filePath\"],\"additionalProperties\":false}"
        };

        public override ToolDefinition Definition => _definition;

        public override Task<ToolExecutionResult> ExecuteAsync(ToolExecutionContext context, ToolExecutionRequest request)
        {
            try
            {
                var args = ParseArguments(request);
                var filePath = ReadString(args, "filePath", null);
                if (string.IsNullOrWhiteSpace(filePath))
                {
                    return Task.FromResult(Fail(request, "filePath is required.", "office_file.read_invalid_arguments"));
                }

                int? sectionIndex;
                string errorCode;
                string errorMessage;
                if (!TryReadSectionIndex(args, out sectionIndex, out errorCode, out errorMessage))
                {
                    return Task.FromResult(Fail(request, errorMessage, errorCode));
                }

                var maxChars = DefaultMaxChars;
                var maxCharsToken = args["maxChars"];
                if (maxCharsToken != null && maxCharsToken.Type != JTokenType.Null)
                {
                    if (maxCharsToken.Type != JTokenType.Integer)
                    {
                        return Task.FromResult(Fail(request, "maxChars must be a positive integer.", "office_file.read_invalid_arguments"));
                    }

                    var requested = maxCharsToken.Value<long>();
                    if (requested < 1)
                    {
                        return Task.FromResult(Fail(request, "maxChars must be a positive integer.", "office_file.read_invalid_arguments"));
                    }

                    maxChars = requested > MaxAllowedChars ? MaxAllowedChars : (int)requested;
                }

                var includeOutline = ReadBool(args, "includeOutline", true);

                if (!File.Exists(filePath))
                {
                    return Task.FromResult(Fail(request, "File not found: " + filePath, "office_file.read_not_found"));
                }

                var options = new MarkdownConversionOptions
                {
                    MaxTotalChars = sectionIndex.HasValue ? DefaultMaxChars : maxChars
                };

                if (options.MaxFileBytes > 0 && new FileInfo(filePath).Length > options.MaxFileBytes)
                {
                    return Task.FromResult(Fail(
                        request,
                        "The file exceeds the configured file-size limit: " + filePath,
                        "office_file.read_too_large"));
                }

                var service = new DocumentMarkdownService(options);
                var document = service.Convert(filePath, context == null ? CancellationToken.None : context.CancellationToken);
                if (document == null)
                {
                    return Task.FromResult(Fail(request, "The document could not be read.", "office_file.read_failed"));
                }

                MarkdownSection selectedSection = null;
                if (sectionIndex.HasValue)
                {
                    selectedSection = document.Sections.FirstOrDefault(
                        section => section != null && section.Index == sectionIndex.Value);
                    if (selectedSection == null)
                    {
                        var available = document.Sections.Count == 0
                            ? "none"
                            : string.Join(", ", document.Sections.Where(s => s != null).Select(s => s.Index));
                        return Task.FromResult(Fail(
                            request,
                            "sectionIndex " + sectionIndex.Value + " was not found. Available sections: " + available + ".",
                            "office_file.read_section_not_found"));
                    }
                }

                var content = BuildContent(document, selectedSection, includeOutline);
                bool clipped;
                content = FitContent(content, maxChars, document.Truncated, out clipped);
                var truncated = document.Truncated || clipped;

                var format = string.IsNullOrWhiteSpace(document.SourceFormat)
                    ? Path.GetExtension(filePath).TrimStart('.').ToLowerInvariant()
                    : document.SourceFormat;

                return Task.FromResult(Success(
                    request,
                    content,
                    JsonConvert.SerializeObject(new
                    {
                        filePath,
                        format,
                        sectionCount = document.Sections.Count,
                        sectionIndex = selectedSection == null ? (int?)null : selectedSection.Index,
                        sectionTitle = selectedSection == null ? null : selectedSection.Title,
                        truncated,
                        warnings = document.Warnings
                    })));
            }
            catch (FileNotFoundException ex)
            {
                return Task.FromResult(Fail(request, ex.Message, "office_file.read_not_found"));
            }
            catch (DirectoryNotFoundException ex)
            {
                return Task.FromResult(Fail(request, ex.Message, "office_file.read_not_found"));
            }
            catch (NotSupportedException ex)
            {
                return Task.FromResult(Fail(request, ex.Message, "office_file.unsupported_format"));
            }
            catch (InvalidDataException ex) when (IsSizeLimit(ex))
            {
                return Task.FromResult(Fail(request, ex.Message, "office_file.read_too_large"));
            }
            catch (Exception ex)
            {
                return Task.FromResult(Fail(request, ex.Message, "office_file.read_failed"));
            }
        }

        private static bool TryReadSectionIndex(
            JObject args,
            out int? sectionIndex,
            out string errorCode,
            out string errorMessage)
        {
            sectionIndex = null;
            errorCode = null;
            errorMessage = null;
            var token = args == null ? null : args["sectionIndex"];
            if (token == null || token.Type == JTokenType.Null)
            {
                return true;
            }

            if (token.Type != JTokenType.Integer)
            {
                errorCode = "office_file.read_invalid_arguments";
                errorMessage = "sectionIndex must be a positive integer.";
                return false;
            }

            var value = token.Value<long>();
            if (value < 1 || value > int.MaxValue)
            {
                errorCode = "office_file.read_invalid_arguments";
                errorMessage = "sectionIndex must be a positive integer.";
                return false;
            }

            sectionIndex = (int)value;
            return true;
        }

        private static string BuildContent(MarkdownDocument document, MarkdownSection selectedSection, bool includeOutline)
        {
            var builder = new StringBuilder();
            if (includeOutline && !string.IsNullOrWhiteSpace(document.Outline))
            {
                builder.AppendLine(document.Outline.Trim());
                builder.AppendLine();
            }

            if (selectedSection != null)
            {
                if (!string.IsNullOrWhiteSpace(selectedSection.Markdown))
                {
                    builder.AppendLine(selectedSection.Markdown.Trim());
                    builder.AppendLine();
                }
                else if (!string.IsNullOrWhiteSpace(selectedSection.Title))
                {
                    builder.AppendLine("## " + selectedSection.Title.Trim());
                    builder.AppendLine();
                }
            }
            else
            {
                foreach (var section in document.Sections)
                {
                    if (section == null || string.IsNullOrWhiteSpace(section.Markdown))
                    {
                        continue;
                    }

                    builder.AppendLine(section.Markdown.Trim());
                    builder.AppendLine();
                }
            }

            foreach (var warning in document.Warnings)
            {
                if (!string.IsNullOrWhiteSpace(warning))
                {
                    builder.AppendLine("> Note: " + warning.Trim());
                }
            }

            return builder.ToString().Trim();
        }

        private static string FitContent(string content, int maxChars, bool documentTruncated, out bool clipped)
        {
            clipped = false;
            content = content ?? string.Empty;

            if (documentTruncated)
            {
                const string documentNotice = "\n\n[Content truncated at the configured character limit.]";
                if (content.Length + documentNotice.Length <= maxChars)
                {
                    return content + documentNotice;
                }
            }
            else if (content.Length <= maxChars)
            {
                return content;
            }

            clipped = true;
            const string clipNotice = "\n\n[Content truncated at maxChars.]";
            if (maxChars <= clipNotice.Length)
            {
                return content.Substring(0, Math.Min(content.Length, maxChars));
            }

            var allowed = maxChars - clipNotice.Length;
            return content.Substring(0, Math.Min(content.Length, allowed)).TrimEnd() + clipNotice;
        }

        private static bool IsSizeLimit(InvalidDataException ex)
        {
            var message = ex == null ? null : ex.Message;
            if (string.IsNullOrWhiteSpace(message))
            {
                return false;
            }

            return message.IndexOf("size limit", StringComparison.OrdinalIgnoreCase) >= 0
                || message.IndexOf("size-limit", StringComparison.OrdinalIgnoreCase) >= 0;
        }
    }
}
