using CloudVault.Core.FileSystem;
using Xunit;
namespace CloudVault.FileSystem.Tests;

public class ShareNameTests
{
    [Theory]
    [InlineData("CloudVault", "CloudVault")]
    [InlineData("My Cloud Drive", "My-Cloud-Drive")]
    [InlineData("a/b\\c:d*e?f\"g<h>i|j", "a-b-c-d-e-f-g-h-i-j")]
    [InlineData("   ", "vault")]
    [InlineData(null, "vault")]
    public void Share_name_is_a_valid_unc_name(string? label, string expected) => Assert.Equal(expected, CloudVaultFileSystem.ShareName(label));

    [Fact] public void Prefix_uses_the_fixed_host_and_the_label_as_share() => Assert.Equal(@"\cloudvault\Work", CloudVaultFileSystem.PrefixFor("Work"));
}
