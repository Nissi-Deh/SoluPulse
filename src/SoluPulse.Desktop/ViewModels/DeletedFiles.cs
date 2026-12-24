using System.Collections;
using Avalonia.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using SoluPulse.Contracts;
using SoluPulse.Desktop.Services;

namespace SoluPulse.Desktop.ViewModels;

/// <summary>
/// Fichiers cochés. Ils sont retenus par leur numéro dans la recherche, à part de la liste affichée : changer de
/// filtre ou faire défiler ne perd aucune coche.
/// </summary>
public sealed class RecoverySelection
{
    private readonly Dictionary<int, RecoveryItem> _items = [];

    public int Count => _items.Count;

    public long TotalSize { get; private set; }

    public bool Contains(int index) => _items.ContainsKey(index);

    public void Add(RecoveryItem item)
    {
        if (_items.TryAdd(item.Index, item))
        {
            TotalSize += item.Size;
        }
    }

    public void Remove(int index)
    {
        if (_items.Remove(index, out var item))
        {
            TotalSize -= item.Size;
        }
    }

    public void Clear()
    {
        _items.Clear();
        TotalSize = 0;
    }

    /// <summary>Dans l'ordre de la recherche, qui suit à peu près celui du support : moins d'allers-retours pour un disque dur.</summary>
    public IReadOnlyList<RecoveryItem> ToList() => _items.Values.OrderBy(i => i.Index).ToList();
}

/// <summary>Ligne de la liste. Elle existe avant son contenu, qui arrive du service quand la ligne devient visible.</summary>
public sealed partial class DeletedFileRow(DeletedFileRows owner, int position) : ObservableObject
{
    private RecoveryItem? _item;

    internal DeletedFileRows Owner { get; } = owner;

    internal int Position { get; } = position;

    public RecoveryItem? Item => _item;

    public string Name { get; private set; } = "";

    /// <summary>Dossier d'origine nettoyé ; vide s'il est inconnu.</summary>
    public string Folder { get; private set; } = "";

    public string Size { get; private set; } = "";

    public string Date { get; private set; } = "";

    public string Chance { get; private set; } = "";

    public IBrush ChanceBrush { get; private set; } = Palette.InformationBrush;

    public bool IsLoaded => _item is not null;

    /// <summary>Le contenu d'un fichier perdu a été remplacé par autre chose : le copier donnerait un fichier inutilisable.</summary>
    public bool CanTick { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(AccessibleName))]
    private bool _ticked;

    /// <summary>Lu par un lecteur d'écran : la coche en fait partie, car la case n'est qu'un dessin.</summary>
    public string AccessibleName =>
        !IsLoaded ? "Chargement…"
        : string.Join(" · ", new[] { CanTick ? Ticked ? "Coché" : "Non coché" : "Impossible à copier", Name, Size, Date, Chance, Folder }.Where(p => p.Length > 0));

    internal void Fill(DeletedFileInfo file, bool ticked)
    {
        _item = ToItem(file);
        Name = RecoveryNames.File(file.Name);
        Folder = string.Join('\\', RecoveryNames.Folders(file.Folder));
        Size = Bytes.Text(_item.Size);
        Date = _item.ModifiedAt?.ToLocalTime().ToString("d", Loc.Culture) ?? "";
        (Chance, ChanceBrush) = file.Chance switch
        {
            RecoveryChance.Bonne => ("Bonne", Palette.OkBrush),
            RecoveryChance.Perdu => ("Perdu", Palette.UnknownBrush),
            _ => ("Partielle", Palette.AttentionBrush),
        };
        CanTick = IsCopyable(file);
        Ticked = ticked;
        OnPropertyChanged(string.Empty);
    }

    internal static bool IsCopyable(DeletedFileInfo file) => file.Chance != RecoveryChance.Perdu;

    internal static RecoveryItem ToItem(DeletedFileInfo file) =>
        new(file.Index, file.Name, file.Folder, Bytes.Safe(file.Size), Modified(file.ModifiedAt), Partial: file.Chance != RecoveryChance.Bonne);

    /// <summary>Une date écrite sur un support abîmé peut être impossible.</summary>
    private static DateTimeOffset? Modified(Google.Protobuf.WellKnownTypes.Timestamp? timestamp)
    {
        try
        {
            return timestamp?.ToDateTimeOffset() is { Year: > 1980 and < 2200 } date ? date : null;
        }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException)
        {
            return null;
        }
    }
}

