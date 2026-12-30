using System.Text.Json;
using System.Text.RegularExpressions;
using Quixote.Engine;

namespace Quixote.Host;

/// <summary>A chat as written to disk. <see cref="Title"/> is only set when the user named it.</summary>
public sealed record SavedChat(
  string Id,
  string? Title,
  DateTimeOffset UpdatedAt,
  string? ProviderId,
  string? ModelId,
  string? Cwd,
  string? SessionId,
  IReadOnlyList<ThreadMessage> Messages);

public sealed record ChatSummary(
  string Id,
  string Title,
  string Preview,
  DateTimeOffset UpdatedAt,
  int MessageCount,
  string Status,
  IReadOnlyList<ChatLine> Tail,
  PermissionRequest? Pending = null);

/// <summary>One of a chat's latest messages, shortened, so it can be read without opening the chat.</summary>
public sealed record ChatLine(string Id, string Role, string Text);

/// <summary>
/// Every conversation, each with its own agent. They are saved one file each, and at most
/// <see cref="MaxRunning"/> agents run at once.
/// </summary>
internal sealed partial class Chats : IAsyncDisposable
{
  public const int MaxRunning = 4;
  private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

  private sealed class Chat
  {
    public required AgentThreadService Service { get; init; }
    public string? Title { get; set; }
    public DateTimeOffset CreatedAt { get; init; } = DateTimeOffset.UtcNow;
    public DateTimeOffset LastUsed { get; set; }
  }

  private readonly Func<IProviderRuntime> _runtimeFactory;
  private readonly string? _framing;
  private readonly bool _allowAll;
  private readonly SharedWindows _windows;
  private readonly string? _directory;
  private readonly object _gate = new();
  private readonly object _saveGate = new();
  private readonly object _publishGate = new();
  // One start at a time, so two cannot both take the last free place.
  private readonly SemaphoreSlim _startGate = new(1, 1);
  private readonly Dictionary<string, Chat> _chats = new(StringComparer.Ordinal);
  private string _defaultId;
  private string _published = "";

  /// <param name="directory">Where chats are saved; null keeps them in memory only.</param>
  public Chats(Func<IProviderRuntime> runtimeFactory, string? framing, bool allowAll, SharedWindows windows, string? directory)
  {
    _runtimeFactory = runtimeFactory;
    _framing = framing;
    _allowAll = allowAll;
    _windows = windows;
    _directory = directory;

    var saved = LoadSaved().OrderByDescending(c => c.UpdatedAt).ToList();
    foreach (var chat in saved)
    {
      Add(chat);
    }

    _defaultId = saved.Count > 0 ? saved[0].Id : Add(null).Service.Id;
    // A window whose conversation was not saved stays on disk but is put in no chat, where it
    // would look like part of another conversation. Its agent can bring it back with a bump.
    _published = JsonSerializer.Serialize(List(), JsonOptions);
  }

  /// <summary>The chat requests mean when they name none: the latest one at startup.</summary>
  public AgentThreadService Default
  {
    get
    {
      lock (_gate) return _chats[_defaultId].Service;
    }
  }

  public string DefaultId
  {
    get
    {
      lock (_gate) return _defaultId;
    }
  }

  public AgentThreadService Get(string? id) =>
    string.IsNullOrEmpty(id)
      ? Default
      : Find(id) ?? throw new KeyNotFoundException($"Chat '{id}' not found.");

  public AgentThreadService? Find(string? id)
  {
    lock (_gate) return id is not null && _chats.TryGetValue(id, out var chat) ? chat.Service : null;
  }

  /// <summary>The chat that shows a window, if any does.</summary>
  public AgentThreadService? Showing(string windowId)
  {
    lock (_gate) return _chats.Values.Select(c => c.Service).FirstOrDefault(s => s.Shows(windowId));
  }

  /// <summary>Removes anchors for an explicitly closed window from every chat that holds one.</summary>
  public void RemoveWindowAnchors(string windowId)
  {
    AgentThreadService[] services;
    lock (_gate) services = [.. _chats.Values.Select(c => c.Service)];
    foreach (var service in services)
    {
      service.RemoveWindowAnchors(windowId);
    }
  }

