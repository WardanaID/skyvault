namespace SkyVault.Core.Markdown;

public enum MarkdownAlertKind
{
    Note,
    Tip,
    Important,
    Warning,
    Caution
}

public enum MarkdownTableAlignment
{
    Left,
    Center,
    Right
}

public abstract record MarkdownBlock;

public sealed record MarkdownHeadingBlock(
    int Level,
    IReadOnlyList<MarkdownInline> Inlines) : MarkdownBlock;

public sealed record MarkdownParagraphBlock(
    IReadOnlyList<MarkdownInline> Inlines) : MarkdownBlock;

public sealed record MarkdownCodeBlock(
    string Code,
    string? Language) : MarkdownBlock;

public sealed record MarkdownQuoteBlock(
    MarkdownAlertKind? AlertKind,
    IReadOnlyList<MarkdownBlock> Blocks) : MarkdownBlock;

public sealed record MarkdownListBlock(
    bool IsOrdered,
    IReadOnlyList<MarkdownListItem> Items) : MarkdownBlock;

public sealed record MarkdownListItem(
    int Number,
    bool? TaskChecked,
    IReadOnlyList<MarkdownInline> Inlines,
    IReadOnlyList<MarkdownBlock> SubBlocks);

public sealed record MarkdownTableBlock(
    IReadOnlyList<IReadOnlyList<MarkdownInline>> Headers,
    IReadOnlyList<MarkdownTableAlignment> Alignments,
    IReadOnlyList<IReadOnlyList<IReadOnlyList<MarkdownInline>>> Rows) : MarkdownBlock;

public sealed record MarkdownThematicBreakBlock() : MarkdownBlock;

public abstract record MarkdownInline;

public sealed record MarkdownTextInline(string Text) : MarkdownInline;

public sealed record MarkdownLineBreakInline() : MarkdownInline;

public sealed record MarkdownCodeInline(string Code) : MarkdownInline;

public sealed record MarkdownBoldInline(IReadOnlyList<MarkdownInline> Children) : MarkdownInline;

public sealed record MarkdownItalicInline(IReadOnlyList<MarkdownInline> Children) : MarkdownInline;

public sealed record MarkdownStrikethroughInline(IReadOnlyList<MarkdownInline> Children) : MarkdownInline;

public sealed record MarkdownLinkInline(
    IReadOnlyList<MarkdownInline> Label,
    string Url) : MarkdownInline;
