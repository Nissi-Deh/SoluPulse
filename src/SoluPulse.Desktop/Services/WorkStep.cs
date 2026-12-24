namespace SoluPulse.Desktop.Services;

/// <summary>Étape d'un travail lancé par l'application : ce qu'il fait, et son avancement de 0 à 100.</summary>
public readonly record struct WorkStep(string Text, double Percent);
