using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using Newtonsoft.Json;

namespace OfficeCopilot.OpenXml.Tools
{
    public sealed class OfficeFileBackupRecord
    {
        public string BackupPath { get; set; }

        public string TargetPath { get; set; }

        public string TargetSha256 { get; set; }

        public string HostApplicationName { get; set; }

        public string ConversationId { get; set; }

        public string MessageId { get; set; }

        public string ToolName { get; set; }

        public DateTime CreatedAtUtc { get; set; }
    }

    public static class OfficeFileBackupStore
    {
        private static readonly object SyncRoot = new object();

        public static string BackupRootDirectory
        {
            get
            {
                return Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "NixerOfficeCopilot",
                    "Backups",
                    "OfficeFiles");
            }
        }

        public static string CreateBackup(
            string targetPath,
            string hostApplicationName,
            string conversationId,
            string messageId,
            string toolName)
        {
            if (string.IsNullOrWhiteSpace(targetPath))
            {
                throw new ArgumentException("A file target path is required.", nameof(targetPath));
            }

            var fullTargetPath = Path.GetFullPath(targetPath);
            if (!File.Exists(fullTargetPath))
            {
                throw new FileNotFoundException("The file to back up does not exist.", fullTargetPath);
            }

            var root = BackupRootDirectory;
            var targetKey = ComputeSha256Hex(Encoding.UTF8.GetBytes(fullTargetPath.ToUpperInvariant())).Substring(0, 24);
            var directory = Path.Combine(root, targetKey);
            Directory.CreateDirectory(directory);

            var stamp = DateTime.UtcNow.ToString("yyyyMMdd'T'HHmmssfff'Z'");
            var backupPath = Path.Combine(
                directory,
                stamp + "_" + Guid.NewGuid().ToString("N") + Path.GetExtension(fullTargetPath) + ".bak");
            var temporaryBackupPath = backupPath + ".tmp";
            var manifestPath = backupPath + ".json";
            var temporaryManifestPath = manifestPath + ".tmp";

            try
            {
                lock (SyncRoot)
                {
                    File.Copy(fullTargetPath, temporaryBackupPath, false);
                    File.Move(temporaryBackupPath, backupPath);

                    var record = new OfficeFileBackupRecord
                    {
                        BackupPath = backupPath,
                        TargetPath = fullTargetPath,
                        TargetSha256 = ComputeFileSha256(backupPath),
                        HostApplicationName = hostApplicationName ?? string.Empty,
                        ConversationId = conversationId ?? string.Empty,
                        MessageId = messageId ?? string.Empty,
                        ToolName = toolName ?? string.Empty,
                        CreatedAtUtc = DateTime.UtcNow
                    };
                    File.WriteAllText(temporaryManifestPath, JsonConvert.SerializeObject(record), new UTF8Encoding(false));
                    File.Move(temporaryManifestPath, manifestPath);
                }

                return backupPath;
            }
            catch
            {
                if (File.Exists(temporaryBackupPath)) File.Delete(temporaryBackupPath);
                if (File.Exists(temporaryManifestPath)) File.Delete(temporaryManifestPath);
                if (File.Exists(backupPath)) File.Delete(backupPath);
                throw;
            }
        }

        public static bool TryGetTargetPath(string backupPath, out string targetPath, out string errorMessage)
        {
            OfficeFileBackupRecord record;
            if (!TryReadRecord(backupPath, out record, out errorMessage))
            {
                targetPath = string.Empty;
                return false;
            }

            targetPath = record.TargetPath;
            return true;
        }

        public static bool IsManagedBackupPath(string backupPath)
        {
            if (string.IsNullOrWhiteSpace(backupPath))
            {
                return false;
            }

            try
            {
                return IsUnderRoot(Path.GetFullPath(backupPath));
            }
            catch (Exception ex) when (ex is ArgumentException || ex is NotSupportedException || ex is PathTooLongException)
            {
                return false;
            }
        }

