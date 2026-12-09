using LMS.Infractructure.Extensions;

namespace LMS.Tests;

public class PagingTests
{
    [Theory]
    [InlineData(1, 10, 0, 10)]
    [InlineData(3, 20, 40, 20)]
    [InlineData(0, 10, 0, 10)]       // page below 1 is treated as the first page
    [InlineData(-5, 10, 0, 10)]
    [InlineData(1, 0, 0, 1)]         // page size below 1 becomes 1
    [InlineData(1, -3, 0, 1)]
    [InlineData(1, 9999, 0, 1000)]   // page size is capped
    [InlineData(1, int.MaxValue, 0, 1000)]
    public void Clamps_page_and_page_size(int page, int pageSize, int expectedSkip, int expectedTake)
    {
        var (skip, take) = QueryableExtensions.NormalizePaging(page, pageSize);

        Assert.Equal(expectedSkip, skip);
        Assert.Equal(expectedTake, take);
    }

    [Fact]
    public void Page_beyond_int_range_returns_no_offset_instead_of_overflowing()
    {
        var (skip, take) = QueryableExtensions.NormalizePaging(int.MaxValue, 1000);

        Assert.Null(skip);
        Assert.Equal(1000, take);
    }
}
