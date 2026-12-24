using SoluPulse.Core.Rules;

namespace SoluPulse.Core.Tests;

public sealed class AlertHandlingTests
{
    private static Rule RuleOn(params string[] metrics) => Rules.Load($"""
        id: T-001
        domaine: materiel
        titre: Test
        gravite: attention
        conditions:
          au_moins_un:
        {string.Join('\n', metrics.Select(m => $"    - {{ metrique: {m}, operateur: \">=\", seuil: 1 }}"))}
        cause_probable: Test
        explication_simple: Test
        """);

    private static Alert Open(Severity severity) =>
        new(Guid.NewGuid(), "T-001", "", HealthDomain.Materiel, severity, AlertState.Active, Measurements.T0, null, null);

    [Fact]
    public void OnlyRulesThatCountPastIncidentsHaveAWindow()
    {
        Assert.Equal(TimeSpan.FromDays(7), RuleOn("evenements.ecrans_bleus_7j").CounterWindow);
        Assert.Equal(TimeSpan.FromDays(30), RuleOn("evenements.a_24h", "evenements.b_30j").CounterWindow);
        Assert.Null(RuleOn("disque.systeme.espace_libre_pct").CounterWindow);
        Assert.Null(RuleOn("evenements.a_24h", "systeme.horloge_dans_le_passe").CounterWindow);
        Assert.Null(RuleOn("securite.defender.signatures_age_j").CounterWindow);
    }

    [Fact]
    public void ACriticalAlertComesBackAfterAWeekTheOthersStayIgnored()
    {
        Assert.Equal(Measurements.T0.AddDays(7), AlertHandling.Ignore(Open(Severity.Critique), Measurements.T0).Until);
        Assert.Null(AlertHandling.Ignore(Open(Severity.Attention), Measurements.T0).Until);
    }

    [Fact]
    public void AnOldIncidentThatLeavesTheWindowDoesNotHideANewOne()
    {
        var watched = new AlertHandling("T-001", "", AlertTreatment.EnObservation, Measurements.T0, null, new Dictionary<string, double> { ["x_7j"] = 3 });

        var (lower, returned) = watched.Observe(new Dictionary<string, double> { ["x_7j"] = 1 });
        Assert.False(returned);
        Assert.Equal(1, lower.Baseline["x_7j"]);

        // 2 est moins que les 3 du départ, mais c'est un incident de plus que la veille.
        Assert.True(lower.Observe(new Dictionary<string, double> { ["x_7j"] = 2 }).Returned);
        Assert.False(lower.Observe(new Dictionary<string, double>()).Returned);
    }

    [Fact]
    public void ARemovedDiskIsGoneButAFailedReadingIsNot()
    {
        var rule = RuleOn("disque_physique.*.secteurs_realloues");

        Assert.True(RuleEngine.IsGone(rule, "vieux", Measurements.Of(("disque_physique.neuf.secteurs_realloues", 0))));
        Assert.False(RuleEngine.IsGone(rule, "vieux", Measurements.Of(("disque_physique.neuf.secteurs_realloues", 0), ("disque_physique.vieux.etat_sante", 0))));
        Assert.False(RuleEngine.IsGone(rule, "vieux", Measurements.Of(("cpu.utilisation_pct", 5))));
        Assert.False(RuleEngine.IsGone(rule, "vieux", Measurements.Of(("disque_physique.vieux.secteurs_realloues", 9))));
    }

    [Fact]
    public void AClosedAlertReopensIfTheDiskComesBackBroken()
    {
        var rule = RuleOn("disque_physique.*.secteurs_realloues");
        var engine = new RuleEngine([rule]);
        var broken = Measurements.Of(("disque_physique.vieux.secteurs_realloues", 9));
        Assert.Single(engine.Evaluate(broken, Measurements.T0));

        Assert.Equal(TransitionKind.Closed, engine.Close("T-001", "vieux")!.Kind);
        Assert.Null(engine.Close("T-001", "vieux"));
        Assert.Equal(TransitionKind.Opened, Assert.Single(engine.Evaluate(broken, Measurements.T0)).Kind);
    }
}