  public IReadOnlyList<ChatSummary> List()
  {
    Chat[] chats;
    lock (_gate) chats = [.. _chats.Values];
    return [.. chats.Select(Summarize).OrderByDescending(c => c.UpdatedAt)];
  }

  public ChatSummary Create()
  {
    var chat = Add(null);
    Publish();
    return Summarize(chat);
  }

  public ChatSummary Rename(string id, string? title)
  {
    var name = string.Join(' ', (title ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
    if (name.Length == 0)
    {
      throw new ArgumentException("Chat title is required.");
    }

    Chat chat;
    lock (_gate)
    {
      chat = _chats.GetValueOrDefault(id) ?? throw new KeyNotFoundException($"Chat '{id}' not found.");
      chat.Title = Clip(name, 120);
    }

    Persist(chat);
    Publish();
    return Summarize(chat);
  }

  /// <summary>Deletes a chat and its agent. Its windows move to the default chat.</summary>
  public async Task DeleteAsync(string id)
  {
    Chat chat;
    var windows = _windows.Store.List().Where(w => Find(id)?.Shows(w.Id) == true).ToList();
    lock (_gate)
    {
      if (!_chats.Remove(id, out chat!))
      {
        throw new KeyNotFoundException($"Chat '{id}' not found.");
      }

      if (_defaultId == id)
      {
        _defaultId = _chats.Values.OrderByDescending(c => c.LastUsed).FirstOrDefault()?.Service.Id ?? Add(null).Service.Id;
      }
    }

    await chat.Service.DisposeAsync().ConfigureAwait(false);
    lock (_saveGate)
    {
      if (_directory is not null) File.Delete(PathOf(id));
    }

    var home = Default;
    foreach (var window in windows.Where(w => Showing(w.Id) is null))
    {
      home.AddWindowAnchor(window);
    }

    if (windows.Count > 0) Persist(home.Id);
    Publish();
  }

  /// <summary>
  /// Runs a start of this chat's agent once there is room for it: the longest unused idle agent is
  /// stopped, and restores its chat when used again.
  /// </summary>
  public async Task StartAsync(AgentThreadService service, Func<Task> start, CancellationToken ct)
  {
    await _startGate.WaitAsync(ct).ConfigureAwait(false);
    try
    {
      Chat? idle = null;
      lock (_gate)
      {
        var chat = _chats.GetValueOrDefault(service.Id) ?? throw new KeyNotFoundException($"Chat '{service.Id}' not found.");
        var running = _chats.Values.Where(c => c != chat && IsLive(c.Service.State)).ToList();
        if (running.Count >= MaxRunning)
        {
          idle = running.Where(c => c.Service.State == RuntimeConnectionState.Ready).MinBy(c => c.LastUsed)
            ?? throw new InvalidOperationException($"{MaxRunning} chats are already working. Wait for one to finish, or stop one.");
        }

        chat.LastUsed = DateTimeOffset.UtcNow;
      }

      if (idle is not null)
      {
        await idle.Service.StopAsync(ct).ConfigureAwait(false);
      }

      await start().ConfigureAwait(false);
    }
    finally
    {
      _startGate.Release();
    }
  }

  public void Touch(AgentThreadService service)
  {
    lock (_gate)
    {
      if (_chats.TryGetValue(service.Id, out var chat)) chat.LastUsed = DateTimeOffset.UtcNow;
    }
  }

  public async ValueTask DisposeAsync()
  {
    Chat[] chats;
    lock (_gate) chats = [.. _chats.Values];
    foreach (var chat in chats)
    {
      Persist(chat);
      await chat.Service.DisposeAsync().ConfigureAwait(false);
    }

    _windows.Dispose();
  }

  private static bool IsLive(RuntimeConnectionState state) =>
    state is not (RuntimeConnectionState.Offline or RuntimeConnectionState.Error or RuntimeConnectionState.AuthRequired);

  private Chat Add(SavedChat? saved)
  {
    var chat = new Chat
    {
      Service = new AgentThreadService(_runtimeFactory(), _framing, allowAll: _allowAll, shared: _windows, saved: saved),
      Title = saved?.Title,
      CreatedAt = saved?.UpdatedAt ?? DateTimeOffset.UtcNow,
      LastUsed = saved?.UpdatedAt ?? DateTimeOffset.UtcNow
    };
    lock (_gate) _chats[chat.Service.Id] = chat;
    chat.Service.Changed += () =>
    {
      Persist(chat.Service.Id);
      Publish();
    };
    return chat;
  }

  private void Publish()
  {
    // Read and send together, so an older list never arrives after a newer one.
    lock (_publishGate)
    {
      var threads = List();
      var next = JsonSerializer.Serialize(threads, JsonOptions);
      if (next == _published) return;
      _published = next;
      Default.Notify("chats", new { threads, defaultThreadId = DefaultId, maxRunning = MaxRunning });
    }
  }

  private static ChatSummary Summarize(Chat chat)
  {
    var saved = chat.Service.Save(chat.Title, chat.CreatedAt);
    var said = saved.Messages
      .Where(m => m.Role is "user" or "assistant")
      .Select(m => new ChatLine(m.Id, m.Role, OneLine(m.Role == "user" ? m.Text : ProofLine().Replace(m.Text, ""))))
      .Where(m => m.Text.Length > 0)
      .ToList();
    var title = saved.Title ?? said.FirstOrDefault(m => m.Role == "user")?.Text ?? "New chat";
    var status = chat.Service.State switch
    {
      RuntimeConnectionState.WaitingPermission => "waiting",
      RuntimeConnectionState.Starting or RuntimeConnectionState.Working or RuntimeConnectionState.Stalled => "working",
      _ => "idle"
    };
    return new ChatSummary(saved.Id, Clip(OneLine(title), 60), Clip(said.LastOrDefault()?.Text ?? "", 100),
      saved.UpdatedAt, said.Count, status,
      [.. said.TakeLast(3).Select(m => m.Text.Length > 200 ? m with { Text = Clip(m.Text, 200) + "…" } : m)],
      chat.Service.PendingPermission);
  }

  // The window check's proof lines are for Quixote, not the reader.
  [GeneratedRegex("^(SEEN:|WINDOW CHECK:).*$", RegexOptions.Multiline)]
  private static partial Regex ProofLine();

  private static string OneLine(string text) => string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

  private static string Clip(string text, int max) =>
    text.Length <= max ? text : text[..(char.IsHighSurrogate(text[max - 1]) ? max - 1 : max)];

  private string PathOf(string id) => Path.Combine(_directory!, id + ".json");

  private void Persist(string id)
  {
    Chat? chat;
    lock (_gate) chat = _chats.GetValueOrDefault(id);
    if (chat is not null) Persist(chat);
  }

  private void Persist(Chat chat)
  {
    if (_directory is null) return;
    // Snapshot and write together, so an older state never lands on top of a newer one.
    lock (_saveGate)
    {
      var saved = chat.Service.Save(chat.Title, chat.CreatedAt);
      // An untouched new chat is not worth a file.
      if (saved.Messages.Count == 0 && saved.Title is null && !File.Exists(PathOf(saved.Id))) return;
      lock (_gate)
      {
        if (!_chats.ContainsKey(saved.Id)) return;
      }

      try
      {
        Directory.CreateDirectory(_directory);
        var temporary = PathOf(saved.Id) + ".tmp";
        File.WriteAllText(temporary, JsonSerializer.Serialize(saved, JsonOptions));
        File.Move(temporary, PathOf(saved.Id), overwrite: true);
      }
      catch (Exception error) when (error is IOException or UnauthorizedAccessException)
      {
        Console.Error.WriteLine($"Chat could not be saved: {error.Message}");
      }
    }
  }

  private IEnumerable<SavedChat> LoadSaved()
  {
    if (_directory is null || !Directory.Exists(_directory)) yield break;
    foreach (var file in Directory.EnumerateFiles(_directory, "*.json"))
    {
      SavedChat? chat = null;
      try
      {
        chat = JsonSerializer.Deserialize<SavedChat>(File.ReadAllText(file), JsonOptions);
      }
      catch (Exception error) when (error is JsonException or IOException or UnauthorizedAccessException)
      {
        // Left on disk for a person to look at.
        Console.Error.WriteLine($"Saved chat could not be read: {Path.GetFileName(file)}: {error.Message}");
      }

      if (chat is { Messages: not null } && chat.Id == Path.GetFileNameWithoutExtension(file))
      {
        yield return chat;
      }
    }
  }
}
