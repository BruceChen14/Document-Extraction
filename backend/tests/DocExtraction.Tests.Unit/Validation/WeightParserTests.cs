using DocExtraction.Application.Validation;
using Xunit;

namespace DocExtraction.Tests.Unit.Validation;

public class WeightParserTests
{
    [Theory]
    [InlineData("18500 KGS", 18500.0, "KG")]
    [InlineData("18,500.5 KG", 18500.5, "KG")]
    [InlineData("18.5 MT", 18500.0, "MT")]
    [InlineData("20 TONNES", 20000.0, "MT")]
    [InlineData("1000 LBS", 453.592, "LB")]
    [InlineData("42000 KGS", 42000.0, "KG")] // Must NOT hardcode a 35,000 kg limit!
    public void Parse_ValidWeights_ShouldConvertToKg(string raw, double expectedKg, string expectedUnit)
    {
        var res = WeightParser.Parse(raw);
        Assert.True(res.Success, res.ErrorMessage);
        Assert.Equal(expectedUnit, res.NormalizedUnit);
        Assert.Equal(expectedKg, res.WeightKg!.Value, precision: 3);
    }

    [Theory]
    [InlineData("18500")]          // Missing unit
    [InlineData("18500 XYZ")]      // Unsupported unit
    [InlineData("0 KGS")]          // Zero weight
    [InlineData("-500 KGS")]       // Negative weight
    [InlineData("APPROX HEAVY")]   // Non-numeric
    [InlineData("")]
    public void Parse_InvalidWeights_ShouldFail(string raw)
    {
        var res = WeightParser.Parse(raw);
        Assert.False(res.Success);
        Assert.NotNull(res.ErrorMessage);
    }
}
