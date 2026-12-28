using CreatioHelper.ViewModels;
using Xunit;

namespace CreatioHelper.UnitTests;

public class CustomerIdChangeTests
{
    [Theory]
    [InlineData(null, "NEW", false)]
    [InlineData("CUST", "CUST", false)]
    [InlineData(" CUST ", "CUST", false)]
    [InlineData("CUST", "OTHER", true)]
    [InlineData("cust", "CUST", true)]
    [InlineData("", "CUST", true)]
    public void AsksOnlyWhenAReadValueDiffers(string? stored, string entered, bool expected)
    {
        Assert.Equal(expected, MainWindowViewModel.IsCustomerIdChanged(stored, entered));
    }
}
