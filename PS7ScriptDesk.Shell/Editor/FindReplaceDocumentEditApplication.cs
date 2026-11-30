using System.Windows.Threading;

namespace PS7ScriptDesk.Shell.Editor;

/// <summary>Validates complete immutable plans, then applies them on the owning editor dispatcher.</summary>
internal static class FindReplaceDocumentEditApplication
{
    internal static FindReplaceApplicationResult Apply(
        IReadOnlyList<FindReplaceDocumentEditPlan> plans,
        Func<Guid, EditorDocumentSession?> resolveSession,
        Dispatcher dispatcher)
    {
        ArgumentNullException.ThrowIfNull(plans);
        ArgumentNullException.ThrowIfNull(resolveSession);
        ArgumentNullException.ThrowIfNull(dispatcher);
        dispatcher.VerifyAccess();

        if (ValidatePlanLimits(plans) is string limitFailure)
            return new(false, 0, 0, limitFailure);

        if (!TryResolveAndValidate(plans, resolveSession, out var resolved, out var validationFailure))
            return new(false, 0, 0, validationFailure);

        return ApplyResolved(resolved);
    }

    private static string? ValidatePlanLimits(IReadOnlyList<FindReplaceDocumentEditPlan> plans)
    {
        var totalEdits = plans.Sum(plan => (long)plan.Edits.Count);
        var totalPlanCharacters = plans.SelectMany(plan => plan.Edits)
            .Sum(edit => (long)edit.MatchedText.Length + edit.ReplacementText.Length);
        if (totalEdits > FindReplaceSearchEngine.MaximumApplicableReplacements ||
            totalPlanCharacters > FindReplaceSearchEngine.MaximumReplacementPlanCharacters)
            return "The replacement plan exceeds the supported workload limits. Narrow the search before applying changes.";

        if (plans.Select(plan => plan.DocumentId).Distinct().Count() != plans.Count)
            return "The replacement plan contains duplicate document entries. Refresh the preview.";
        return null;
    }

    private static bool TryResolveAndValidate(IReadOnlyList<FindReplaceDocumentEditPlan> plans,
        Func<Guid, EditorDocumentSession?> resolveSession,
        out List<(EditorDocumentSession Session, FindReplaceDocumentEditPlan Plan)> resolved,
        out string failure)
    {
        resolved = new List<(EditorDocumentSession Session, FindReplaceDocumentEditPlan Plan)>();
        foreach (var plan in plans)
        {
            if (!TryResolveSession(plan, resolveSession, out var session, out failure))
            {
                resolved = [];
                return false;
            }
            if (!TryValidatePlan(session, plan, out failure))
            {
                resolved = [];
                return false;
            }
            resolved.Add((session, plan));
        }
        failure = string.Empty;
        return true;
    }

    private static bool TryResolveSession(FindReplaceDocumentEditPlan plan, Func<Guid, EditorDocumentSession?> resolveSession,
        out EditorDocumentSession session, out string failure)
    {
        session = resolveSession(plan.DocumentId)!;
        if (session is null || session.IsDisposed || session.DocumentId != plan.DocumentId)
        {
            failure = "A document in the preview was closed or replaced. Refresh the preview.";
            return false;
        }
        failure = string.Empty;
        return true;
    }

    private static bool TryValidatePlan(EditorDocumentSession session, FindReplaceDocumentEditPlan plan, out string failure)
    {
        EditorDocumentSnapshot snapshot;
        try { snapshot = session.CaptureSnapshot(); }
        catch (InvalidOperationException)
        {
            failure = "A document is still synchronizing. Refresh the replacement preview.";
            return false;
        }
        if (snapshot.Revision != plan.DocumentRevision || !session.IsCurrent(snapshot))
        {
            failure = "A document changed after preview. Refresh before applying replacements.";
            return false;
        }
        if (AreEditsValid(session, plan))
        {
            failure = string.Empty;
            return true;
        }
        failure = "The replacement plan contains invalid, overlapping or stale edits. Refresh before applying changes.";
        return false;
    }

    private static bool AreEditsValid(EditorDocumentSession session, FindReplaceDocumentEditPlan plan)
    {
        long previousEnd = -1;
        foreach (var edit in plan.Edits.OrderBy(edit => edit.Offset))
        {
            var end = (long)edit.Offset + edit.Length;
            if (edit.Offset < 0 || edit.Length <= 0 || end > session.Document.TextLength || edit.Offset < previousEnd ||
                !string.Equals(session.Document.GetText(edit.Offset, edit.Length), edit.MatchedText, StringComparison.Ordinal))
                return false;
            previousEnd = end;
        }
        return true;
    }

    private static FindReplaceApplicationResult ApplyResolved(List<(EditorDocumentSession Session, FindReplaceDocumentEditPlan Plan)> resolved)
    {
        var appliedCount = 0;
        var appliedDocuments = 0;
        foreach (var (session, plan) in resolved.Where(item => item.Plan.Edits.Count > 0))
        {
            try
            {
                using (session.Document.RunUpdate())
                {
                    foreach (var edit in plan.Edits.OrderByDescending(item => item.Offset))
                    {
                        session.Document.Replace(edit.Offset, edit.Length, edit.ReplacementText);
                        appliedCount++;
                    }
                }
                session.CommitEditorMutation(session.Document.LineCount);
                appliedDocuments++;
            }
            catch (Exception ex)
            {
                session.CommitEditorMutation(session.Document.LineCount);
                var partial = appliedCount > 0
                    ? $"Applied {appliedCount:N0} replacement(s) before the failure. {appliedDocuments:N0} document(s) completed; edits in the failing document may be partial. Each document's edits are individually undoable. {ex.Message}"
                    : $"No replacements were applied. {ex.Message}";
                return new(false, appliedCount, appliedDocuments, partial);
            }
        }

        return new(true, appliedCount, appliedDocuments);
    }
}
