using System.Text.RegularExpressions;
using FastFiles.Core;
using Xunit;

namespace FastFiles.Tests;

public partial class DesignTests
{
    [Fact]
    public void All_text_can_be_read_on_every_background_in_both_themes()
    {
        foreach (var palette in (Palette[])[Tokens.Light, Tokens.Dark])
            foreach (var (text, color) in palette.Texts)
                foreach (var (back, behind) in palette.Backgrounds)
                    Assert.True(Contrast.Ratio(color, behind) >= 4.5, $"{text} {color} on {back} {behind}: {Contrast.Ratio(color, behind):F2}");
    }

    [Fact]
    public void The_measure_of_contrast_is_that_of_WCAG()
    {
        Assert.Equal(21, Contrast.Ratio("#000000", "#FFFFFF"), 1);
        Assert.Equal(1, Contrast.Ratio("#777777", "#777777"), 6);
        Assert.Equal(4.48, Contrast.Ratio("#777777", "#FFFFFF"), 2);
    }

    [Fact]
    public void A_date_is_a_day_and_a_time()
    {
        var now = new DateTime(2026, 12, 24, 11, 0, 0);
        Assert.Equal(("今天", "10:49"), Words.Date(now.AddMinutes(-11), now));
        Assert.Equal(("昨天", "23:30"), Words.Date(new DateTime(2026, 12, 23, 23, 30, 0), now));
        Assert.Equal(("12/02", "09:00"), Words.Date(new DateTime(2026, 12, 2, 9, 0, 0), now));
        Assert.Equal(("2025/12/30", "09:00"), Words.Date(new DateTime(2025, 12, 30, 9, 0, 0), now));
    }

    [Fact]
    public void A_name_changes_font_as_a_whole_only_for_a_missing_Chinese_character()
    {
        bool Has(int c) => c != '龘';
        Assert.False(Words.NeedsWholeFont("月結報告 v1.3.docx", Has));
        Assert.True(Words.NeedsWholeFont("龘字清單.xlsx", Has));
        Assert.False(Words.NeedsWholeFont("résumé—2026.pdf", _ => false));
        Assert.True(Words.NeedsWholeFont("\U00020000.txt", c => c != 0x20000));
    }

    [Theory]
    [InlineData("說明.pdf.exe", true)]
    [InlineData("說明.pdf                    .exe", true)]
    [InlineData("報告.DOCX.lnk", true)]
    [InlineData("更新工具.exe", false)]
    [InlineData("報告.pdf", false)]
    [InlineData("v1.2.exe", false)]
    public void Only_a_program_dressed_as_a_document_is_a_warning(string name, bool warned) => Assert.Equal(warned, SafeNames.IsDisguised(name));

    [Fact]
    public async Task A_listing_never_changes_and_can_be_read_from_another_thread()
    {
        var listing = Listing.Create([new("乙.txt", 2, 1, FileAttributes.Normal), new("甲.txt", 1, 2, FileAttributes.Normal)], new SortOrder(SortColumn.Size, false));
        var before = listing.Entries.ToArray();
        var sorted = await Task.Run(() => listing.SortBy(new SortOrder(SortColumn.Modified, true)), TestContext.Current.CancellationToken);
        Assert.NotSame(listing, sorted);
        Assert.Equal(before, listing.Entries.ToArray());
    }

    [GeneratedRegex("""
        \b(FontSize|Width|Height|MinWidth|MinHeight|MaxWidth|MaxHeight|Spacing|Padding|Margin|CornerRadius|BorderThickness)\s*=\s*[1-9]
        | \bnew\s+([\w.]*\.)?(Thickness|CornerRadius)\s*\([^)]*(?<![\w.])[1-9]
        | "\#[0-9A-Fa-f]{6}([0-9A-Fa-f]{2})?"
        | \bColors\.\w | \bBrushes\.(?!Transparent\b)\w | \bFromA?rgb\s*\(\s*\d | \bFontFamily\s*\(\s*"
        """, RegexOptions.IgnorePatternWhitespace)]
    private static partial Regex LiteralLook();

    [Fact]
    public void The_program_takes_colours_and_sizes_only_from_the_tokens()
    {
        var folder = new DirectoryInfo(AppContext.BaseDirectory);
        while (folder is not null && !Directory.Exists(Path.Combine(folder.FullName, "src", "FastFiles.App"))) folder = folder.Parent;
        Assert.NotNull(folder);
        // The measurements draw their own test picture and are not the program's look.
        var app = Path.Combine(folder.FullName, "src", "FastFiles.App");
        var files = Directory.EnumerateFiles(app, "*.cs", SearchOption.AllDirectories)
            // What the build writes there is not the program's source.
            .Where(file => Path.GetRelativePath(app, file).Split(Path.DirectorySeparatorChar)[0] is not ("bin" or "obj"))
            .Where(file => Path.GetFileName(file) != "Bench.cs").ToList();
        Assert.Contains(files, file => Path.GetFileName(file) == "MainWindow.cs");
        var found = files
            .SelectMany(file => File.ReadLines(file).Select((line, i) => (line, at: $"{Path.GetFileName(file)}:{i + 1}")))
            .Where(l => LiteralLook().IsMatch(l.line))
            .Select(l => $"{l.at} {l.line.Trim()}");
        Assert.Empty(found);
    }
}
