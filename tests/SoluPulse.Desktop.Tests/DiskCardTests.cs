using SoluPulse.Contracts;
using SoluPulse.Desktop.ViewModels;

namespace SoluPulse.Desktop.Tests;

/// <summary>Un test réussi et un disque « à surveiller » ne doivent pas sembler se contredire.</summary>
public sealed class DiskCardTests
{
    [Theory]
    [InlineData(DiskCondition.Attention, DiskCondition.Bon, DiskTestState.Terminee, true)]
    [InlineData(DiskCondition.Mauvais, DiskCondition.Bon, DiskTestState.Terminee, true)]
    [InlineData(DiskCondition.Bon, DiskCondition.Bon, DiskTestState.Terminee, false)]
    [InlineData(DiskCondition.Attention, DiskCondition.Mauvais, DiskTestState.Terminee, false)]
    [InlineData(DiskCondition.Attention, DiskCondition.Bon, DiskTestState.EnCours, false)]
    [InlineData(DiskCondition.Mauvais, DiskCondition.Bon, DiskTestState.Annulee, false)]
    public void APassedTestDoesNotHideTheHistory(DiskCondition health, DiskCondition verdict, DiskTestState state, bool note)
    {
        var card = new DiskCard(new ExternalDiskInfo { Model = "Disque", Health = health });

        card.Apply(new DiskTestInfo { State = state, Verdict = verdict, Kind = DiskTestKind.SurfaceRapide, Result = "Aucune zone illisible." });

        Assert.Equal(note, card.HasTestNote);
        if (state == DiskTestState.Terminee && verdict == DiskCondition.Bon)
        {
            Assert.Equal("Test réussi", card.TestVerdict);
        }

        card.Apply(null);
        Assert.False(card.HasTestNote);
    }
}
