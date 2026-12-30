using System.Text.Json;
using System.Text.Json.Nodes;

namespace Quixote.Host;

public sealed record TemplateCard(string Name, string UseWhen, IReadOnlyList<string> Tags);

/// <summary>
/// Ready-made window templates, one folder each. Agents search them by plain words and send only data.
/// </summary>
public sealed class WindowTemplates
{
  private sealed record Entry(TemplateCard Card, string[] Required, JsonObject Example, string Html, bool KeepState);

  private readonly SortedDictionary<string, Entry> _entries = new(StringComparer.Ordinal);
  private readonly string _shared = string.Empty;

  public WindowTemplates(string root)
  {
    if (!Directory.Exists(root))
    {
      return;
    }

    _shared = $"<style>\n{File.ReadAllText(Path.Combine(root, "_shared", "base.css"))}</style>\n" +
              $"<script>\n{File.ReadAllText(Path.Combine(root, "_shared", "base.js"))}</script>\n";

    foreach (var folder in Directory.GetDirectories(root))
    {
      var name = Path.GetFileName(folder);
      if (name.StartsWith('_') || ReservedWindows.IsReserved(name))
      {
        continue;
      }

      try
      {
        var card = JsonNode.Parse(File.ReadAllText(Path.Combine(folder, "card.json")))!;
        string[] Strings(string key) => card[key]!.AsArray().Select(n => n!.GetValue<string>()).ToArray();
        _entries[name] = new Entry(
          new TemplateCard(name, card["useWhen"]!.GetValue<string>(), Strings("tags")),
          Strings("required"),
          JsonNode.Parse(File.ReadAllText(Path.Combine(folder, "example.json")))!.AsObject(),
          File.ReadAllText(Path.Combine(folder, "template.html")),
          card["keepState"]?.GetValue<bool>() ?? false);
      }
      catch (Exception error) when (error is IOException or JsonException or NullReferenceException or InvalidOperationException)
      {
        // One broken template must not stop the app.
        Console.Error.WriteLine($"Skipped window template '{name}': {error.Message}");
      }
    }
  }

  public IReadOnlyCollection<string> Names => _entries.Keys;

  /// <summary>Best three matches by shared words; with no words, the first ten cards.</summary>
  public IReadOnlyList<TemplateCard> Search(string? query)
  {
    var words = Words(query ?? string.Empty);
    if (words.Length == 0)
    {
      return _entries.Values.Select(e => e.Card).Take(10).ToList();
    }

    return _entries.Values
      .Select(e =>
      {
        var strong = Words($"{e.Card.Name} {string.Join(' ', e.Card.Tags)}");
        var weak = Words(e.Card.UseWhen);
        return (e.Card, Score: words.Sum(w => strong.Contains(w) ? 3 : weak.Contains(w) ? 1 : 0));
      })
      .Where(m => m.Score > 0)
      .OrderByDescending(m => m.Score)
      .Take(3)
      .Select(m => m.Card)
      .ToList();
  }

  public (TemplateCard Card, IReadOnlyList<string> Required, JsonObject Example) Describe(string name)
  {
    var entry = Find(name);
    return (entry.Card, entry.Required, entry.Example);
  }

  /// <summary>Whether the user's window state outlives data updates (the template reconciles it itself).</summary>
  public bool KeepsState(string name) => Find(name).KeepState;

  /// <summary>Checks the data against the example and returns the window HTML.</summary>
  public string Compose(string name, JsonObject data)
  {
    var entry = Find(name);
    foreach (var key in entry.Required)
    {
      // An empty table is fine to show; a question with no choices is not.
      if (data[key] is null || (key is not ("rows" or "columns") && data[key] is JsonArray { Count: 0 }))
      {
        throw new ArgumentException($"Template '{name}' needs '{key}'. See `qx win template {name}`.");
      }
    }

    foreach (var (key, value) in data)
    {
      if (!entry.Example.ContainsKey(key))
      {
        throw new ArgumentException($"Template '{name}' has no '{key}'. See `qx win template {name}`.");
      }

      if (value is not null && entry.Example[key] is { } expected)
      {
        RequireSameKind(key, expected, value);
      }
    }

    return _shared + entry.Html;
  }

  private static void RequireSameKind(string path, JsonNode expected, JsonNode actual)
  {
    var kind = expected.GetValueKind();
    if (actual.GetValueKind() != kind)
    {
      throw new ArgumentException($"'{path}' must be a JSON {kind.ToString().ToLowerInvariant()}.");
    }

    if (expected is JsonArray { Count: > 0 } shape && shape[0] is { } item)
    {
      var i = 0;
      foreach (var element in actual.AsArray())
      {
        // Table cells may be text or numbers; only containers are strict.
        if (item is JsonObject or JsonArray)
        {
          if (element is null)
          {
            throw new ArgumentException($"'{path}[{i}]' must not be null.");
          }

          RequireSameKind($"{path}[{i}]", item, element);

          if (element is JsonObject named && string.IsNullOrWhiteSpace((named["label"] ?? named["id"])?.ToString()))
          {
            throw new ArgumentException($"'{path}[{i}]' needs a 'label'.");
          }
        }

        i++;
      }
    }
  }

  private Entry Find(string name)
  {
    if (ReservedWindows.IsReserved(name))
    {
      throw new ArgumentException($"Window type '{name}' is reserved and cannot be used as a template.");
    }

    return _entries.TryGetValue(name, out var entry)
      ? entry
      : throw new KeyNotFoundException($"Template '{name}' not found. Try `qx win templates <words>`.");
  }

  private static string[] Words(string text) =>
    text.ToLowerInvariant()
      .Split([' ', ',', '.', ';', ':', '-', '_', '/', '?', '!'], StringSplitOptions.RemoveEmptyEntries)
      .Where(w => w.Length > 2 && w is not ("the" or "and" or "for" or "with" or "show" or "user"))
      .Select(w => w.Length > 3 ? w.TrimEnd('s') : w)
      .Distinct()
      .ToArray();
}
