namespace AIIDE.Tests;

public sealed class MarkdownParserTests
{
    [Fact]
    public void MarkdownParser_ParsesHeadingsFencedCodeListsDividersAndInlines()
    {
        const string markdown = """
            ### 🚀 Running the Project

            ```powershell
            .\run.ps1
            .\run.ps1 -Configuration Release
            ```

            The script:
            1. Runs `npm ci` to install Monaco + [xterm](https://xtermjs.org)
            2. **Model-agnostic memory** — *fast* and clean

            ---
            > Tip: Check your settings anytime.
            """;

        var blocks = MarkdownParser.Parse(markdown);

        Assert.Collection(blocks,
            b =>
            {
                var heading = Assert.IsType<MarkdownHeadingBlock>(b);
                Assert.Equal(3, heading.Level);
                var text = Assert.IsType<MarkdownTextInline>(Assert.Single(heading.Inlines));
                Assert.Equal("🚀 Running the Project", text.Text);
            },
            b =>
            {
                var code = Assert.IsType<MarkdownCodeBlock>(b);
                Assert.Equal("powershell", code.Language);
                Assert.Contains(@".\run.ps1 -Configuration Release", code.Code);
            },
            b => Assert.IsType<MarkdownParagraphBlock>(b),
            b =>
            {
                var list = Assert.IsType<MarkdownListBlock>(b);
                Assert.Equal(2, list.Items.Count);
                Assert.Equal("1.", list.Items[0].Marker);
                Assert.Contains(list.Items[0].Inlines, i => i is MarkdownCodeInline { Code: "npm ci" });
                Assert.Contains(list.Items[0].Inlines, i => i is MarkdownLinkInline { Label: "xterm", Url: "https://xtermjs.org" });
                Assert.Contains(list.Items[1].Inlines, i => i is MarkdownTextInline { Bold: true, Text: "Model-agnostic memory" });
                Assert.Contains(list.Items[1].Inlines, i => i is MarkdownTextInline { Italic: true, Text: "fast" });
            },
            b => Assert.IsType<MarkdownThematicBreakBlock>(b),
            b =>
            {
                var quote = Assert.IsType<MarkdownQuoteBlock>(b);
                var text = Assert.IsType<MarkdownTextInline>(Assert.Single(quote.Inlines));
                Assert.Equal("Tip: Check your settings anytime.", text.Text);
            });
    }

    [Fact]
    public void MarkdownParser_HandlesUnclosedCodeFenceAndTablesGracefully()
    {
        const string markdown = """
            | Provider | Transport |
            | --- | --- |
            | `Ollama` | **ngrok** |

            ```python
            print("unclosed")
            """;

        var blocks = MarkdownParser.Parse(markdown);

        Assert.Equal(2, blocks.Count);
        var table = Assert.IsType<MarkdownTableBlock>(blocks[0]);
        Assert.Equal(2, table.Headers.Count);
        Assert.Single(table.Rows);
        Assert.IsType<MarkdownCodeInline>(Assert.Single(table.Rows[0][0]));
        Assert.IsType<MarkdownTextInline>(Assert.Single(table.Rows[0][1]));

        var code = Assert.IsType<MarkdownCodeBlock>(blocks[1]);
        Assert.Equal("python", code.Language);
        Assert.Equal("print(\"unclosed\")", code.Code);
    }
}
