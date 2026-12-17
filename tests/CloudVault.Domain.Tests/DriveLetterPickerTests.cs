using CloudVault.Core.Domain.Config;
using Xunit;
namespace CloudVault.Domain.Tests;

public class DriveLetterPickerTests
{
    [Fact] public void Z_taken_falls_back_to_next_preferred() =>
        Assert.Equal("Y:", DriveLetterPicker.Choose(["Z:", "Y:", "X:"], ["C:", "D:", "Z:"]));

    [Fact] public void Saved_letter_wins_when_free() =>
        Assert.Equal("V:", DriveLetterPicker.Choose(["V:", "Z:", "Y:"], ["C:", "Z:"]));

    [Fact] public void Never_returns_a_used_letter_even_if_preferred() =>
        Assert.Equal("X:", DriveLetterPicker.Choose(["Z:", "Y:"], ["z", "Y:", "C:"]));

    [Fact] public void All_preferred_taken_scans_downwards_from_Z() =>
        Assert.Equal("W:", DriveLetterPicker.Choose(["Z:"], ["Z:", "Y:", "X:"]));

    [Fact] public void Skips_A_B_C_and_returns_null_when_everything_taken()
    {
        var all = Enumerable.Range('A', 26).Select(c => ((char)c).ToString());
        Assert.Null(DriveLetterPicker.Choose(["Z:"], all));
        Assert.Equal("D:", DriveLetterPicker.Choose(["A:", "B:"], ["Z:", "Y:", "X:", "W:", "V:", "U:", "T:", "S:", "R:", "Q:", "P:", "O:", "N:", "M:", "L:", "K:", "J:", "I:", "H:", "G:", "F:", "E:"]));
    }
}
