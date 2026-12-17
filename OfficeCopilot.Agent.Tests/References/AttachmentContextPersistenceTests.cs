using Microsoft.VisualStudio.TestTools.UnitTesting;
using OfficeCopilot.Agent.Abstractions;
using OfficeCopilot.Agent.Client;
using OfficeCopilot.Agent.Persistence;
using OfficeCopilot.Agent.Persistence.Attachments;
using OfficeCopilot.Agent.Persistence.Jsonl;
using OfficeCopilot.Agent.Runtime;
using OfficeCopilot.Agent.Tests.Harness;
using OfficeCopilot.Agent.Runtime.Planning;
using OfficeCopilot.Agent.Runtime.Turn;
using OfficeCopilot.HostBridge.Contracts;
using OfficeCopilot.OpenXml.Excel;
using OfficeCopilot.Panel.Abstractions;
using OfficeCopilot.Panel.WebView.Services.References;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace OfficeCopilot.Agent.Tests.References
{
    [TestClass]
    public class AttachmentContextPersistenceTests
    {
        private string _root;

        [TestInitialize]
        public void Initialize()
        {
            _root = Path.Combine(Path.GetTempPath(), "officecopilot-attachment-test-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_root);
        }

        [TestCleanup]
        public void Cleanup()
        {
            try
            {
                if (Directory.Exists(_root))
                {
                    Directory.Delete(_root, true);
                }
            }
            catch
            {
            }
        }

        [TestMethod]
        public void PersistentStore_SurvivesRecreationAndVerifiesSnapshot()
        {
            var bytes = Encoding.UTF8.GetBytes("attachment body");
            var store = new PersistentAttachmentStore(_root, "Excel");
            var descriptor = store.CommitReference("conv-1", BuildWriteRequest("ref-1", "msg-1", "notes.txt", bytes));
            store.SaveConversationReferences("conv-1", new[] { descriptor });

            Assert.AreEqual(AgentAttachmentStatuses.Available, descriptor.Status);
            Assert.AreEqual(bytes.Length, descriptor.SizeBytes);
            Assert.IsTrue(descriptor.AttachmentId.StartsWith("sha256:", StringComparison.Ordinal));

            var reloaded = new PersistentAttachmentStore(_root, "Excel");
            AgentAttachmentReference reference;
            string errorCode;
            string errorMessage;
            Assert.IsTrue(reloaded.TryGetReference("conv-1", "ref-1", out reference, out errorCode, out errorMessage));
            Assert.AreEqual(descriptor.AttachmentId, reference.AttachmentId);

            PersistedAttachmentObject persistedObject;
            Assert.IsTrue(reloaded.TryGetObject(reference.AttachmentId, out persistedObject, out errorCode, out errorMessage));
            Assert.AreEqual(1, persistedObject.Chunks.Count);
            Assert.IsFalse(persistedObject.Metadata.ContainsKey("localPath"));

            byte[] restored;
            Assert.IsTrue(reloaded.TryReadBlob(reference.AttachmentId, out restored, out errorCode, out errorMessage));
            CollectionAssert.AreEqual(bytes, restored);
        }

        [TestMethod]
        public void PersistentStore_ReportsIntegrityAndMissingErrors()
        {
            var store = new PersistentAttachmentStore(_root, "Excel");
            var descriptor = store.CommitReference(
                "conv-1",
                BuildWriteRequest("ref-1", "msg-1", "image.png", new byte[] { 1, 2, 3, 4 }));
            store.SaveConversationReferences("conv-1", new[] { descriptor });

            var blobPath = store.GetBlobPathForAttachment(descriptor.AttachmentId, out var exists);
            Assert.IsTrue(exists);
            File.WriteAllBytes(blobPath, new byte[] { 9, 9, 9 });

            byte[] bytes;
            string errorCode;
            string errorMessage;
            Assert.IsFalse(store.TryReadBlob(descriptor.AttachmentId, out bytes, out errorCode, out errorMessage));
            Assert.AreEqual(PersistentAttachmentStore.IntegrityFailedErrorCode, errorCode);

            File.Delete(blobPath);
            Assert.IsFalse(store.TryReadBlob(descriptor.AttachmentId, out bytes, out errorCode, out errorMessage));
            Assert.AreEqual(PersistentAttachmentStore.BlobMissingErrorCode, errorCode);

            string objectFile = Directory.GetFiles(Path.Combine(store.AttachmentsRootDirectory, "objects")).First();
            File.Delete(objectFile);
            PersistedAttachmentObject persistedObject;
            Assert.IsFalse(store.TryGetObject(descriptor.AttachmentId, out persistedObject, out errorCode, out errorMessage));
            Assert.AreEqual(PersistentAttachmentStore.ObjectMissingErrorCode, errorCode);
        }

        [TestMethod]
        public void PersistentStore_IsolatesHostsAndMergesConversationIndex()
        {
            var excel = new PersistentAttachmentStore(_root, "Excel");
            var word = new PersistentAttachmentStore(_root, "Word");
            var first = excel.CommitReference("conv-1", BuildWriteRequest("ref-1", "msg-1", "a.txt", Encoding.UTF8.GetBytes("a")));
            var second = excel.CommitReference("conv-1", BuildWriteRequest("ref-2", "msg-2", "b.txt", Encoding.UTF8.GetBytes("b")));
            excel.SaveConversationReferences("conv-1", new[] { first });
            excel.SaveConversationReferences("conv-1", new[] { second });

            var references = excel.GetConversationReferences("conv-1");
            Assert.AreEqual(2, references.Count);
            Assert.IsTrue(references.Any(item => item.ReferenceId == "ref-1"));
            Assert.IsTrue(references.Any(item => item.ReferenceId == "ref-2"));

            AgentAttachmentReference wordReference;
            string errorCode;
            string errorMessage;
            Assert.IsFalse(word.TryGetReference("conv-1", "ref-1", out wordReference, out errorCode, out errorMessage));
            Assert.AreEqual(PersistentAttachmentStore.ReferenceNotFoundErrorCode, errorCode);
        }

        [TestMethod]
        public void WorkingCopy_ReopensEditedCopyWithoutChangingSnapshot()
        {
            var store = new PersistentAttachmentStore(_root, "Word");
            var original = new byte[] { 1, 2, 3 };
            var reference = store.CommitReference("conv-1", BuildWriteRequest("ref-1", "msg-1", "book.xlsx", original, extension: ".xlsx"));
            store.SaveConversationReferences("conv-1", new[] { reference });

            Assert.IsTrue(store.TryPrepareWorkingCopy("conv-1", "ref-1", out var path, out var errorCode, out var errorMessage), errorMessage);
            CollectionAssert.AreEqual(original, File.ReadAllBytes(path));
            File.WriteAllBytes(path, new byte[] { 4, 5 });

            var reloaded = new PersistentAttachmentStore(_root, "Word");
            Assert.IsTrue(reloaded.TryPrepareWorkingCopy("conv-1", "ref-1", out var reopened, out errorCode, out errorMessage), errorMessage);
            Assert.AreEqual(path, reopened);
            CollectionAssert.AreEqual(new byte[] { 4, 5 }, File.ReadAllBytes(reopened));
            Assert.IsTrue(reloaded.TryReadBlob(reference.AttachmentId, out var snapshot, out errorCode, out errorMessage), errorMessage);
            CollectionAssert.AreEqual(original, snapshot);

            File.Delete(path);
            Assert.IsFalse(reloaded.TryPrepareWorkingCopy("conv-1", "ref-1", out reopened, out errorCode, out errorMessage));
            Assert.AreEqual("attachment.working_copy_missing", errorCode);
        }

        [TestMethod]
        public void WorkingCopy_IsolatesReferencesAndRejectsUnsupportedOrCorruptSnapshots()
        {
            var store = new PersistentAttachmentStore(_root, "PowerPoint");
            var first = store.CommitReference("conv-1", BuildWriteRequest("ref-1", "msg-1", "same.docx", new byte[] { 1 }, extension: ".docx"));
            var second = store.CommitReference("conv-1", BuildWriteRequest("ref-2", "msg-1", "same.docx", new byte[] { 2 }, extension: ".docx"));
            var unsupported = store.CommitReference("conv-1", BuildWriteRequest("ref-3", "msg-1", "old.doc", new byte[] { 3 }, extension: ".doc"));
            store.SaveConversationReferences("conv-1", new[] { first, second, unsupported });

            Assert.IsTrue(store.TryPrepareWorkingCopy("conv-1", "ref-1", out var firstPath, out var errorCode, out var errorMessage), errorMessage);
            Assert.IsTrue(store.TryPrepareWorkingCopy("conv-1", "ref-2", out var secondPath, out errorCode, out errorMessage), errorMessage);
            Assert.AreNotEqual(firstPath, secondPath);
            Assert.IsFalse(store.TryPrepareWorkingCopy("conv-1", "ref-3", out _, out errorCode, out errorMessage));
            Assert.AreEqual("attachment.unsupported_edit_format", errorCode);
            Assert.IsFalse(store.TryPrepareWorkingCopy("other", "ref-1", out _, out errorCode, out errorMessage));
            Assert.AreEqual(PersistentAttachmentStore.ReferenceNotFoundErrorCode, errorCode);

            var blob = store.GetBlobPathForAttachment(first.AttachmentId, out var exists);
            Assert.IsTrue(exists);
            File.WriteAllBytes(blob, new byte[] { 9 });
            Assert.IsFalse(store.TryPrepareWorkingCopy("conv-1", "ref-1", out _, out errorCode, out errorMessage));
            Assert.AreEqual(PersistentAttachmentStore.IntegrityFailedErrorCode, errorCode);
        }

        [TestMethod]
        public void WorkingCopy_SupportsEachOfficeHostAndFormat()
        {
            foreach (var host in new[] { "Word", "Excel", "PowerPoint" })
            {
                var store = new PersistentAttachmentStore(_root, host);
                foreach (var extension in new[] { ".docx", ".xlsx", ".pptx" })
                {
                    var referenceId = "ref-" + extension;
                    var reference = store.CommitReference(
                        "conv-1",
                        BuildWriteRequest(referenceId, "msg-1", "attachment" + extension, new byte[] { 1, 2 }, extension: extension));
                    store.SaveConversationReferences("conv-1", new[] { reference });

                    Assert.IsTrue(
                        store.TryPrepareWorkingCopy("conv-1", referenceId, out var path, out var errorCode, out var errorMessage),
                        host + " " + extension + ": " + errorMessage);
                    Assert.AreEqual(extension, Path.GetExtension(path));
                    CollectionAssert.AreEqual(new byte[] { 1, 2 }, File.ReadAllBytes(path));
                }
            }
        }

        [TestMethod]
        public void PersistentReferenceArtifactStore_ResolvesChunksFromSnapshotAfterOriginalIsRemoved()
        {
            var originalPath = Path.Combine(_root, "original.txt");
            File.WriteAllText(originalPath, "original content");
            var prepared = new PreparedReference
            {
                ReferenceId = "ref-1",
                DisplayName = "original.txt",
                Kind = ReferenceItemKind.LocalFile,
                MimeType = "text/plain",
                FileExtension = ".txt",
                Summary = "summary",
                InlineText = "full text",
                InlineTextCandidate = true,
                ToolFetchCandidate = true
            };
            prepared.Metadata["localPath"] = originalPath;
            prepared.Chunks.Add(new PreparedReferenceChunk
            {
                Index = 0,
                Content = "chunk body",
                CharacterCount = 10
            });

            var persistentStore = new PersistentAttachmentStore(_root, "Excel");
            var store = new PersistentReferenceArtifactStore(persistentStore);
            var committed = store.CommitReferences("conv-1", "msg-1", new[] { prepared }, _ => "ToolFetch");
            Assert.AreEqual(1, committed.Count);
            Assert.AreEqual(AgentAttachmentStatuses.Available, committed[0].Status);

            File.Delete(originalPath);

            var reloadedStore = new PersistentReferenceArtifactStore(new PersistentAttachmentStore(_root, "Excel"));
            PreparedReference loaded;
            string errorCode;
            string errorMessage;
            Assert.IsTrue(reloadedStore.TryGetDetailed("conv-1", "ref-1", out loaded, out errorCode, out errorMessage));
            Assert.IsNotNull(loaded);
            Assert.AreEqual("chunk body", loaded.Chunks[0].Content);
            string snapshotPath;
            Assert.IsTrue(loaded.Metadata.TryGetValue("localPath", out snapshotPath));
            Assert.IsTrue(File.Exists(snapshotPath));
            Assert.IsFalse(string.Equals(snapshotPath, originalPath, StringComparison.OrdinalIgnoreCase));

            var services = new AgentServiceProvider();
            services.AddService<IReferenceArtifactStore>(reloadedStore);
            var tool = new GetReferenceContentTool();
            var result = tool.ExecuteAsync(
                new ToolExecutionContext
                {
                    ConversationId = "conv-1",
                    Services = services
                },
                new ToolExecutionRequest
                {
                    ToolCallId = "call-1",
                    ToolName = "get_reference_content",
                    ArgumentsJson = "{\"referenceId\":\"ref-1\",\"chunkIndex\":0}"
                }).GetAwaiter().GetResult();
            Assert.IsTrue(result.Success, result.ErrorMessage);
            StringAssert.Contains(result.Content, "chunk body");

            var missingResult = tool.ExecuteAsync(
                new ToolExecutionContext
                {
                    ConversationId = "conv-1",
                    Services = services
                },
                new ToolExecutionRequest
                {
                    ToolCallId = "call-2",
                    ToolName = "get_reference_content",
                    ArgumentsJson = "{\"referenceId\":\"missing\",\"chunkIndex\":0}"
                }).GetAwaiter().GetResult();
            Assert.IsFalse(missingResult.Success);
            Assert.AreEqual(PersistentAttachmentStore.ReferenceNotFoundErrorCode, missingResult.ErrorCode);
        }

        [TestMethod]
        public void PersistentReferenceArtifactStore_ExcelRangeUsesSnapshotAfterOriginalIsDeleted()
        {
            var workbookPath = Path.Combine(_root, "snapshot-range.xlsx");
            ExcelDocumentEngine.CreateBlank(workbookPath);
            using (var engine = new ExcelDocumentEngine(workbookPath, true))
            {
                engine.WriteCell("Sheet1", 1, 1, "snapshot-value");
                engine.Save();
            }

            var prepared = new PreparedReference
            {
                ReferenceId = "range-1",
                DisplayName = "snapshot-range.xlsx",
                Kind = ReferenceItemKind.LocalFile,
                FileExtension = ".xlsx",
                MimeType = "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
                Summary = "workbook",
                InlineTextCandidate = true,
                ToolFetchCandidate = true
            };
            prepared.Metadata["localPath"] = workbookPath;
            prepared.Metadata["sourceSha256"] = ComputeFileHash(workbookPath);
            prepared.Chunks.Add(new PreparedReferenceChunk
            {
                Index = 0,
                SectionIndex = 1,
                SectionTitle = "Sheet1",
                Content = "worksheet",
                CharacterCount = 9
            });

            var store = new PersistentReferenceArtifactStore(new PersistentAttachmentStore(_root, "Excel"));
            store.CommitReferences("conv-range", "msg-range", new[] { prepared }, _ => "ToolFetch");
            File.Delete(workbookPath);

            var reloaded = new PersistentReferenceArtifactStore(new PersistentAttachmentStore(_root, "Excel"));
            var services = new AgentServiceProvider();
            services.AddService<IReferenceArtifactStore>(reloaded);
            var result = new GetReferenceContentTool().ExecuteAsync(
                new ToolExecutionContext
                {
                    ConversationId = "conv-range",
                    Services = services
                },
                new ToolExecutionRequest
                {
                    ToolCallId = "range-call",
                    ToolName = "get_reference_content",
                    ArgumentsJson = "{\"referenceId\":\"range-1\",\"sectionIndex\":1,\"range\":\"A1:A1\"}"
                }).GetAwaiter().GetResult();

            Assert.IsTrue(result.Success, result.ErrorMessage);
            StringAssert.Contains(result.Content, "snapshot-value");
        }

        [TestMethod]
        public async Task JsonlConversationStore_RoundTripsAttachmentsAndLoadsLegacyMessages()
        {
            var store = new JsonlConversationStore(_root, "Excel");
            var legacy = new BrokerConversationMessage
            {
                MessageId = "legacy",
                MessageType = "user",
                Role = "user",
                Content = "old message"
            };
            var withAttachment = new BrokerConversationMessage
            {
                MessageId = "new",
                MessageType = "user",
                Role = "user",
                Content = "new message",
                Attachments = new List<AgentAttachmentReference>
                {
                    new AgentAttachmentReference
                    {
                        AttachmentId = "sha256:abc",
                        ReferenceId = "ref-1",
                        SourceMessageId = "new",
                        DisplayName = "notes.txt",
                        MediaType = "text/plain",
                        Status = AgentAttachmentStatuses.Available
                    }
                }
            };

            await store.AppendMessageAsync("conv-1", legacy, CancellationToken.None);
            await store.AppendMessageAsync("conv-1", withAttachment, CancellationToken.None);

            var reloaded = await new JsonlConversationStore(_root, "Excel").GetOrCreateAsync("conv-1", CancellationToken.None);
            Assert.AreEqual(2, reloaded.Messages.Count);
            Assert.IsNotNull(reloaded.Messages[0].Attachments);
            Assert.AreEqual(0, reloaded.Messages[0].Attachments.Count);
            Assert.AreEqual(1, reloaded.Messages[1].Attachments.Count);
            Assert.AreEqual("ref-1", reloaded.Messages[1].Attachments[0].ReferenceId);
            Assert.AreEqual("sha256:abc", reloaded.Messages[1].Attachments[0].AttachmentId);
        }

        [TestMethod]
        public void ContextBuilder_ReplaysAttachmentDirectoryAndHistoricalImages()
        {
            var store = new PersistentAttachmentStore(_root, "Excel");
            var textDescriptor = store.CommitReference(
                "conv-1",
                BuildWriteRequest("ref-text", "m1", "report.xlsx", Encoding.UTF8.GetBytes("spreadsheet bytes")));
            var imageBytes = new byte[] { 10, 20, 30, 40 };
            var imageDescriptor = store.CommitReference(
                "conv-1",
                BuildWriteRequest("ref-image", "m1", "photo.png", imageBytes, "image/png", ".png", "image"));
            store.SaveConversationReferences("conv-1", new[] { textDescriptor, imageDescriptor });

            var conversation = new BrokerConversationState
            {
                ConversationId = "conv-1",
                Messages = new List<BrokerConversationMessage>
                {
                    new BrokerConversationMessage
                    {
                        MessageId = "m1",
                        MessageType = "user",
                        Role = "user",
                        Content = "first question",
                        Attachments = new List<AgentAttachmentReference> { textDescriptor, imageDescriptor }
                    },
                    new BrokerConversationMessage
                    {
                        MessageId = "a1",
                        MessageType = "assistant",
                        Role = "assistant",
                        Content = "first answer"
                    },
                    new BrokerConversationMessage
                    {
                        MessageId = "m2",
                        MessageType = "user",
                        Role = "user",
                        Content = "follow up question"
                    }
                }
            };

            var request = new AgentBrokerTurnRequest
            {
                ConversationId = "conv-1",
                MessageId = "m2",
                UserInput = "follow up question",
                ModelOptions = BuildModelOptions(supportsImageInput: true)
            };
            var context = new AttachmentContextOptions
            {
                Store = store,
                FullHistory = conversation.Messages,
                SupportsImageInput = true
            };

            var messages = DefaultContextBuilder.BuildModelMessages(
                request,
                conversation,
                new HostContextSnapshotDto(),
                new RuntimeSkillPlan(),
                context);

            var systemText = string.Join("\n", messages.Where(m => m.Role == "system").Select(m => m.Content));
            StringAssert.Contains(systemText, "ref-text");
            StringAssert.Contains(systemText, "ref-image");
            StringAssert.Contains(systemText, "report.xlsx");
            StringAssert.Contains(systemText, "photo.png");

            var firstUserMessage = messages.First(m =>
                m.Role == "user" && (m.Content ?? string.Empty).Contains("first question"));
            var imagePart = firstUserMessage.ContentParts.FirstOrDefault(p => p.Type == "input_image");
            Assert.IsNotNull(imagePart, "Historical image attachment must be re-sent to an image-capable provider.");
            Assert.AreEqual("image/png", imagePart.MediaType);
            Assert.AreEqual(Convert.ToBase64String(imageBytes), imagePart.FileContentBase64);
            Assert.IsTrue(firstUserMessage.ContentParts.Any(p => p.Type == "input_text" && p.Text.Contains("first question")));
        }

        [TestMethod]
        public void ContextBuilder_ExplainsUnavailableImageToTextOnlyModelAndKeepsDirectoryAfterCompaction()
        {
            var store = new PersistentAttachmentStore(_root, "Excel");
            var imageDescriptor = store.CommitReference(
                "conv-1",
                BuildWriteRequest("ref-image", "m1", "photo.png", new byte[] { 1, 2, 3 }, "image/png", ".png", "image"));
            store.SaveConversationReferences("conv-1", new[] { imageDescriptor });

            var fullMessages = new List<BrokerConversationMessage>
            {
                new BrokerConversationMessage
                {
                    MessageId = "m1",
                    MessageType = "user",
                    Role = "user",
                    Content = "first question",
                    Attachments = new List<AgentAttachmentReference> { imageDescriptor }
                },
                new BrokerConversationMessage
                {
                    MessageId = "a1",
                    MessageType = "assistant",
                    Role = "assistant",
                    Content = "first answer"
                },
                new BrokerConversationMessage
                {
                    MessageId = "m2",
                    MessageType = "user",
                    Role = "user",
                    Content = "follow up"
                }
            };

            var conversation = new BrokerConversationState
            {
                ConversationId = "conv-1",
                Messages = fullMessages,
                CompactMessages = new List<BrokerConversationMessage>
                {
                    new BrokerConversationMessage
                    {
                        MessageId = "summary",
                        MessageType = "compact_summary",
                        Role = "system",
                        Content = "summary"
                    },
                    fullMessages[2]
                }
            };

            var request = new AgentBrokerTurnRequest
            {
                ConversationId = "conv-1",
                MessageId = "m2",
                UserInput = "follow up",
                ModelOptions = BuildModelOptions(supportsImageInput: false)
            };
            var context = new AttachmentContextOptions
            {
                Store = store,
                FullHistory = fullMessages,
                SupportsImageInput = false
            };

            var messages = DefaultContextBuilder.BuildModelMessages(
                request,
                conversation,
                new HostContextSnapshotDto(),
                new RuntimeSkillPlan(),
                context);

            var systemText = string.Join("\n", messages.Where(m => m.Role == "system").Select(m => m.Content));
            StringAssert.Contains(systemText, "ref-image");
            StringAssert.Contains(systemText, "does not accept image input");
            Assert.IsFalse(messages.SelectMany(m => m.ContentParts ?? new List<ModelClientMessageContentPart>())
                .Any(part => part.Type == "input_image"));
        }

        [TestMethod]
        public async Task RuntimePersistsAttachmentsAndSecondTurnRebuildsAttachmentContext()
        {
            var store = new PersistentAttachmentStore(_root, "Excel");
            var textDescriptor = store.CommitReference(
                "conv-1",
                BuildWriteRequest("ref-text", "m1", "report.xlsx", Encoding.UTF8.GetBytes("spreadsheet bytes")));
            var imageBytes = new byte[] { 5, 6, 7, 8 };
            var imageDescriptor = store.CommitReference(
                "conv-1",
                BuildWriteRequest("ref-image", "m1", "photo.png", imageBytes, "image/png", ".png", "image"));
            store.SaveConversationReferences("conv-1", new[] { textDescriptor, imageDescriptor });

            var options = new AgentRuntimeOptions
            {
                EnableSkillPlanning = false,
                DefaultSkillName = string.Empty,
                StorageMode = ConversationStorageMode.InMemory,
                HostApplicationName = "Excel"
            };
            var model = new ScriptedModelClient()
                .Then(ScriptedModelResponse.Text("turn1 answer"))
                .Then(ScriptedModelResponse.Text("turn2 answer"));
            var snapshot = new HostContextSnapshotDto
            {
                HostApplicationName = "Excel",
                DocumentName = "Book.xlsx",
                Summary = "Excel / Book.xlsx"
            };
            var hostContextReader = new FakeHostContextReader(snapshot);
            var capabilities = new HostBridgeCapabilities { HostApplicationName = "Excel" };
            var executor = new BrokerTurnExecutor(
                options,
                new BrokerEventDispatcher(),
                hostContextReader,
                new FakeHostBridgeClient(capabilities, false),
                new FakeHostToolInvoker(),
                model,
                attachmentStore: store);
            var conversationStore = new InMemoryConversationStore();
            var runtime = new AgentRuntimeService(options, hostContextReader, conversationStore, model, executor, null);
            var sink = new RecordingEventSink();

            var firstResult = await runtime.ExecuteTurnAsync(
                new AgentBrokerTurnRequest
                {
                    ConversationId = "conv-1",
                    MessageId = "m1",
                    UserInput = "查看附件",
                    Attachments = new List<AgentAttachmentReference> { textDescriptor, imageDescriptor },
                    ModelOptions = BuildModelOptions(supportsImageInput: true)
                },
                sink,
                CancellationToken.None);
            Assert.IsTrue(firstResult.Success, firstResult.ErrorMessage);

            var conversation = await conversationStore.GetOrCreateAsync("conv-1", CancellationToken.None);
            Assert.AreEqual(2, conversation.Messages[0].Attachments.Count);
            Assert.AreEqual("ref-text", conversation.Messages[0].Attachments[0].ReferenceId);
            Assert.AreEqual("ref-image", conversation.Messages[0].Attachments[1].ReferenceId);

            var secondResult = await runtime.ExecuteTurnAsync(
                new AgentBrokerTurnRequest
                {
                    ConversationId = "conv-1",
                    MessageId = "m2",
                    UserInput = "总结这个文件并说明图片",
                    ModelOptions = BuildModelOptions(supportsImageInput: true)
                },
                sink,
                CancellationToken.None);
            Assert.IsTrue(secondResult.Success, secondResult.ErrorMessage);
            Assert.IsTrue(model.Requests.Count >= 2);
            var secondRequest = model.Requests[1];
            StringAssert.Contains(secondRequest.SystemText, "referenceId=ref-text");
            StringAssert.Contains(secondRequest.SystemText, "referenceId=ref-image");
            Assert.IsTrue(secondRequest.Messages
                .Where(m => string.Equals(m.Role, "user", StringComparison.OrdinalIgnoreCase))
                .SelectMany(m => m.ContentParts ?? new List<ModelClientMessageContentPart>())
                .Any(part => string.Equals(part.Type, "input_image", StringComparison.OrdinalIgnoreCase)
                    && string.Equals(part.FileContentBase64, Convert.ToBase64String(imageBytes), StringComparison.Ordinal)));
        }

        private static AttachmentWriteRequest BuildWriteRequest(
            string referenceId,
            string sourceMessageId,
            string displayName,
            byte[] bytes,
            string mediaType = "text/plain",
            string extension = ".txt",
            string kind = "LocalFile")
        {
            var request = new AttachmentWriteRequest
            {
                ReferenceId = referenceId,
                SourceMessageId = sourceMessageId,
                DisplayName = displayName,
                Kind = kind,
                MediaType = mediaType,
                FileExtension = extension,
                SizeBytes = bytes.Length,
                Summary = displayName + " summary",
                InlineText = displayName + " inline",
                InlineTextCandidate = true,
                ToolFetchCandidate = true,
                DeliveryMode = "ToolFetch",
                SourceBytes = bytes
            };
            request.Chunks.Add(new PersistedAttachmentChunk
            {
                Index = 0,
                Content = displayName + " chunk",
                CharacterCount = displayName.Length + 6
            });
            request.Metadata["localPath"] = Path.Combine("C:\\", displayName);
            request.Metadata["pageCount"] = "2";
            return request;
        }

        private static string ComputeFileHash(string path)
        {
            using (var sha = System.Security.Cryptography.SHA256.Create())
            using (var stream = File.OpenRead(path))
            {
                var hash = sha.ComputeHash(stream);
                var builder = new StringBuilder(hash.Length * 2);
                foreach (var b in hash)
                {
                    builder.Append(b.ToString("x2"));
                }

                return builder.ToString();
            }
        }

        private static AgentModelOptions BuildModelOptions(bool supportsImageInput)
        {
            var options = new AgentModelOptions
            {
                Endpoint = "http://localhost/fake",
                ModelId = "fake-model"
            };
            options.AdditionalParameters[AgentModelAdditionalParameterNames.SupportsImageInput] = supportsImageInput;
            return options;
        }
    }
}
