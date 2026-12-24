using System.Text.Json;
using System.Text.Json.Nodes;
using SoluPulse.Core.Corrections;

namespace SoluPulse.Platform.Windows;

/// <summary>
/// Un relevé qui contient des données personnelles, rangées par compte dès la collecte. Le service garde
/// tout ; <see cref="PersonalData"/> ne rend à chacun que ce qui le concerne.
/// </summary>
public sealed class PersonalSnapshot
{
    /// <summary>Marque du format : un relevé sans elle vient d'une version qui mélangeait les comptes.</summary>
    public int Portee { get; } = 1;

    /// <summary>Ce qui concerne le PC, visible par tous : une liste, ou des rubriques.</summary>
    public required object Machine { get; init; }

    /// <summary>Ce que Windows ne montre qu'aux administrateurs.</summary>
    public IReadOnlyDictionary<string, object?>? Administrateurs { get; init; }

    /// <summary>Les données de chaque compte, sous son SID, avec la même forme que <see cref="Machine"/>.</summary>
    public required IReadOnlyDictionary<string, object> Comptes { get; init; }

    /// <summary>Une liste dont chaque élément appartient au PC (sans SID) ou à un compte.</summary>
    internal static PersonalSnapshot Of<T>(IEnumerable<T> items, Func<T, string?> owner, Func<T, object> describe)
    {
        var groups = items.ToLookup(i => owner(i) ?? "");
        return new PersonalSnapshot
        {
            Machine = groups[""].Select(describe).ToList(),
            Comptes = groups.Where(g => g.Key.Length > 0).ToDictionary(g => g.Key, g => (object)g.Select(describe).ToList()),
        };
    }
}

/// <summary>
/// Ce qu'un compte a le droit de voir : les données du PC et les siennes. Un administrateur voit tout,
/// comme il le peut déjà dans Windows.
/// </summary>
public static class PersonalData
{
    public const string Applications = "applications";
    public const string OtherAccount = "un autre compte";

    /// <summary>Relevés rangés par compte. Une ancienne version sans cette séparation n'est pas montrée à un compte standard.</summary>
    private static readonly HashSet<string> Separated = new(StringComparer.Ordinal) { Applications, "demarrage", "menaces", "protection", "programmes_actifs" };

    /// <summary>Le relevé tel que l'appelant peut le voir, ou <c>null</c> s'il ne doit pas le recevoir.</summary>
    public static string? For(string kind, string json, CallerIdentity caller)
    {
        ArgumentNullException.ThrowIfNull(caller);
        if (!Separated.Contains(kind))
        {
            return json;
        }

        // Désinstaller le programme d'un autre compte n'est pas possible : même un administrateur n'a que les siens.
        var everyone = caller.Administrator && kind != Applications;
        JsonObject? snapshot;
        try
        {
            snapshot = JsonNode.Parse(json) as JsonObject;
        }
        catch (JsonException)
        {
            snapshot = null;
        }

        if (snapshot?["portee"] is null)
        {
            return everyone ? json : null;
        }

        var view = snapshot["machine"]?.DeepClone();
        if (everyone)
        {
            view = Merge(view, snapshot["administrateurs"]);
        }

        foreach (var (sid, data) in snapshot["comptes"] as JsonObject ?? [])
        {
            if (everyone || string.Equals(sid, caller.UserSid, StringComparison.OrdinalIgnoreCase))
            {
                view = Merge(view, data);
            }
        }

        return view?.ToJsonString();
    }

    /// <summary>
    /// La correction telle que l'appelant peut la voir. Celles d'un autre compte restent dans le journal, sans
    /// son nom ni le message, qui peut citer ses dossiers ; il ne pourrait pas les annuler.
    /// </summary>
    public static ExecutionRecord For(ExecutionRecord record, CallerIdentity caller)
    {
        ArgumentNullException.ThrowIfNull(record);
        ArgumentNullException.ThrowIfNull(caller);
        return caller.Administrator
            || record.Origin == ExecutionOrigin.Automatique
            || string.Equals(record.ValidatedBy.UserSid, caller.UserSid, StringComparison.OrdinalIgnoreCase)
                ? record
                : record with
                {
                    ValidatedBy = new CallerIdentity("", OtherAccount),
                    Parameters = new Dictionary<string, string>(),
                    Message = null,
                    Backup = null,
                };
    }

    /// <summary>Réunit deux relevés de même forme : les listes se suivent sans doublon, les rubriques se complètent.</summary>
    private static JsonNode? Merge(JsonNode? view, JsonNode? added)
    {
        switch (view, added)
        {
            case (_, null):
                return view;
            case (null, _):
                return added.DeepClone();
            case (JsonArray list, JsonArray more):
                foreach (var item in more.Where(m => !list.Any(l => l is JsonValue && JsonNode.DeepEquals(l, m))).ToList())
                {
                    list.Add(item?.DeepClone());
                }

                return list;
            case (JsonObject sections, JsonObject more):
                foreach (var (name, value) in more)
                {
                    // Un nœud n'a qu'un parent : il est détaché avant d'être complété.
                    var known = sections[name];
                    sections.Remove(name);
                    sections[name] = Merge(known, value);
                }

                return sections;
            default:
                return view;
        }
    }
}
