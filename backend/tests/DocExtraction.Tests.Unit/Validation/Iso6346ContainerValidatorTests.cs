using DocExtraction.Application.Validation;
using Xunit;

namespace DocExtraction.Tests.Unit.Validation;

public class Iso6346ContainerValidatorTests
{
    [Theory]
    [InlineData("TGHU1234567", "TGHU1234567")]
    [InlineData("tghu 123456-7", "TGHU1234567")]
    [InlineData("CSQU3054383", "CSQU3054383")]
    [InlineData("MSCU7654329", "MSCU7654329")]
    public void Validate_ValidIso6346Containers_ShouldPass(string raw, string expectedNormalized)
    {
        var (isValid, normalized, err) = Iso6346ContainerValidator.Validate(raw);
        Assert.True(isValid, err);
        Assert.Equal(expectedNormalized, normalized);
        Assert.Null(err);
    }

    [Theory]
    [InlineData("TGHU1234568")] // Wrong check digit (should be 7)
    [InlineData("MSCU7654321")] // Wrong check digit (should be 9)
    [InlineData("ABC1234567")]  // Only 3 letters
    [InlineData("TGHU12345")]   // Too short
    [InlineData("")]
    public void Validate_InvalidContainers_ShouldFail(string raw)
    {
        var (isValid, _, err) = Iso6346ContainerValidator.Validate(raw);
        Assert.False(isValid);
        Assert.NotNull(err);
    }
}
