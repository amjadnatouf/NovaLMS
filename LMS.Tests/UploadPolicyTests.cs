using Domain.Models.Exceptions;
using LMS.Infrastructure.Storage;
using Microsoft.AspNetCore.Http;

namespace LMS.Tests;

public class UploadPolicyTests
{
    private static IFormFile File(string name, long length = 100, string browserContentType = "application/octet-stream")
    {
        var stream = new MemoryStream(new byte[Math.Min(length, 16)]);
        return new FormFile(stream, 0, length, "file", name)
        {
            Headers = new HeaderDictionary(),
            ContentType = browserContentType
        };
    }

    [Theory]
    [InlineData("notes.pdf", "application/pdf")]
    [InlineData("photo.JPG", "image/jpeg")]
    [InlineData("report.docx", "application/vnd.openxmlformats-officedocument.wordprocessingml.document")]
    [InlineData("readme.md", "text/markdown")]
    public void Accepts_allowed_types_and_sets_content_type_from_extension(string name, string expected)
    {
        Assert.Equal(expected, UploadPolicy.Validate(File(name)));
    }

    [Fact]
    public void Ignores_the_content_type_the_browser_claims()
    {
        // A file named .png but claiming to be SVG is stored as PNG, never as SVG.
        Assert.Equal("image/png", UploadPolicy.Validate(File("x.png", browserContentType: "image/svg+xml")));
    }

    [Theory]
    [InlineData("drawing.svg")]
    [InlineData("page.html")]
    [InlineData("page.htm")]
    [InlineData("script.js")]
    [InlineData("data.xml")]
    [InlineData("setup.exe")]
    [InlineData("no-extension")]
    public void Rejects_types_that_can_run_script_or_are_unknown(string name)
    {
        Assert.Throws<BadRequestException>(() => UploadPolicy.Validate(File(name)));
    }

    [Fact]
    public void Rejects_empty_files()
    {
        Assert.Throws<BadRequestException>(() => UploadPolicy.Validate(File("empty.pdf", length: 0)));
    }

    [Fact]
    public void Rejects_files_over_the_size_limit()
    {
        Assert.Throws<BadRequestException>(() => UploadPolicy.Validate(File("big.pdf", length: UploadPolicy.MaxFileBytes + 1)));
    }

    [Fact]
    public void Accepts_a_file_exactly_at_the_size_limit()
    {
        Assert.Equal("application/pdf", UploadPolicy.Validate(File("max.pdf", length: UploadPolicy.MaxFileBytes)));
    }
}