        public static bool TryRestore(string backupPath, out string targetPath, out string safetyBackupPath, out string errorMessage)
        {
            targetPath = string.Empty;
            safetyBackupPath = string.Empty;
            OfficeFileBackupRecord record;
            if (!TryReadRecord(backupPath, out record, out errorMessage))
            {
                return false;
            }

            targetPath = record.TargetPath;
            var directory = Path.GetDirectoryName(targetPath);
            if (string.IsNullOrWhiteSpace(directory))
            {
                errorMessage = "The original target directory is invalid.";
                return false;
            }

            string temporaryRestorePath = null;
            try
            {
                Directory.CreateDirectory(directory);
                if (File.Exists(targetPath))
                {
                    safetyBackupPath = CreateBackup(
                        targetPath,
                        record.HostApplicationName,
                        record.ConversationId,
                        record.MessageId,
                        "office_file_restore_backup");
                }

                temporaryRestorePath = Path.Combine(directory, "." + Guid.NewGuid().ToString("N") + ".restore.tmp");
                File.Copy(record.BackupPath, temporaryRestorePath, false);
                if (File.Exists(targetPath))
                {
                    File.Replace(temporaryRestorePath, targetPath, null);
                }
                else
                {
                    File.Move(temporaryRestorePath, targetPath);
                }

                temporaryRestorePath = null;
                errorMessage = string.Empty;
                return true;
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                errorMessage = "The file backup could not be restored: " + ex.Message;
                return false;
            }
            finally
            {
                if (temporaryRestorePath != null && File.Exists(temporaryRestorePath))
                {
                    File.Delete(temporaryRestorePath);
                }
            }
        }

        private static bool TryReadRecord(string backupPath, out OfficeFileBackupRecord record, out string errorMessage)
        {
            record = null;
            errorMessage = string.Empty;
            if (string.IsNullOrWhiteSpace(backupPath))
            {
                errorMessage = "backupPath is required.";
                return false;
            }

            string fullBackupPath;
            try
            {
                fullBackupPath = Path.GetFullPath(backupPath);
            }
            catch (Exception ex) when (ex is ArgumentException || ex is NotSupportedException || ex is PathTooLongException)
            {
                errorMessage = "The backup path is invalid: " + ex.Message;
                return false;
            }

            if (!IsUnderRoot(fullBackupPath) || !File.Exists(fullBackupPath))
            {
                errorMessage = "The backup file is missing or is outside the Office file backup directory.";
                return false;
            }

            try
            {
                var manifestPath = fullBackupPath + ".json";
                if (!File.Exists(manifestPath))
                {
                    errorMessage = "The backup manifest is missing.";
                    return false;
                }

                record = JsonConvert.DeserializeObject<OfficeFileBackupRecord>(
                    File.ReadAllText(manifestPath, Encoding.UTF8));
                if (record == null
                    || !string.Equals(Path.GetFullPath(record.BackupPath ?? string.Empty), fullBackupPath, StringComparison.OrdinalIgnoreCase)
                    || string.IsNullOrWhiteSpace(record.TargetPath)
                    || !string.Equals(ComputeFileSha256(fullBackupPath), record.TargetSha256, StringComparison.OrdinalIgnoreCase))
                {
                    record = null;
                    errorMessage = "The backup manifest or backup integrity check is invalid.";
                    return false;
                }

                record.TargetPath = Path.GetFullPath(record.TargetPath);
                return true;
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is JsonException || ex is ArgumentException || ex is NotSupportedException)
            {
                record = null;
                errorMessage = "The backup could not be verified: " + ex.Message;
                return false;
            }
        }

        private static bool IsUnderRoot(string path)
        {
            var root = Path.GetFullPath(BackupRootDirectory)
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                + Path.DirectorySeparatorChar;
            return path.StartsWith(root, StringComparison.OrdinalIgnoreCase);
        }

        private static string ComputeFileSha256(string path)
        {
            using (var algorithm = SHA256.Create())
            using (var stream = File.OpenRead(path))
            {
                return ToHex(algorithm.ComputeHash(stream));
            }
        }

        private static string ComputeSha256Hex(byte[] bytes)
        {
            using (var algorithm = SHA256.Create())
            {
                return ToHex(algorithm.ComputeHash(bytes));
            }
        }

        private static string ToHex(byte[] bytes)
        {
            var builder = new StringBuilder(bytes.Length * 2);
            foreach (var value in bytes)
            {
                builder.Append(value.ToString("x2"));
            }
            return builder.ToString();
        }
    }
}
