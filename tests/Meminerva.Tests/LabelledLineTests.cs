using Meminerva.Memory;

namespace Meminerva.Tests;

/// <summary>
/// Models write the closing lines in whatever shape their runtime's chat template encourages. These
/// tests exist because a strict match lost real data: the same model behind a different runtime
/// emitted the markdown form, citations survived only by accident and concepts were lost outright.
/// </summary>
public class LabelledLineTests
{
    [Theory]
    [InlineData("Evidence: M:A.B.C()")]
    [InlineData("**Evidence:** M:A.B.C()")]
    [InlineData("### Evidence: M:A.B.C()")]
    [InlineData("- Evidence: M:A.B.C()")]
    [InlineData("`Evidence`: M:A.B.C()")]
    public void A_labelled_line_is_read_however_it_is_decorated(string line)
    {
        Assert.Equal("M:A.B.C()", PromptBuilder.LabelledValue(line, "Evidence"));
    }

    [Fact]
    public void A_marker_alone_on_its_line_takes_its_value_from_the_next_one()
    {
        var text = "Some prose.\n\n**Evidence:**\n[M:A.B.C(), P:A.B.D]\n";

        Assert.Equal("[M:A.B.C(), P:A.B.D]", PromptBuilder.LabelledValue(text, "Evidence"));
    }

    [Fact]
    public void Markdown_emphasis_does_not_stop_a_concept_being_read()
    {
        Assert.Equal("Age-Related Appearance Policy",
            PromptBuilder.LabelledValue("**Concept:**\nAge-Related Appearance Policy", "Concept"));
    }

    [Fact]
    public void A_missing_label_returns_nothing_rather_than_guessing()
    {
        Assert.Null(PromptBuilder.LabelledValue("Just prose, no closing line.", "Evidence"));
        Assert.Null(PromptBuilder.LabelledValue("", "Concept"));
    }

    [Fact]
    public void The_value_is_not_mistaken_for_prose_after_the_marker()
    {
        var citations = PromptBuilder.ExtractCitations("Prose.\n**Evidence:**\n[T:A.B], [M:A.C()]");

        Assert.Equal(new[] { "T:A.B", "M:A.C()" }, citations);
    }
}
