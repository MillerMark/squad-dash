namespace SquadDash;

internal static class PlanReviewActionPresentation
{
    internal const string AddressUnapprovedItemsLabel = "Address Unapproved Items…";
    internal const string AddressUnapprovedItemsToolTip =
        "Submit the unapproved or unanswered review items and notes for correction.";

    internal static string CompleteStepLabel(string stepLabel) => $"{stepLabel} Is Complete";
}
