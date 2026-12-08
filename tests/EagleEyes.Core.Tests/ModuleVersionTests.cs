using EagleEyes.Contracts;

namespace EagleEyes.Core.Tests;

/// <summary>
/// <c>module_id@version</c> is how a detection is traced back to a build (provider requirement 9).
/// A token we cannot split is a detection we cannot trace, so it is rejected.
/// </summary>
public class ModuleVersionTests
{
    [Theory]
    [InlineData("person-detector@2.3.1", "person-detector", "2.3.1")]
    [InlineData("anpr@1.0.0-rc.4", "anpr", "1.0.0-rc.4")]
    [InlineData("  ppe@7  ", "ppe", "7")]
    public void A_well_formed_token_splits_into_module_and_version(string value, string moduleId, string version)
    {
        var parsed = ModuleVersion.Parse(value);

        Assert.Equal(moduleId, parsed.ModuleId);
        Assert.Equal(version, parsed.Version);
    }

    [Fact]
    public void The_parsed_value_renders_back_to_the_wire_form()
    {
        Assert.Equal("person-detector@2.3.1", new ModuleVersion("person-detector", "2.3.1").ToString());
    }

    [Theory]
    [InlineData("person-detector")]
    [InlineData("2.3.1")]
    [InlineData("a@b@c")]
    [InlineData("@2.3.1")]
    [InlineData("person-detector@")]
    [InlineData("@")]
    [InlineData("")]
    [InlineData(null)]
    public void A_token_that_cannot_be_split_is_rejected(string? value)
    {
        Assert.False(ModuleVersion.TryParse(value, "module_id_version", out var parsed, out var error));

        Assert.Equal(default(ModuleVersion), parsed);
        Assert.Equal("module_id_version", error!.Field);
        Assert.Contains("person-detector@2.3.1", error.Reason); // The message shows the shape expected.
    }

    [Fact]
    public void The_throwing_entry_point_names_the_field()
    {
        var ex = Assert.Throws<AiEventValidationException>(() => ModuleVersion.Parse("person-detector"));

        Assert.Contains("module_id_version", ex.Message);
    }
}
