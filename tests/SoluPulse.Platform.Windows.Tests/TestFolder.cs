using System.Diagnostics;

namespace SoluPulse.Platform.Windows.Tests;

/// <summary>Un dossier temporaire où poser des jonctions, supprimé sans jamais les traverser.</summary>
internal sealed class TestFolder : IDisposable
{
    private readonly List<string> _links = [];

    public string Path { get; } = Directory.CreateDirectory(System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"solupulse-{Guid.NewGuid():N}")).FullName;

    public string Folder(params string[] segments) => Directory.CreateDirectory(At(segments)).FullName;

    public string At(params string[] segments) => System.IO.Path.Combine([Path, .. segments]);

    public string File(string content, params string[] segments)
    {
        var path = At(segments);
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path)!);
        System.IO.File.WriteAllText(path, content);
        return path;
    }

    public string Junction(string target, params string[] segments)
    {
        var link = At(segments);
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(link)!);
        using var process = Process.Start(new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{link}\" \"{target}\"") { CreateNoWindow = true, RedirectStandardOutput = true })!;
        process.WaitForExit();
        Assert.True(System.IO.File.GetAttributes(link).HasFlag(FileAttributes.ReparsePoint));
        _links.Add(link);
        return link;
    }

    public void Dispose()
    {
        // Les jonctions d'abord, pour ne jamais supprimer à travers elles.
        _links.ForEach(Directory.Delete);
        Directory.Delete(Path, recursive: true);
    }
}
