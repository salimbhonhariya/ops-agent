using System.Text.RegularExpressions;
using OpsAgent.Shared;

namespace OpsAgent.Api;

public sealed record Section(string Heading, string Text);

public sealed record LibraryDocument(
    string Id, string Title, string Owner, string Category, string Version, string LastReviewed,
    IReadOnlyList<string> Tags, IReadOnlyList<Section> Sections)
{
    public Source ToSource(Section s) => new(Id, Title, s.Heading, s.Text, Version);
}

public sealed record DocumentState(DocumentStatus Status, string Reason);

/// <summary>
/// The knowledge base: sample documents built into the app, with keyword search.
/// To use real content, replace this class (for example with Azure AI Search) and keep its methods.
/// </summary>
public sealed partial class Library(IJsonStore store)
{
    private static readonly Dictionary<string, LibraryDocument> Documents = Load();

    private static readonly HashSet<string> StopWords =
    [
        "a", "an", "and", "are", "as", "at", "be", "can", "do", "does", "for", "from", "how", "i", "if", "in", "is", "it", "me", "my",
        "of", "on", "or", "our", "that", "the", "then", "there", "this", "to", "we", "what", "when", "where", "which", "who", "why",
        "will", "with", "you", "your", "about", "should", "please", "tell", "long", "often", "many", "much",
    ];

    private static readonly Dictionary<string, double> Rarity = MeasureRarity();

    [GeneratedRegex("[a-z0-9]+")] private static partial Regex Word();

    public static string StateKey(string id) => $"documents/{id}";

    public LibraryDocument? Find(string id) => Documents.GetValueOrDefault(id);

    public async Task<DocumentState> GetStateAsync(string id, CancellationToken ct) =>
        (await store.GetAsync<DocumentState>(StateKey(id), ct))?.Value ?? new DocumentState(DocumentStatus.Published, "");

    public async Task<SearchResponse> SearchAsync(string query, int top, CancellationToken ct)
    {
        var terms = Terms(query).ToHashSet();
        var ranked = Documents.Values
            .SelectMany(d => d.Sections.Select(s => (Doc: d, Section: s, Score: Score(terms, d, s))))
            .Where(x => x.Score > 0)
            .OrderByDescending(x => x.Score).ThenBy(x => x.Doc.Id, StringComparer.Ordinal);

        var sources = new List<Source>();
        var archived = new Dictionary<string, bool>();
        foreach (var hit in ranked)
        {
            if (!archived.TryGetValue(hit.Doc.Id, out var hidden))
                archived[hit.Doc.Id] = hidden = (await GetStateAsync(hit.Doc.Id, ct)).Status == DocumentStatus.Archived;
            if (!hidden) sources.Add(hit.Doc.ToSource(hit.Section));
            if (sources.Count == top) break;
        }
        return new SearchResponse(query, sources);
    }

    private static double Score(HashSet<string> terms, LibraryDocument d, Section s)
    {
        var body = Terms(s.Text).ToHashSet();
        var heading = Terms(s.Heading).ToHashSet();
        var about = About(d);
        return terms.Sum(t => Rarity.GetValueOrDefault(t) * ((body.Contains(t) ? 1 : 0) + (heading.Contains(t) ? 1.5 : 0) + (about.Contains(t) ? 1 : 0)));
    }

    private static HashSet<string> About(LibraryDocument d) => [.. Terms($"{d.Title} {string.Join(' ', d.Tags)}")];

    /// <summary>Words found in few sections say more about what someone is looking for.</summary>
    private static Dictionary<string, double> MeasureRarity()
    {
        var sections = Documents.Values.SelectMany(d => d.Sections.Select(s => Terms($"{s.Heading} {s.Text}").Concat(About(d)).ToHashSet())).ToList();
        return sections.SelectMany(s => s).GroupBy(t => t).ToDictionary(g => g.Key, g => Math.Log(1 + (double)sections.Count / g.Count()));
    }

    private static IEnumerable<string> Terms(string text) => Word().Matches(text.ToLowerInvariant())
        .Select(m => m.Value).Where(w => !StopWords.Contains(w))
        .Select(w => w.Length > 3 && w.EndsWith('s') && !w.EndsWith("ss") ? w[..^1] : w);

    private static Dictionary<string, LibraryDocument> Load()
    {
        var assembly = typeof(Library).Assembly;
        return assembly.GetManifestResourceNames().Where(n => n.EndsWith(".md")).Select(name =>
        {
            using var reader = new StreamReader(assembly.GetManifestResourceStream(name)!);
            var parts = reader.ReadToEnd().ReplaceLineEndings("\n").Split("---\n", 3);
            var fields = parts[1].Split('\n', StringSplitOptions.RemoveEmptyEntries)
                .Select(l => l.Split(": ", 2)).ToDictionary(p => p[0], p => p[1].Trim());
            var sections = ("\n" + parts[2]).Split("\n## ", StringSplitOptions.RemoveEmptyEntries)
                .Select(s => s.Split('\n', 2)).Select(p => new Section(p[0].Trim(), p[1].Trim())).ToList();
            return new LibraryDocument(fields["id"], fields["title"], fields["owner"], fields["category"], fields["version"],
                fields["lastReviewed"], fields["tags"].Split(", "), sections);
        }).ToDictionary(d => d.Id);
    }
}
