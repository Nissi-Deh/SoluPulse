using SoluPulse.Platform.Windows.Interop;

namespace SoluPulse.Platform.Windows.Tests;

public sealed class UserProfilesTests
{
    [Theory]
    [InlineData("S-1-5-21-1004336348-1177238915-682003330-1001", true)] // Compte local ou de domaine.
    [InlineData("S-1-12-1-3141592653-1234567890-2718281828-987654321", true)] // Compte Microsoft Entra ID.
    [InlineData("S-1-5-18", false)] // SYSTEM.
    [InlineData("S-1-5-19", false)]
    [InlineData("S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464", false)] // Compte de service.
    [InlineData("S-1-5-96-0-1", false)]
    [InlineData("S-1-5-21-1004336348-1177238915-682003330-1001_Classes", false)]
    [InlineData("S-1-12-1-3141592653-1234567890-2718281828-987654321_Classes", false)]
    [InlineData("S-1-5-21-", false)]
    [InlineData(@"S-1-5-21-1-2-3-1001\Software", false)]
    [InlineData("S-1-5-21-1-2-3-1001\n", false)]
    [InlineData(".DEFAULT", false)]
    [InlineData("", false)]
    public void OnlyPeopleAreAccepted(string sid, bool expected) => Assert.Equal(expected, UserProfiles.IsPerson(sid));
}
