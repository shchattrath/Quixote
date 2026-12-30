using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Quixote.Engine;

namespace Quixote.Host;

public static class ReservedWindows
{
  public static readonly HashSet<string> PrivilegedTypes = new(StringComparer.OrdinalIgnoreCase)
  {
    "chat"
  };

  public static bool IsReserved(string? name) =>
    !string.IsNullOrWhiteSpace(name) && PrivilegedTypes.Contains(name.Trim());
}

public sealed record ChatWindow(
  string Id,
  string Type,
  string Title,
  string Status,
  JsonElement Payload,
  int Version,
  DateTimeOffset UpdatedAt,
  [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Error = null,
  [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Placement = null,
  [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? FrameToken = null,
  [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] JsonElement? State = null,
  int Revision = 0,
  int StateSchemaVersion = 1,
  bool InternetApproved = false,
  bool KeepState = false,
  [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<string>? Libs = null,
  [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ContentHash = null,
  [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? LoadError = null,
  // Last script error the window's page reported; live only, never saved or listed.
  [property: JsonIgnore] string? LastError = null,
  // Why the last save from the window was turned down; live only.
  [property: JsonIgnore] string? RefusedSave = null);

public sealed record CreateWindowResult(ChatWindow Window, bool Created);

public sealed record WindowStateSnapshot(JsonElement State, int Revision, int StateSchemaVersion, string? LastError = null);

public sealed record StateCommitResult(
  bool Ok,
  int Revision,
  string? ErrorCode = null,
  string? ErrorMessage = null,
  int? CurrentRevision = null,
  ChatWindow? Window = null);

/// <summary>
/// RFC 7396 JSON Merge Patch helper.
/// </summary>
public static class JsonMergePatch
{
  public static JsonNode? Apply(JsonNode? target, JsonNode? patch)
  {
    if (patch is not JsonObject patchObj)
    {
      return patch?.DeepClone();
    }

    var result = target is JsonObject targetObj
      ? (JsonObject)targetObj.DeepClone()
      : new JsonObject();

    foreach (var (key, value) in patchObj)
    {
      if (value is null)
      {
        result.Remove(key);
      }
      else
      {
        result.TryGetPropertyValue(key, out var existing);
        result[key] = Apply(existing, value);
      }
    }

    return result;
  }
}

/// <summary>
/// In-memory normalized store for ChatWindow instances, owned by Quixote.Host.
/// </summary>
public sealed partial class ChatWindowStore
{
  public const int MaxWindows = 50;
  private static readonly HashSet<string> ValidStatuses = new(StringComparer.Ordinal)
  {
    "streaming", "ready", "error", "closed"
  };
  private static readonly HashSet<string> ValidPlacements = new(StringComparer.Ordinal)
  {
    "inline", "dock", "float"
  };

  private readonly object _gate = new();
  private readonly Dictionary<string, ChatWindow> _windows = new(StringComparer.Ordinal);

  private readonly WindowStateFile? _file;

  public ChatWindowStore(WindowStateFile? file = null)
  {
    _file = file;
    if (file is not null)
    {
      Restore(file.Load());
    }
  }

  /// <summary>Replaces the windows with saved ones. Closed ones stay gone; tokens and approvals start over.</summary>
  public void Restore(IReadOnlyDictionary<string, ChatWindow>? windows)
  {
    lock (_gate)
    {
      _windows.Clear();
      foreach (var window in (windows?.Values ?? [])
        .Where(w => w.Status != "closed" &&
                    !ReservedWindows.IsReserved(w.Id) &&
                    !ReservedWindows.IsReserved(w.Type) &&
                    (w.LoadError is not null || (WindowIdPattern().IsMatch(w.Id) && w.Type.Length <= 64)))
        .OrderByDescending(w => w.UpdatedAt)
        .Take(MaxWindows))
      {
        var interrupted = window.Status == "streaming";
        var status = window.LoadError is not null || interrupted || !ValidStatuses.Contains(window.Status ?? "")
          ? "error"
          : window.Status!;
        _windows[window.Id] = window with
        {
          Title = string.IsNullOrWhiteSpace(window.Title) ? window.Type : window.Title,
          Status = status,
          Error = window.LoadError ?? (interrupted ? "Interrupted by a restart." : window.Error),
          FrameToken = window.LoadError is null && window.Type == "html" ? GenerateFrameToken() : null,
          InternetApproved = false
        };
      }
    }
  }

  private void SaveLocked() => _file?.Save(_windows.Values);

  public IReadOnlyDictionary<string, ChatWindow> Snapshot()
  {
    lock (_gate)
    {
      return new Dictionary<string, ChatWindow>(_windows, StringComparer.Ordinal);
    }
  }

  public IReadOnlyList<ChatWindow> List(bool includeClosed = false)
  {
    lock (_gate)
    {
      return _windows.Values
        .Where(w => includeClosed || !string.Equals(w.Status, "closed", StringComparison.Ordinal))
        .OrderBy(w => w.UpdatedAt)
        .ToArray();
    }
  }

  public ChatWindow? Get(string id)
  {
    lock (_gate)
    {
      return _windows.GetValueOrDefault(id);
    }
  }

  public void Remove(string id)
  {
    lock (_gate)
    {
      if (_windows.Remove(id))
      {
        _file?.DeleteWindowFolder(id);
      }
    }
  }

  public void Clear()
  {
    lock (_gate)
    {
      foreach (var id in _windows.Keys.ToList())
      {
        _file?.DeleteWindowFolder(id);
      }
      _windows.Clear();
    }
  }

  private static IReadOnlyList<string>? GetOptionalStringList(JsonObject obj, string key)
  {
    if (!obj.TryGetPropertyValue(key, out var node) || node is null)
    {
      return null;
    }

    if (node is not JsonArray arr)
    {
      throw new ArgumentException($"Field '{key}' must be an array of strings.");
    }

    var list = new List<string>(arr.Count);
    foreach (var item in arr)
    {
      if (item is not JsonValue val || !val.TryGetValue<string>(out var s))
      {
        throw new ArgumentException($"Field '{key}' must contain only strings.");
      }
      list.Add(s);
    }

    return list;
  }

  public void ReportError(string id, string message)
  {
    lock (_gate)
    {
      if (_windows.TryGetValue(id, out var window))
      {
        _windows[id] = window with { LastError = message.Length > 500 ? message[..500] : message };
      }
    }
  }

  public WindowStateSnapshot? GetState(string id)
  {
    lock (_gate)
    {
      if (!_windows.TryGetValue(id, out var window))
      {
        return null;
      }

      var state = window.State is { ValueKind: not JsonValueKind.Undefined } s
        ? s
        : ToJsonElement(new JsonObject());
      return new WindowStateSnapshot(state, window.Revision, window.StateSchemaVersion, window.LastError);
    }
  }

  public StateCommitResult CommitState(
    string id,
    JsonElement nextState,
    int expectedRevision,
    int? schemaVersion = null)
  {
    lock (_gate)
    {
      if (!_windows.TryGetValue(id, out var existing))
      {
        return new StateCommitResult(false, 0, "WINDOW_NOT_FOUND", $"Window '{id}' not found.");
      }

      if (string.Equals(existing.Status, "closed", StringComparison.Ordinal))
      {
        return new StateCommitResult(false, existing.Revision, "WINDOW_CLOSED", $"Window '{id}' is closed.");
      }

      if (expectedRevision != existing.Revision)
      {
        _windows[id] = existing with { RefusedSave = $"A save expected revision {expectedRevision} but the window was at {existing.Revision}." };
        return new StateCommitResult(
          false,
          existing.Revision,
          "STALE_REVISION",
          $"Expected revision {expectedRevision}, but current revision is {existing.Revision}.",
          CurrentRevision: existing.Revision);
      }

      var nextRevision = existing.Revision + 1;
      var nextSchema = schemaVersion is > 0 ? schemaVersion.Value : existing.StateSchemaVersion;
      var updated = existing with
      {
        State = nextState.Clone(),
        Revision = nextRevision,
        StateSchemaVersion = nextSchema,
        UpdatedAt = DateTimeOffset.UtcNow,
        RefusedSave = null
      };
      _windows[id] = updated;
      SaveLocked();
      return new StateCommitResult(true, nextRevision, Window: updated);
    }
  }

  public CreateWindowResult CreateOrUpsert(JsonObject body)
  {
    var id = GetOptionalString(body, "id") ?? $"win_{Guid.NewGuid():N}"[..16];
    ValidateId(id);

    var type = GetOptionalString(body, "type");
    if (string.IsNullOrWhiteSpace(type) || type.Length > 64)
    {
      throw new ArgumentException("Window 'type' is required (1-64 chars).");
    }

    if (ReservedWindows.IsReserved(type))
    {
      throw new ArgumentException($"Window type '{type}' is reserved for built-in privileged windows.");
    }

    var title = GetOptionalString(body, "title") ?? type;
    var status = GetOptionalString(body, "status") ?? "ready";
    ValidateStatus(status);

    var placement = GetOptionalString(body, "placement") ?? "inline";
    ValidatePlacement(placement);

    var error = GetOptionalString(body, "error");
    var libs = GetOptionalStringList(body, "libs");
    var payload = body.TryGetPropertyValue("payload", out var payloadNode) && payloadNode is not null
      ? ToJsonElement(payloadNode)
      : ToJsonElement(new JsonObject());

    lock (_gate)
    {
      if (_windows.TryGetValue(id, out var existing))
      {
        var frameToken = string.Equals(type, "html", StringComparison.Ordinal) &&
                         !string.Equals(status, "closed", StringComparison.Ordinal)
          ? (existing.FrameToken ?? GenerateFrameToken())
          : null;
        var htmlChanged = !string.Equals(ExtractHtml(existing.Payload), ExtractHtml(payload), StringComparison.Ordinal);
        var effectiveLibs = libs ?? existing.Libs;
        var libsChanged = !SequenceEqualsOrdinal(existing.Libs, effectiveLibs);
        var contentChanged = htmlChanged || libsChanged;
        var updated = existing with
        {
          Type = type,
          Title = title,
          Status = status,
          Payload = payload,
          Version = existing.Version + 1,
          UpdatedAt = DateTimeOffset.UtcNow,
          Error = error,
          Placement = placement,
          FrameToken = frameToken,
          InternetApproved = contentChanged ? false : existing.InternetApproved,
          LastError = contentChanged ? null : existing.LastError,
          RefusedSave = contentChanged ? null : existing.RefusedSave,
          Libs = effectiveLibs,
          ContentHash = contentChanged ? null : existing.ContentHash
        };
        updated = DropForeignState(existing, updated);
        _windows[id] = updated;
        SaveLocked();
        return new CreateWindowResult(updated, Created: false);
      }

      // Closed windows make room; only open ones can fill the limit.
      if (_windows.Count >= MaxWindows &&
          _windows.Values.Where(w => w.Status == "closed").MinBy(w => w.UpdatedAt) is { } oldest)
      {
        _windows.Remove(oldest.Id);
      }

      if (_windows.Count >= MaxWindows)
      {
        throw new InvalidOperationException($"Maximum window limit ({MaxWindows}) reached.");
      }

      var createdToken = string.Equals(type, "html", StringComparison.Ordinal) &&
                         !string.Equals(status, "closed", StringComparison.Ordinal)
        ? GenerateFrameToken()
        : null;
      var created = new ChatWindow(
        Id: id,
        Type: type,
        Title: title,
        Status: status,
        Payload: payload,
        Version: 1,
        UpdatedAt: DateTimeOffset.UtcNow,
        Error: error,
        Placement: placement,
        FrameToken: createdToken,
        Libs: libs);
      _windows[id] = created;
      SaveLocked();
      return new CreateWindowResult(created, Created: true);
    }
  }

  public CreateWindowResult UpsertHtml(
    string html,
    string? id = null,
    string? title = null,
    string? placement = null,
    int? height = null,
    string? status = null,
    JsonObject? data = null,
    string? template = null,
    bool keepState = false,
    IReadOnlyList<string>? libs = null)
  {
    if (string.IsNullOrWhiteSpace(html))
    {
      throw new ArgumentException("Provide non-empty HTML via a file or standard input.");
    }

    if (height is < 1 or > 10000)
    {
      throw new ArgumentException("Window 'height' must be between 1 and 10000.");
    }

    var resolvedId = string.IsNullOrWhiteSpace(id) ? $"win_{Guid.NewGuid():N}"[..16] : id;
    ValidateId(resolvedId);

    var resolvedStatus = string.IsNullOrWhiteSpace(status) ? "ready" : status;
    ValidateStatus(resolvedStatus);

    lock (_gate)
    {
      var existing = _windows.GetValueOrDefault(resolvedId);
      var resolvedPlacement = string.IsNullOrWhiteSpace(placement)
        ? (existing?.Placement ?? "inline")
        : placement;
      ValidatePlacement(resolvedPlacement);

      var payloadObj = new JsonObject
      {
        ["html"] = html
      };

      // Preserve previously pushed `data` (and `height` if omitted) when updating an existing html window.
      if (existing is not null &&
          string.Equals(existing.Type, "html", StringComparison.Ordinal) &&
          existing.Payload.ValueKind == JsonValueKind.Object)
      {
        if (existing.Payload.TryGetProperty("data", out var existingData))
        {
          payloadObj["data"] = JsonNode.Parse(existingData.GetRawText()) ?? new JsonObject();
        }
        else
        {
          payloadObj["data"] = new JsonObject();
        }

        if (height.HasValue)
        {
          payloadObj["height"] = height.Value;
        }
        else if (existing.Payload.TryGetProperty("height", out var existingHeight) &&
                 existingHeight.ValueKind == JsonValueKind.Number &&
                 existingHeight.TryGetInt32(out var h))
        {
          payloadObj["height"] = h;
        }
      }
      else
      {
        payloadObj["data"] = new JsonObject();
        if (height.HasValue)
        {
          payloadObj["height"] = height.Value;
        }
      }

      // Template data replaces what was there, and a choice made on the old content is dropped.
      var replaced = false;
      if (data is not null)
      {
        replaced = existing is not null &&
          (ExtractHtml(existing.Payload) != html ||
           !JsonNode.DeepEquals(JsonNode.Parse(existing.Payload.GetRawText())?["data"], data));
        payloadObj["data"] = data.DeepClone();
        payloadObj["template"] = template;
      }

      var body = new JsonObject
      {
        ["id"] = resolvedId,
        ["type"] = "html",
        ["title"] = string.IsNullOrWhiteSpace(title) ? (existing?.Title ?? resolvedId) : title,
        ["status"] = resolvedStatus,
        ["placement"] = resolvedPlacement,
        ["payload"] = payloadObj
      };
      if (libs is not null)
      {
        var arr = new JsonArray();
        foreach (var lib in libs)
        {
          arr.Add(lib);
        }
        body["libs"] = arr;
      }

      var result = CreateOrUpsert(body);
      // A kept state was either kept or already dropped by CreateOrUpsert.
      replaced &= existing is not { KeepState: true };
      var keeps = data is null ? result.Window.KeepState : keepState;
      if (result.Window.KeepState != keeps)
      {
        _windows[resolvedId] = result.Window with { KeepState = keeps };
        result = result with { Window = _windows[resolvedId] };
      }

      // Bumped even without a choice, so a click still in flight on the old content is refused.
      if (replaced)
      {
        var cleared = result.Window with { State = null, Revision = result.Window.Revision + 1 };
        _windows[resolvedId] = cleared;
        result = result with { Window = cleared };
      }

      SaveLocked();
      return result;
    }
  }

  /// <summary>
  /// Validates and assembles an agent-authored window folder, writes its immutable snapshot,
  /// and atomically commits the updated window record while preserving compatible state.
  /// </summary>
  public CreateWindowResult PublishFolder(
    string folderPath,
    string? id = null,
    string? title = null,
    string? placement = null,
    int? height = null,
    IReadOnlyList<string>? libs = null,
    Func<IReadOnlyList<string>, IReadOnlyList<string>>? resolveLibs = null)
  {
    var resolvedId = string.IsNullOrWhiteSpace(id) ? $"win_{Guid.NewGuid():N}"[..16] : id;
    ValidateId(resolvedId);

    if (height is < 1 or > 10000)
    {
      throw new ArgumentException("Window 'height' must be between 1 and 10000.");
    }

    var bundle = WindowFolderBundle.AssembleFromDirectory(folderPath);
    var requestedLibs = libs is not null ? libs : bundle.Manifest.Libs;
    IReadOnlyList<string>? effectiveLibs = requestedLibs.Count > 0
      ? (resolveLibs is not null ? resolveLibs(requestedLibs) : requestedLibs)
      : (libs is not null ? [] : null);
    var effectiveHash = ComputeEffectiveBundleHash(bundle.ContentHash, effectiveLibs);
    var resolvedTitle = !string.IsNullOrWhiteSpace(title)
      ? title
      : (!string.IsNullOrWhiteSpace(bundle.Manifest.Title) ? bundle.Manifest.Title : null);

    lock (_gate)
    {
      var existing = _windows.GetValueOrDefault(resolvedId);

      // Reject publishing over a protected/failed-load record so we never silently fail to persist.
      if (existing?.LoadError is not null || _file?.IsProtected(resolvedId) == true)
      {
        throw new InvalidOperationException(
          $"Window '{resolvedId}' failed to load and is protected on disk. Repair or remove its folder before publishing.");
      }

      // Validate placement and capacity BEFORE touching disk!
      var resolvedPlacement = string.IsNullOrWhiteSpace(placement)
        ? (existing?.Placement ?? "inline")
        : placement;
      ValidatePlacement(resolvedPlacement);

      if (existing is null)
      {
        if (_windows.Count >= MaxWindows &&
            _windows.Values.Where(w => w.Status == "closed").MinBy(w => w.UpdatedAt) is { } oldest)
        {
          _windows.Remove(oldest.Id);
          _file?.DeleteWindowFolder(oldest.Id);
        }

        if (_windows.Count >= MaxWindows)
        {
          throw new InvalidOperationException($"Maximum window limit ({MaxWindows}) reached.");
        }
      }

      // Preserve prior working render & state if stateSchemaVersion is incompatible.
      if (existing is not null &&
          existing.KeepState &&
          existing.State is { ValueKind: not JsonValueKind.Undefined and not JsonValueKind.Null } &&
          bundle.Manifest.StateSchemaVersion != existing.StateSchemaVersion)
      {
        throw new InvalidOperationException(
          $"Incompatible stateSchemaVersion {bundle.Manifest.StateSchemaVersion} (existing state uses version {existing.StateSchemaVersion}). Migrate or reset state before publishing.");
      }

      // Write immutable content-<hash>/ snapshot before committing record.json.
      _file?.WriteBundleFiles(resolvedId, effectiveHash, bundle.Files);

      var hashChanged = existing is null ||
        !string.Equals(existing.ContentHash, effectiveHash, StringComparison.Ordinal);

      var payloadObj = new JsonObject
      {
        ["html"] = bundle.AssembledHtml,
        ["data"] = new JsonObject()
      };

      if (existing is not null &&
          string.Equals(existing.Type, "html", StringComparison.Ordinal) &&
          existing.Payload.ValueKind == JsonValueKind.Object)
      {
        if (existing.Payload.TryGetProperty("data", out var existingData))
        {
          payloadObj["data"] = JsonNode.Parse(existingData.GetRawText()) ?? new JsonObject();
        }

        if (height.HasValue)
        {
          payloadObj["height"] = height.Value;
        }
        else if (existing.Payload.TryGetProperty("height", out var existingHeight) &&
                 existingHeight.ValueKind == JsonValueKind.Number &&
                 existingHeight.TryGetInt32(out var h))
        {
          payloadObj["height"] = h;
        }
      }
      else if (height.HasValue)
      {
        payloadObj["height"] = height.Value;
      }

      var payload = ToJsonElement(payloadObj);

      if (existing is not null)
      {
        var updated = existing with
        {
          Type = "html",
          Title = resolvedTitle ?? existing.Title,
          Status = "ready",
          Payload = payload,
          Version = existing.Version + 1,
          UpdatedAt = DateTimeOffset.UtcNow,
          Error = null,
          LoadError = null,
          Placement = resolvedPlacement,
          FrameToken = existing.FrameToken ?? GenerateFrameToken(),
          StateSchemaVersion = bundle.Manifest.StateSchemaVersion,
          KeepState = bundle.Manifest.KeepState,
          Libs = effectiveLibs is { Count: > 0 } ? effectiveLibs : null,
          ContentHash = effectiveHash,
          InternetApproved = hashChanged ? false : existing.InternetApproved,
          LastError = hashChanged ? null : existing.LastError,
          RefusedSave = hashChanged ? null : existing.RefusedSave
        };

        if (!bundle.Manifest.KeepState && hashChanged)
        {
          updated = updated with { State = null, Revision = existing.Revision + 1 };
        }

        _file?.SaveWindowStrict(updated);
        _windows[resolvedId] = updated;
        return new CreateWindowResult(updated, Created: false);
      }

      var created = new ChatWindow(
        Id: resolvedId,
        Type: "html",
        Title: resolvedTitle ?? resolvedId,
        Status: "ready",
        Payload: payload,
        Version: 1,
        UpdatedAt: DateTimeOffset.UtcNow,
        Placement: resolvedPlacement,
        FrameToken: GenerateFrameToken(),
        StateSchemaVersion: bundle.Manifest.StateSchemaVersion,
        KeepState: bundle.Manifest.KeepState,
        Libs: effectiveLibs is { Count: > 0 } ? effectiveLibs : null,
        ContentHash: effectiveHash);

      _file?.SaveWindowStrict(created);
      _windows[resolvedId] = created;
      return new CreateWindowResult(created, Created: true);
    }
  }

  private static string ComputeEffectiveBundleHash(string bundleHash, IReadOnlyList<string>? libs)
  {
    if (libs is null || libs.Count == 0) return bundleHash;
    return WindowFolderBundle.ComputeContentHash($"{bundleHash}|libs:{string.Join(',', libs)}");
  }

  private static bool SequenceEqualsOrdinal(IReadOnlyList<string>? a, IReadOnlyList<string>? b)
  {
    if (ReferenceEquals(a, b)) return true;
    var left = a ?? [];
    var right = b ?? [];
    return left.Count == right.Count && left.SequenceEqual(right, StringComparer.Ordinal);
  }

  public void ExportFolder(string id, string destinationDir)
  {
    ValidateId(id);
    ChatWindow window;
    lock (_gate)
    {
      if (!_windows.TryGetValue(id, out window!))
      {
        throw new KeyNotFoundException($"Window '{id}' not found.");
      }
    }

    if (_file is not null)
    {
      _file.ExportWindow(window, destinationDir);
      return;
    }

    WindowStateFile.ExportWindowToDirectory(window, destinationDir);
  }

  public ChatWindow Patch(string id, JsonObject patch)
  {
    ValidateId(id);
    lock (_gate)
    {
      if (!_windows.TryGetValue(id, out var existing))
      {
        throw new KeyNotFoundException($"Window '{id}' not found.");
      }

      if (string.Equals(existing.Status, "closed", StringComparison.Ordinal))
      {
        throw new InvalidOperationException($"Window '{id}' is closed and cannot be patched.");
      }

      var title = existing.Title;
      if (patch.TryGetPropertyValue("title", out var titleNode) && titleNode is not null)
      {
        title = RequireString(titleNode, "title");
      }

      var status = existing.Status;
      var hasExplicitStatus = false;
      if (patch.TryGetPropertyValue("status", out var statusNode) && statusNode is not null)
      {
        status = RequireString(statusNode, "status");
        ValidateStatus(status);
        hasExplicitStatus = true;
      }

      var placement = existing.Placement;
      if (patch.TryGetPropertyValue("placement", out var placementNode))
      {
        if (placementNode is null)
        {
          placement = null;
        }
        else
        {
          placement = RequireString(placementNode, "placement");
          ValidatePlacement(placement);
        }
      }

      var error = existing.Error;
      var hasExplicitError = patch.TryGetPropertyValue("error", out var errorNode);
      if (hasExplicitError)
      {
        error = errorNode is null ? null : RequireString(errorNode, "error");
        if (!hasExplicitStatus && !string.IsNullOrEmpty(error))
        {
          status = "error";
        }
      }
      else if (hasExplicitStatus && status is "ready" or "streaming")
      {
        error = null;
      }

      var payload = existing.Payload;
      if (patch.TryGetPropertyValue("payload", out var payloadPatch))
      {
        var currentPayloadNode = JsonNode.Parse(existing.Payload.GetRawText());
        var merged = JsonMergePatch.Apply(currentPayloadNode, payloadPatch) ?? new JsonObject();
        payload = ToJsonElement(merged);
      }

      var htmlChanged = !string.Equals(ExtractHtml(existing.Payload), ExtractHtml(payload), StringComparison.Ordinal);
      var updated = existing with
      {
        Title = title,
        Status = status,
        Payload = payload,
        Version = existing.Version + 1,
        UpdatedAt = DateTimeOffset.UtcNow,
        Error = error,
        Placement = placement,
        InternetApproved = htmlChanged ? false : existing.InternetApproved,
        LastError = htmlChanged ? null : existing.LastError,
        RefusedSave = htmlChanged ? null : existing.RefusedSave,
        ContentHash = htmlChanged ? null : existing.ContentHash
      };
      // The same rule when a template window's data is patched.
      updated = DropForeignState(existing, updated);
      if (!existing.KeepState && existing.Payload.TryGetProperty("template", out _) &&
          !JsonNode.DeepEquals(
            JsonNode.Parse(existing.Payload.GetRawText())?["data"],
            JsonNode.Parse(payload.GetRawText())?["data"]))
      {
        updated = updated with { State = null, Revision = existing.Revision + 1 };
      }

      _windows[id] = updated;
      SaveLocked();
      return updated;
    }
  }

  public ChatWindow SetInternetApproved(string id, bool approved)
  {
    ValidateId(id);
    lock (_gate)
    {
      if (!_windows.TryGetValue(id, out var existing))
      {
        throw new KeyNotFoundException($"Window '{id}' not found.");
      }

      if (string.Equals(existing.Status, "closed", StringComparison.Ordinal))
      {
        throw new InvalidOperationException($"Window '{id}' is closed.");
      }

      var updated = existing with
      {
        InternetApproved = approved,
        UpdatedAt = DateTimeOffset.UtcNow
      };
      _windows[id] = updated;
      return updated;
    }
  }

  /// <summary>Kept state belongs to one page; a different template or HTML in the window starts clean.</summary>
  private static ChatWindow DropForeignState(ChatWindow before, ChatWindow after) =>
    before.KeepState &&
    (ExtractHtml(before.Payload) != ExtractHtml(after.Payload) || TemplateName(before.Payload) != TemplateName(after.Payload))
      ? after with { State = null, Revision = before.Revision + 1, KeepState = false }
      : after;

  private static string? TemplateName(JsonElement payload) =>
    payload.ValueKind == JsonValueKind.Object && payload.TryGetProperty("template", out var name)
      ? name.ToString()
      : null;

  private static string? ExtractHtml(JsonElement payload) =>
    payload.ValueKind == JsonValueKind.Object &&
    payload.TryGetProperty("html", out var htmlProp) &&
    htmlProp.ValueKind == JsonValueKind.String
      ? htmlProp.GetString()
      : null;

  public ChatWindow Close(string id)
  {
    ValidateId(id);
    lock (_gate)
    {
      if (!_windows.TryGetValue(id, out var existing))
      {
        throw new KeyNotFoundException($"Window '{id}' not found.");
      }

      var closed = existing with
      {
        Status = "closed",
        Version = existing.Version + 1,
        UpdatedAt = DateTimeOffset.UtcNow,
        FrameToken = null
      };
      _windows[id] = closed;
      SaveLocked();
      return closed;
    }
  }

  private static string GenerateFrameToken() =>
    Convert.ToHexString(RandomNumberGenerator.GetBytes(24)).ToLowerInvariant();

  private static string RequireString(JsonNode node, string fieldName)
  {
    if (node is JsonValue val && val.TryGetValue<string>(out var s))
    {
      return s;
    }
    throw new ArgumentException($"Window field '{fieldName}' must be a string.");
  }

  private static string? GetOptionalString(JsonObject obj, string key)
  {
    return obj.TryGetPropertyValue(key, out var node) && node is JsonValue val && val.TryGetValue<string>(out var s)
      ? s
      : null;
  }

  private static JsonElement ToJsonElement(JsonNode node)
  {
    using var doc = JsonDocument.Parse(node.ToJsonString());
    return doc.RootElement.Clone();
  }

  private static void ValidateId(string id)
  {
    if (ReservedWindows.IsReserved(id))
    {
      throw new ArgumentException($"Window id '{id}' is reserved for built-in privileged windows.");
    }

    if (!WindowIdPattern().IsMatch(id))
    {
      throw new ArgumentException("Window 'id' must be 1-64 alphanumeric, '-', or '_' characters.");
    }
  }

  private static void ValidateStatus(string status)
  {
    if (!ValidStatuses.Contains(status))
    {
      throw new ArgumentException($"Invalid window status '{status}'.");
    }
  }

  private static void ValidatePlacement(string placement)
  {
    if (!ValidPlacements.Contains(placement))
    {
      throw new ArgumentException($"Invalid window placement '{placement}'.");
    }
  }

  [GeneratedRegex(@"^[A-Za-z0-9_-]{1,64}$", RegexOptions.CultureInvariant)]
  private static partial Regex WindowIdPattern();
}
