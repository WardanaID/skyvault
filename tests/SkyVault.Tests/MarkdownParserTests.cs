using SkyVault.Core.Markdown;
using Xunit;

namespace SkyVault.Tests;

public sealed class MarkdownParserTests
{
    [Fact]
    public void Parse_GitHubFullChangelogLine_ParsesBoldAndBareAutolink()
    {
        const string md = "**Full Changelog**: https://github.com/WardanaID/skyvault/commits/v1.0.1";

        var blocks = MarkdownParser.Parse(md);

        var para = Assert.Single(blocks) as MarkdownParagraphBlock;
        Assert.NotNull(para);
        Assert.Equal(3, para!.Inlines.Count);

        var bold = Assert.IsType<MarkdownBoldInline>(para.Inlines[0]);
        var boldText = Assert.IsType<MarkdownTextInline>(Assert.Single(bold.Children));
        Assert.Equal("Full Changelog", boldText.Text);

        var colon = Assert.IsType<MarkdownTextInline>(para.Inlines[1]);
        Assert.Equal(": ", colon.Text);

        var link = Assert.IsType<MarkdownLinkInline>(para.Inlines[2]);
        Assert.Equal("https://github.com/WardanaID/skyvault/commits/v1.0.1", link.Url);
    }

    [Fact]
    public void Parse_CompareUrlWithTripleDotsAndTrailingPunctuation_PreservesCompareRangeAndTrimsPeriod()
    {
        const string md = "Lihat https://github.com/WardanaID/skyvault/compare/v1.0.0...v1.0.1.";

        var blocks = MarkdownParser.Parse(md);
        var para = Assert.IsType<MarkdownParagraphBlock>(Assert.Single(blocks));

        Assert.Equal(3, para.Inlines.Count);
        var link = Assert.IsType<MarkdownLinkInline>(para.Inlines[1]);
        Assert.Equal("https://github.com/WardanaID/skyvault/compare/v1.0.0...v1.0.1", link.Url);

        var trailingDot = Assert.IsType<MarkdownTextInline>(para.Inlines[2]);
        Assert.Equal(".", trailingDot.Text);
    }

    [Fact]
    public void Parse_IntrawordUnderscoresInInstallerFileName_AreNotTreatedAsItalics()
    {
        const string md = "Unduh SkyVault_Setup_win_x64.exe dan _catatan_ resmi.";

        var inlines = MarkdownParser.ParseInlines(md);

        Assert.Equal(3, inlines.Count);
        var firstText = Assert.IsType<MarkdownTextInline>(inlines[0]);
        Assert.Contains("SkyVault_Setup_win_x64.exe", firstText.Text);

        var italic = Assert.IsType<MarkdownItalicInline>(inlines[1]);
        var italicText = Assert.IsType<MarkdownTextInline>(Assert.Single(italic.Children));
        Assert.Equal("catatan", italicText.Text);
    }

    [Fact]
    public void Parse_ReleaseNotesWithHeadingsListsTasksAlertsCodeAndTable_ParsesAllBlocks()
    {
        const string md = """
            <!-- Release notes generated automatically -->
            ## Perubahan pada SkyVault v1.0.1

            > [!IMPORTANT]
            > Pembaruan keamanan `SHA-256` wajib dipasang.

            - [x] Sinkronisasi otomatis `rclone`
            - [ ] Dukungan multi-akun tambahan
              - Sub-item bersarang dengan [PR #12](https://github.com/WardanaID/skyvault/pull/12)

            ```powershell
            SkyVault.exe --version
            ```

            | Komponen | Status |
            | :--- | :---: |
            | Installer | ~~Lama~~ Baru |

            ---
            """;

        var blocks = MarkdownParser.Parse(md);

        Assert.Equal(6, blocks.Count);

        var heading = Assert.IsType<MarkdownHeadingBlock>(blocks[0]);
        Assert.Equal(2, heading.Level);

        var alert = Assert.IsType<MarkdownQuoteBlock>(blocks[1]);
        Assert.Equal(MarkdownAlertKind.Important, alert.AlertKind);
        Assert.Single(alert.Blocks);

        var list = Assert.IsType<MarkdownListBlock>(blocks[2]);
        Assert.False(list.IsOrdered);
        Assert.Equal(2, list.Items.Count);
        Assert.Equal(true, list.Items[0].TaskChecked);
        Assert.Equal(false, list.Items[1].TaskChecked);
        var nestedList = Assert.IsType<MarkdownListBlock>(Assert.Single(list.Items[1].SubBlocks));
        Assert.Single(nestedList.Items);

        var code = Assert.IsType<MarkdownCodeBlock>(blocks[3]);
        Assert.Equal("powershell", code.Language);
        Assert.Equal("SkyVault.exe --version", code.Code);

        var table = Assert.IsType<MarkdownTableBlock>(blocks[4]);
        Assert.Equal(2, table.Headers.Count);
        Assert.Equal(MarkdownTableAlignment.Left, table.Alignments[0]);
        Assert.Equal(MarkdownTableAlignment.Center, table.Alignments[1]);
        Assert.Single(table.Rows);
        Assert.Contains(table.Rows[0][1], i => i is MarkdownStrikethroughInline);

        Assert.IsType<MarkdownThematicBreakBlock>(blocks[5]);
    }
}
