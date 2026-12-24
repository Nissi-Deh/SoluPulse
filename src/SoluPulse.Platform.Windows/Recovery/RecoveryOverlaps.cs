namespace SoluPulse.Platform.Windows.Recovery;

/// <summary>
/// Deux fichiers supprimés au même endroit : le second a écrasé le premier avant d'être supprimé à son tour, et rien
/// ne dit lequel est encore entier.
/// </summary>
public static class RecoveryOverlaps
{
    private const int MaxExtents = 2_000_000;

    /// <returns>Pour chaque fichier, s'il partage une partie de sa place avec un autre.</returns>
    public static bool[] Find(ReadOnlySpan<DeletedFile> files) => Find(files, MaxExtents);

    /// <param name="maxExtents">Au-delà, les fichiers restants ne sont pas comparés : ils comptent comme partagés, par prudence.</param>
    internal static bool[] Find(ReadOnlySpan<DeletedFile> files, int maxExtents)
    {
        var shared = new bool[files.Length];
        var places = new List<(long Start, long End, int File)>();
        for (var i = 0; i < files.Length; i++)
        {
            if (files[i].Chance == RecoveryChance.Perdu)
            {
                continue;
            }

            if (files[i].Extents.Count > maxExtents - places.Count)
            {
                shared[i] = true;
                continue;
            }

            foreach (var extent in files[i].Extents)
            {
                if (extent.Offset >= 0)
                {
                    places.Add((extent.Offset, extent.Offset + extent.Length, i));
                }
            }
        }

        // Dans l'ordre du support, il suffit de comparer chaque morceau à celui qui va le plus loin parmi les précédents.
        places.Sort();
        long furthest = 0;
        var owner = -1;
        foreach (var (start, end, file) in places)
        {
            if (start < furthest && file != owner)
            {
                shared[file] = shared[owner] = true;
            }

            if (end > furthest)
            {
                (furthest, owner) = (end, file);
            }
        }

        return shared;
    }
}
