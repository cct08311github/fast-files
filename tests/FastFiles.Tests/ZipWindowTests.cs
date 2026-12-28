using System.Text.RegularExpressions;
using Xunit;

namespace FastFiles.Tests;

// The tests have no window system, so what the windows promise is read from their source.
public sealed partial class ZipWindowTests
{
    private static readonly string[] Files =
    [
        "ZipWindow.cs", "ExtractConfirmWindow.cs", "PackOptionsWindow.cs", "PackConfirmWindow.cs", "ZipResultWindow.cs", "PackResultWindow.cs",
    ];

    private static string Read(string file) => File.ReadAllText(Path.Combine(Source.App, file)).ReplaceLineEndings("\n");

    [GeneratedRegex("""(?:Label|Press)\("([A-Za-z]+)"|SetAutomationId\(\w+, "([A-Za-z]+)"\)""")]
    private static partial Regex Ids();

    [Fact]
    public void EveryControlHasAnIdOfItsOwnKindAndNothingIsReported()
    {
        var found = new HashSet<string>();
        foreach (var file in Files)
        {
            var text = Read(file);
            foreach (Match match in Ids().Matches(text))
            {
                var id = match.Groups[1].Value + match.Groups[2].Value;
                Assert.True(id.StartsWith("Zip", StringComparison.Ordinal) || id.StartsWith("Pack", StringComparison.Ordinal), id);
                found.Add(id);
            }
            // Names of archives must not reach the diagnostic log, and the windows do nothing with files.
            Assert.DoesNotContain("Reports", text);
            Assert.DoesNotContain("FileOperations", text);
        }
        foreach (var id in (string[])
        [
            "ZipWindow", "ZipRows", "ZipFilter", "ZipCoding", "ZipTarget", "ZipUp", "ZipToggle", "ZipCheckShown", "ZipClear",
            "ZipUnpackAll", "ZipUnpackChecked", "ZipClose", "ZipConfirmWindow", "ZipConfirmProceed", "ZipConfirmCancel",
            "ZipExpandsWindow", "ZipExpandsProceed", "ZipExpandsCancel", "PackOptionsWindow", "PackName", "PackTarget",
            "PackContinue", "PackCancel", "PackConfirmWindow", "PackProceed", "PackConfirmCancel", "ZipResultWindow",
            "ZipResultClose", "PackResultWindow", "PackResultClose",
        ]) Assert.Contains(id, found);
    }

    [Theory]
    [InlineData("ExtractConfirmWindow.cs", 2)]
    [InlineData("PackConfirmWindow.cs", 1)]
    public void TheQuestionsDefaultToCancelAndEnterNeverProceeds(string file, int questions)
    {
        var text = Read(file);
        Assert.Equal(questions, Count(text, "cancel.IsDefault = true;"));
        Assert.Equal(questions, Count(text, "cancel.IsCancel = true;"));
        Assert.Equal(questions, Count(text, "Actions(cancel, proceed);"));
        Assert.Equal(questions, Count(text, "else if (e.Key == Key.Enter && proceed.IsKeyboardFocusWithin) e.Handled = true;"));
        Assert.Equal(questions, Count(text, "if (e.Key == Key.Escape) { e.Handled = true; Close(false); }"));

        static int Count(string text, string part) => text.Split(part).Length - 1;
    }

    [Fact]
    public void ProgressOfAnArchiveSaysWhatCancellingDoes()
    {
        var text = Read("OperationProgressWindow.cs");
        Assert.Contains("取消後會移除已解出的項目。", text);
        Assert.Contains("取消後會移除未完成的 ZIP。", text);
        Assert.Contains("2 * bytes", text);
    }
}