/// <summary>
/// Résultats d'un filtre, tels que la liste virtualisée les demande : une recherche peut compter 200 000 fichiers, et
/// seules quelques pages de 500 sont en mémoire. La dernière page demandée est chargée d'abord : quand on tire la
/// barre de défilement d'un bout à l'autre, celles qu'on ne fait que traverser ne sont pas lues.
/// </summary>
public sealed class DeletedFileRows : IList, IReadOnlyList<DeletedFileRow>
{
    public const int PageSize = 500;
    private const int PagesKept = 8;

    private readonly Func<int, Task<DeletedFileList>> _load;
    private readonly RecoverySelection _selection;
    private readonly Action<Exception> _failed;

    /// <summary>De la plus ancienne à la plus récemment demandée.</summary>
    private readonly List<Page> _pages = [];
    private bool _loading;

    /// <param name="first">Première page, déjà lue pour connaître le nombre de résultats.</param>
    /// <param name="load">Lit une page à partir de la position donnée.</param>
    /// <param name="failed">Une page n'a pas pu être lue.</param>
    public DeletedFileRows(DeletedFileList first, RecoverySelection selection, Func<int, Task<DeletedFileList>> load, Action<Exception> failed)
    {
        _selection = selection;
        _load = load;
        _failed = failed;
        Count = Math.Max(0, first.Total);
        if (Count > 0)
        {
            Fill(Open(0), first);
        }
    }

    public int Count { get; }

    public DeletedFileRow this[int index]
    {
        get
        {
            ArgumentOutOfRangeException.ThrowIfNegative(index);
            ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(index, Count);
            var page = Open(index / PageSize);
            if (!page.Loaded)
            {
                _ = LoadAsync();
            }

            return page.Rows[index % PageSize];
        }
    }

    /// <summary>Remet les coches des lignes affichées d'accord avec la sélection.</summary>
    public void Sync()
    {
        foreach (var row in _pages.Where(p => p.Loaded).SelectMany(p => p.Rows))
        {
            row.Ticked = row.Item is { } item && _selection.Contains(item.Index);
        }
    }

    public int IndexOf(object? value) => value is DeletedFileRow row && ReferenceEquals(row.Owner, this) ? row.Position : -1;

    public IEnumerator<DeletedFileRow> GetEnumerator()
    {
        for (var i = 0; i < Count; i++)
        {
            yield return this[i];
        }
    }

    private Page Open(int number)
    {
        var position = _pages.FindIndex(p => p.Number == number);
        if (position == _pages.Count - 1 && position >= 0)
        {
            return _pages[position];
        }

        Page page;
        if (position >= 0)
        {
            page = _pages[position];
            _pages.RemoveAt(position);
        }
        else
        {
            var start = number * PageSize;
            page = new Page(number, Enumerable.Range(start, Math.Min(PageSize, Count - start)).Select(i => new DeletedFileRow(this, i)).ToArray());
        }

        _pages.Add(page);
        if (_pages.Count > PagesKept)
        {
            _pages.RemoveAt(0);
        }

        return page;
    }

    private async Task LoadAsync()
    {
        if (_loading)
        {
            return;
        }

        _loading = true;
        try
        {
            while (_pages.FindLast(p => !p.Loaded) is { } page)
            {
                Fill(page, await _load(page.Number * PageSize));
            }
        }
        catch (Exception ex)
        {
            // Les lignes vides seront redemandées au prochain défilement.
            _pages.RemoveAll(p => !p.Loaded);
            _failed(ex);
        }
        finally
        {
            _loading = false;
        }
    }

    private void Fill(Page page, DeletedFileList files)
    {
        page.Loaded = true;
        for (var i = 0; i < Math.Min(page.Rows.Length, files.Files.Count); i++)
        {
            page.Rows[i].Fill(files.Files[i], _selection.Contains(files.Files[i].Index));
        }
    }

    private sealed class Page(int number, DeletedFileRow[] rows)
    {
        public int Number { get; } = number;

        public DeletedFileRow[] Rows { get; } = rows;

        public bool Loaded { get; set; }
    }

    // La liste d'Avalonia demande une IList ; celle-ci se lit seulement.
    bool IList.IsFixedSize => true;

    bool IList.IsReadOnly => true;

    bool ICollection.IsSynchronized => false;

    object ICollection.SyncRoot => this;

    object? IList.this[int index]
    {
        get => this[index];
        set => throw new NotSupportedException();
    }

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

    bool IList.Contains(object? value) => IndexOf(value) >= 0;

    int IList.Add(object? value) => throw new NotSupportedException();

    void IList.Clear() => throw new NotSupportedException();

    void IList.Insert(int index, object? value) => throw new NotSupportedException();

    void IList.Remove(object? value) => throw new NotSupportedException();

    void IList.RemoveAt(int index) => throw new NotSupportedException();

    void ICollection.CopyTo(Array array, int index) => throw new NotSupportedException();
}
