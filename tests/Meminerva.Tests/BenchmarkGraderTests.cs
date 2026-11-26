using Meminerva.Benchmark;

namespace Meminerva.Tests;

/// <summary>
/// The grader decides whether a benchmark measured anything. These tests exist because a grader
/// that always passes would make the whole comparison worthless, and one that always fails would
/// do the same.
/// </summary>
public class BenchmarkGraderTests
{
    private static readonly HashSet<string> Known =
        new(StringComparer.Ordinal) { "PlaceOrder", "Charge", "Notifier", "SummaryPipeline" };

    [Fact]
    public void A_declared_closing_line_is_what_gets_graded()
    {
        var grade = Grader.Judge(
            "PlaceOrder charges the customer.\nSymbols: PlaceOrder, Charge",
            new[] { "PlaceOrder", "Charge" }, Known);

        Assert.Equal(2, grade.Gold);
        Assert.Equal(2, grade.Found);
        Assert.True(grade.Perfect);
        Assert.Equal(1.0, grade.Recall, 3);
        Assert.Empty(grade.Invented);
    }

    [Fact]
    public void A_partial_answer_scores_partial_recall_and_names_what_is_missing()
    {
        var grade = Grader.Judge("\nSymbols: PlaceOrder", new[] { "PlaceOrder", "Charge", "Notifier" }, Known);

        Assert.Equal(1, grade.Found);
        Assert.Equal(2, grade.Missing);
        Assert.Equal(new[] { "Charge", "Notifier" }, grade.MissingNames);
        Assert.False(grade.Perfect);
        Assert.Equal(1.0 / 3.0, grade.Recall, 3);
    }

    [Fact]
    public void Names_the_graph_has_never_heard_of_are_counted_as_invented()
    {
        var grade = Grader.Judge("\nSymbols: PlaceOrder, TotallyMadeUpThing", new[] { "PlaceOrder" }, Known);

        Assert.Equal(new[] { "TotallyMadeUpThing" }, grade.Invented);
        Assert.Equal(1, grade.Found);
        Assert.True(grade.Perfect);   // invented is reported separately, not deducted from recall
    }

    [Fact]
    public void A_reply_without_a_closing_line_falls_back_to_scanning_the_prose()
    {
        // Some models ignore format instructions; that must degrade to a weaker measurement rather
        // than scoring zero and understating both strategies.
        var grade = Grader.Judge("Both PlaceOrder and Charge are involved here.", new[] { "PlaceOrder", "Charge" }, Known);

        Assert.Equal(2, grade.Found);
        Assert.True(grade.Perfect);
    }

    [Fact]
    public void Prose_matching_is_whole_word_so_a_substring_is_not_a_hit()
    {
        var grade = Grader.Judge("The ChargebackService does this.\nSymbols: ChargebackService",
            new[] { "Charge" }, Known);

        Assert.Equal(0, grade.Found);
        Assert.Equal(1, grade.Missing);
    }

    [Fact]
    public void An_empty_answer_scores_zero_rather_than_throwing()
    {
        var grade = Grader.Judge("", new[] { "PlaceOrder" }, Known);

        Assert.Equal(0, grade.Found);
        Assert.Equal(1, grade.Missing);
        Assert.Equal(0.0, grade.Recall, 3);
    }

    [Fact]
    public void The_token_estimator_is_shared_and_monotonic()
    {
        Assert.Equal(0, Tokens.Estimate(""));
        Assert.Equal(0, Tokens.Estimate(null));
        Assert.True(Tokens.Estimate(new string('x', 400)) > Tokens.Estimate(new string('x', 40)));
    }
}
