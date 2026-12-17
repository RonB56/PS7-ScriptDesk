using System;

namespace PS7ScriptDesk.Domain.Models
{
    public enum DocumentRecoveryFileStatus
    {
        Unknown,
        OriginalUnchanged,
        OriginalModified,
        OriginalMissing
    }

    public enum DocumentRecoveryAction
    {
        Restore,
        Discard,
        SaveAs,
        KeepForLater
    }

    public sealed record DocumentRecoverySnapshot(
        string RecoveryId,
        string? OriginalFilePath,
        string DisplayName,
        string Content,
        DateTime SnapshotCreatedUtc,
        DateTime? OriginalLastWriteTimeUtc,
        long? OriginalLength,
        string? OriginalContentSha256,
        bool IsUntitled,
        RemoteDocumentIdentity? RemoteDocument = null,
        string? RemoteContentHash = null,
        int? RemoteEncodingCodePage = null,
        bool RemoteEncodingPreamble = false);

    public sealed record DocumentRecoveryCandidate(
        string RecoveryId,
        string? OriginalFilePath,
        string DisplayName,
        string Content,
        DateTime SnapshotCreatedUtc,
        DateTime LastRecoveryWriteUtc,
        DateTime? OriginalLastWriteTimeUtc,
        long? OriginalLength,
        string? OriginalContentSha256,
        bool IsUntitled,
        DocumentRecoveryFileStatus OriginalFileStatus,
        string StatusDescription,
        RemoteDocumentIdentity? RemoteDocument = null,
        string? RemoteContentHash = null,
        int? RemoteEncodingCodePage = null,
        bool RemoteEncodingPreamble = false);
}
