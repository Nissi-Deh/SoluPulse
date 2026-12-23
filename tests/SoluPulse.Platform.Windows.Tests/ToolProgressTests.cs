using System.Diagnostics;
using SoluPulse.Platform.Windows.Interop;

namespace SoluPulse.Platform.Windows.Tests;

/// <summary>Le pourcentage que DISM, SFC et CHKDSK écrivent dans leur sortie, lu pendant qu'ils travaillent.</summary>
public sealed class ToolProgressTests
{
    [Theory]
    [InlineData("[==========62.3%====           ]", 62.3)]
    [InlineData("[=    3.8%    ]\r[==   10.0%    ]\r[===  17.5%    ]", 17.5)]
    [InlineData("Avancement : 62,3 %", 62.3)]
    [InlineData("étape : 21% ; total : 12%", 12)]
    [InlineData("[====100.0%====]", 100)]
    [InlineData("0%", 0)]
    public void TheLastPercentageWrittenIsRead(string text, double expected) => Assert.Equal(expected, SystemTools.Percent(text));

    /// <summary>SFC écrit en UTF-16 : lu dans la page de code de la console, chaque lettre est suivie d'un zéro.</summary>
    [Theory]
    [InlineData("La vérification 35 % est terminée.")]
    [InlineData("La vérification est à 35% terminée.")]
    [InlineData("Verification 35% complete.")]
    public void TheZerosWrittenBySfcAreIgnored(string text) =>
        Assert.Equal(35, SystemTools.Percent(string.Concat(text.Select(c => $"{c}\0"))));

    [Theory]
    [InlineData("")]
    [InlineData("Version de l'image : 10.0.26100.1")]
    [InlineData("%")]
    [InlineData("101%")]
    [InlineData("150,5 %")]
    [InlineData("1234%")]
    [InlineData("1012%")] // Pas 12 %.
    [InlineData("1234 %")]
    public void AnythingElseIsNotAPercentage(string text) => Assert.Null(SystemTools.Percent(text));

    /// <summary>« echo » écrit 12.5 %, puis ping travaille une minute : le pourcentage doit arriver bien avant la fin.</summary>
    [Fact]
    public async Task ThePercentageArrivesWhileTheToolIsStillWorking()
    {
        using var source = new CancellationTokenSource();
        var progress = new Recorder();
        var run = SystemTools.RunAsync(Command("echo 12.5%&ping.exe -n 60 127.0.0.1"), TimeSpan.FromMinutes(2), source.Token, progress: progress);
        try
        {
            Assert.Equal(12.5, await progress.First.WaitAsync(TimeSpan.FromSeconds(30)));
            Assert.False(run.IsCompleted);
        }
        finally
        {
            await source.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);
        }
    }

    /// <summary>« perte 0% » dans un Windows français, « 0% loss » en anglais.</summary>
    [Fact]
    public async Task ThePercentageOfARealToolIsRead()
    {
        var progress = new Recorder();

        var result = await SystemTools.RunAsync(Command("ping.exe -n 1 127.0.0.1"), TimeSpan.FromSeconds(30), default, progress: progress);

        Assert.True(result.Succeeded);
        Assert.Equal(0, await progress.First.WaitAsync(TimeSpan.FromSeconds(30)));
    }

    /// <summary>Bien plus que ce que contiennent le canal et le tampon de lecture.</summary>
    [Fact]
    public async Task ALongOutputIsReadWholeAndInOrder()
    {
        using var folder = new TestFolder();
        var text = string.Join("\r\n", Enumerable.Range(1, 20_000).Select(i => $"ligne {i}"));
        folder.File(text, "sortie.txt");
        var progress = new Recorder();

        var result = await SystemTools.RunAsync(Command($"type \"{folder.At("sortie.txt")}\""), TimeSpan.FromSeconds(30), default, progress: progress);

        Assert.True(result.Succeeded);
        Assert.Equal(text, result.Output);
        Assert.Empty(progress.Values);
    }

    private static ProcessStartInfo Command(string text) => new(Path.Combine(Environment.SystemDirectory, "cmd.exe"), $"/d /c \"{text}\"")
    {
        CreateNoWindow = true,
        RedirectStandardOutput = true,
        RedirectStandardError = true,
        WorkingDirectory = Environment.SystemDirectory,
    };

    /// <summary>Contrairement à <see cref="Progress{T}"/>, note chaque valeur tout de suite et dans l'ordre.</summary>
    private sealed class Recorder : IProgress<double>
    {
        private readonly TaskCompletionSource<double> _first = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<double> First => _first.Task;

        public List<double> Values { get; } = [];

        public void Report(double value)
        {
            Values.Add(value);
            _first.TrySetResult(value);
        }
    }

    [Fact]
    public void ANumberCutByTheWindowIsIgnored()
    {
        var text = new System.Text.StringBuilder("62.3%").Append('=', 510);

        Assert.Null(SystemTools.Percent(SystemTools.Tail(text)));
        Assert.Equal(62.3, SystemTools.Percent(SystemTools.Tail(text.Append("62.3%"))));
    }
}
