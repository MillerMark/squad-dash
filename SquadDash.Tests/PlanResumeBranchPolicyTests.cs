using System.Windows;
using System.Windows.Controls;

namespace SquadDash.Tests;

[TestFixture]
internal sealed class PlanResumeBranchPolicyTests
{
    [TestCase(true, true, PlanResumeBranchRelationship.SameCommit)]
    [TestCase(true, false, PlanResumeBranchRelationship.CurrentAhead)]
    [TestCase(false, true, PlanResumeBranchRelationship.PlanAhead)]
    [TestCase(false, false, PlanResumeBranchRelationship.Diverged)]
    public void Classify_DescribesCommitAncestry(
        bool planIsAncestorOfCurrent,
        bool currentIsAncestorOfPlan,
        PlanResumeBranchRelationship expected)
    {
        Assert.That(
            PlanResumeBranchPolicy.Classify(planIsAncestorOfCurrent, currentIsAncestorOfPlan),
            Is.EqualTo(expected));
    }

    [Test]
    public void CurrentAhead_RecommendsBringingWorkIntoPlan()
    {
        var situation = Situation(PlanResumeBranchRelationship.CurrentAhead, currentOnly: 4);

        Assert.Multiple(() =>
        {
            Assert.That(situation.CanBringCurrentWork, Is.True);
            Assert.That(PlanResumeBranchPolicy.RecommendedAction(situation),
                Is.EqualTo(PlanResumeBranchAction.BringCurrentWork));
        });
    }

    [Test]
    public void DivergedDirtyWorktree_DisablesAutomaticCombine()
    {
        var situation = Situation(
            PlanResumeBranchRelationship.Diverged,
            currentOnly: 2,
            planOnly: 3,
            clean: false);

        Assert.Multiple(() =>
        {
            Assert.That(situation.CanBringCurrentWork, Is.False);
            Assert.That(PlanResumeBranchPolicy.RecommendedAction(situation),
                Is.EqualTo(PlanResumeBranchAction.SwitchOnly));
        });
    }

    [Test]
    public void ChoiceDialog_ShowsBranchCardsAndConsequenceOrientedActions()
    {
        WpfTestContext.Run(() =>
        {
            var dialog = new PlanResumeBranchDialog(
                Situation(PlanResumeBranchRelationship.CurrentAhead, currentOnly: 4));
            var text = Descendants(dialog.Content)
                .OfType<TextBlock>()
                .Select(value => value.Text)
                .ToArray();
            var buttons = Descendants(dialog.Content).OfType<Button>().ToArray();

            Assert.Multiple(() =>
            {
                Assert.That(text, Does.Contain("YOU ARE HERE"));
                Assert.That(text, Does.Contain("PLAN RESUMES HERE"));
                Assert.That(text.Any(value => value.Contains("Bring Current Work & Resume", StringComparison.Ordinal)),
                    Is.True);
                Assert.That(text.Any(value => value.Contains("Switch Without Combining", StringComparison.Ordinal)),
                    Is.True);
                Assert.That(buttons.Any(value => value.IsDefault), Is.True);
            });
            dialog.Close();
        });
    }

    private static PlanResumeBranchSituation Situation(
        PlanResumeBranchRelationship relationship,
        int currentOnly = 0,
        int planOnly = 0,
        bool clean = true) =>
        new(
            "feature/current-work",
            "feature/plan-work",
            "1111111111111111111111111111111111111111",
            "2222222222222222222222222222222222222222",
            relationship,
            currentOnly,
            planOnly,
            clean);

    private static IEnumerable<object> Descendants(object? root)
    {
        if (root is null) yield break;
        yield return root;
        if (root is not DependencyObject dependencyObject) yield break;
        foreach (var child in LogicalTreeHelper.GetChildren(dependencyObject).Cast<object>())
        {
            foreach (var descendant in Descendants(child))
                yield return descendant;
        }
    }

}
