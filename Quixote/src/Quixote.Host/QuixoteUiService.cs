using System.Collections.Concurrent;
using System.Text.RegularExpressions;
using Quixote.Engine;

namespace Quixote.Host;

internal sealed class QuixoteUiService
{
  private readonly IAgentEngine _engine;
  private readonly string _groupChAItBaseUrl;
  private readonly AgentFramingService _framing;
  private readonly RoomNotesService _notes;
  private readonly ConcurrentDictionary<string, MessageRecord> _messages = new();
  private readonly ConcurrentDictionary<string, DeliveryState> _deliveryStates = new();
  private const int MaxRetainedMessages = 200;

  public QuixoteUiService(
    IAgentEngine engine,
    string groupChAItBaseUrl,
    AgentFramingService framing,
    RoomNotesService notes)
  {
    ArgumentNullException.ThrowIfNull(engine);
    _engine = engine;
    _groupChAItBaseUrl = groupChAItBaseUrl;
    _framing = framing;
    _notes = notes;
  }

  public async Task<AppStateDto> GetStateAsync(CancellationToken token)
  {
    var engine = _engine;
    var snapshot = await GetStateSnapshotAsync(engine, token);
    var status = snapshot.Status;
    var lead = _framing.Lead;
    if (!status.IsAvailable)
    {
      return State(engine, status, lead, [], null);
    }

    var lifecycle = snapshot.AgentDetails.ToDictionary(detail => detail.Id, StringComparer.Ordinal);
    var roster = new List<AgentStateDto>();
    var seenIds = new HashSet<string>(StringComparer.Ordinal);
    foreach (var agent in snapshot.Agents)
    {
      seenIds.Add(agent.Id);
      var detail = lifecycle.GetValueOrDefault(agent.Id);
      var pending = snapshot.PendingByAgent.GetValueOrDefault(agent.Id, PendingAttention.Empty);
      var framing = _framing.Get(engine.EngineId, agent.Id);
      roster.Add(AgentDto(agent, detail, pending, framing));
    }
    foreach (var detail in lifecycle.Values)
    {
      if (!seenIds.Add(detail.Id))
      {
        continue;
      }
      var framing = _framing.Get(engine.EngineId, detail.Id);
      roster.Add(AgentDto(
        new EngineAgent(detail.Id, detail.Name),
        detail,
        PendingAttention.Empty,
        framing));
    }
    await RefreshDeliveriesAsync(engine, token);
    var roomControl = await GetRoomControlStateAsync(engine, token);
    return State(engine, status, lead, roster, roomControl);
  }

  public async Task<(EngineStatus Status, IAsyncEnumerable<EngineEvent>? Events)> OpenEventStreamAsync(
    long resumeAfter,
    CancellationToken token)
  {
    var engine = _engine;
    if (!engine.Capabilities.HasFlag(EngineCapabilities.LiveEvents) ||
      engine is not IEngineEventStream streamEngine)
    {
      throw new UnsupportedCapabilityException(
        $"The active engine '{engine.EngineId}' does not support {EngineCapabilities.LiveEvents}.");
    }
    var status = await engine.GetStatusAsync(token);
    if (!status.IsAvailable)
    {
      return (status, null);
    }
    return (status, streamEngine.WatchEventsAsync(resumeAfter, cancellationToken: token));
  }

  public async Task<ItemsDto<McpServerDto>> ListMcpServersAsync(CancellationToken token)
  {
    var engine = RequireCapability<IMcpManagementEngine>(EngineCapabilities.McpManagement);
    var servers = await engine.ListMcpServersAsync(token);
    return new ItemsDto<McpServerDto>(servers.Select(ToMcpDto).ToArray());
  }

  public async Task<McpServerDto> CreateMcpServerAsync(McpServerInputDto input, CancellationToken token)
  {
    var engine = RequireCapability<IMcpManagementEngine>(EngineCapabilities.McpManagement);
    var id = string.IsNullOrWhiteSpace(input.Id) ? Slugify(input.Name) : input.Id.Trim();
    var existing = await engine.ListMcpServersAsync(token);
    if (existing.Any(server => string.Equals(server.Id, id, StringComparison.OrdinalIgnoreCase)))
    {
      throw new ConflictException($"MCP server '{id}' already exists.");
    }
    return await UpsertMcpServerAsync(engine, id, input, token);
  }

  public Task<McpServerDto> UpdateMcpServerAsync(string id, McpServerInputDto input, CancellationToken token) =>
    UpsertMcpServerAsync(RequireCapability<IMcpManagementEngine>(EngineCapabilities.McpManagement), id, input, token);

  public async Task<object> DeleteMcpServerAsync(string id, CancellationToken token)
  {
    var engine = RequireCapability<IMcpManagementEngine>(EngineCapabilities.McpManagement);
    await engine.DeleteMcpServerAsync(id, token);
    return new { deleted = true };
  }

  private static async Task<McpServerDto> UpsertMcpServerAsync(
    IMcpManagementEngine engine,
    string id,
    McpServerInputDto input,
    CancellationToken token)
  {
    if (string.IsNullOrWhiteSpace(id))
    {
      throw new ArgumentException("MCP server id is required.");
    }
    if (string.IsNullOrWhiteSpace(input.Name))
    {
      throw new ArgumentException("MCP server name is required.");
    }
    var isHttp = string.Equals(input.Transport, "http", StringComparison.OrdinalIgnoreCase);
    var saved = await engine.UpsertMcpServerAsync(
      new McpServerUpdate(
        id.Trim(),
        input.Name.Trim(),
        input.Description?.Trim() ?? "",
        string.IsNullOrWhiteSpace(input.LogoUrl) ? null : input.LogoUrl.Trim(),
        isHttp ? "http" : "local",
        input.Enabled,
        input.AgentIds ?? [],
        Command: isHttp ? null : input.Endpoint?.Trim(),
        Args: isHttp ? [] : input.Args,
        Url: isHttp ? input.Endpoint?.Trim() : null),
      token);
    return ToMcpDto(saved);
  }

  private static McpServerDto ToMcpDto(McpServer server)
  {
    var isHttp = string.Equals(server.Type, "http", StringComparison.OrdinalIgnoreCase);
    return new McpServerDto(
      server.Id,
      server.Name,
      server.Description,
      server.LogoUrl,
      isHttp ? "http" : "stdio",
      (isHttp ? server.Url : server.Command) ?? "",
      server.ArgumentCount,
      server.Enabled,
      server.AgentIds,
      server.Enabled ? "configured" : "disabled",
      null);
  }

  private static string Slugify(string? name)
  {
    var slug = Regex.Replace((name ?? "").Trim().ToLowerInvariant(), "[^a-z0-9]+", "-").Trim('-');
    return string.IsNullOrEmpty(slug) ? Guid.NewGuid().ToString("n")[..12] : slug;
  }

  public Task<RoomControlState> GetRoomControlStateAsync(CancellationToken token) =>
    RequireCapability<IRoomControlEngine>(EngineCapabilities.RoomControl)
      .GetRoomControlStateAsync(token);

  public Task<RoomControlState> SetRoomPausedAsync(bool paused, CancellationToken token) =>
    RequireCapability<IRoomControlEngine>(EngineCapabilities.RoomControl)
      .SetRoomPausedAsync(paused, token);

  public Task CancelTurnAsync(string agentId, string? deliveryId, CancellationToken token) =>
    RequireCapability<IRoomControlEngine>(EngineCapabilities.RoomControl)
      .CancelTurnAsync(agentId, deliveryId, token);

  public async Task<IReadOnlyList<AgentLifecycleInfo>> ListAgentDetailsAsync(CancellationToken token)
  {
    var engine = RequireCapability<IAgentLifecycleEngine>(EngineCapabilities.AgentLifecycle);
    return await engine.ListAgentDetailsAsync(token);
  }

  public async Task<AgentLifecycleInfo> CreateAgentAsync(
    LifecycleAgentRequest request,
    CancellationToken token)
  {
    var framing = request.Framing is null
      ? null
      : new AgentFraming(
        request.Framing.SystemPrompt,
        request.Framing.Role,
        request.Framing.Instructions);
    var engine = RequireCapability<IAgentLifecycleEngine>(EngineCapabilities.AgentLifecycle);
    var info = await engine.CreateAgentAsync(
      new AgentCreateRequest(
        request.Name,
        request.WorkingDirectory,
        request.Provider,
        request.Model,
        framing),
      token);
    if (framing is not null)
    {
      await _framing.SetAsync(
        _engine.EngineId,
        info.Id,
        framing,
        token,
        applyToEngine: false);
    }
    return info;
  }

  public async Task<AgentLifecycleInfo> UpdateAgentAsync(
    string agentId,
    LifecycleAgentRequest request,
    CancellationToken token)
  {
    var framing = request.Framing is null
      ? null
      : new AgentFraming(
        request.Framing.SystemPrompt,
        request.Framing.Role,
        request.Framing.Instructions);
    var engine = RequireCapability<IAgentLifecycleEngine>(EngineCapabilities.AgentLifecycle);
    var info = await engine.UpdateAgentAsync(
      agentId,
      new AgentUpdateRequest(
        request.Name,
        request.WorkingDirectory,
        request.Provider,
        request.Model,
        framing),
      token);
    if (framing is not null)
    {
      await _framing.SetAsync(
        _engine.EngineId,
        info.Id,
        framing,
        token,
        applyToEngine: false);
    }
    return info;
  }

  public Task DeleteAgentAsync(string agentId, CancellationToken token) =>
    RequireCapability<IAgentLifecycleEngine>(EngineCapabilities.AgentLifecycle)
      .DeleteAgentAsync(agentId, token);

  public async Task<AgentLifecycleInfo> StartAgentAsync(
    string agentId,
    string? workingDirectory,
    CancellationToken token)
  {
    var engine = _engine;
    var framing = _framing.Get(engine.EngineId, agentId);
    if (engine.Capabilities.HasFlag(EngineCapabilities.PromptOverrides) &&
        engine is IAgentFramingEngine framingEngine)
    {
      await framingEngine.SetAgentFramingAsync(agentId, framing, token);
    }
    return await RequireCapability<IAgentLifecycleEngine>(EngineCapabilities.AgentLifecycle)
      .StartAgentAsync(agentId, workingDirectory, token);
  }

  public Task<AgentLifecycleInfo> StopAgentAsync(string agentId, CancellationToken token) =>
    RequireCapability<IAgentLifecycleEngine>(EngineCapabilities.AgentLifecycle)
      .StopAgentAsync(agentId, token);

  public async Task<MessageRecord> SendAsync(string agentId, string text, CancellationToken token)
  {
    var engine = _engine;
    var framing = _framing.Get(engine.EngineId, agentId);
    var receipt = await engine.SendMessageAsync(agentId, AgentMessage.Create(text, framing), token);
    var record = new MessageRecord(
      receipt.MessageId,
      engine.EngineId,
      agentId,
      text,
      DateTimeOffset.UtcNow,
      receipt.Deliveries);
    _messages[record.Id] = record;
    TrimMessages();
    return record;
  }

  public async Task<MessageRecord> SendRoomAsync(
    IReadOnlyCollection<string> agentIds,
    string text,
    CancellationToken token)
  {
    var recipients = agentIds.Distinct(StringComparer.Ordinal).ToArray();
    if (recipients.Length == 0)
    {
      throw new ArgumentException("At least one recipient is required.", nameof(agentIds));
    }
    var room = RequireCapability<IRoomControlEngine>(EngineCapabilities.RoomControl);
    var receipt = await room.SendRoomMessageAsync(
      recipients,
      AgentMessage.Create(text, _framing.Lead),
      token);
    var record = new MessageRecord(
      receipt.MessageId,
      _engine.EngineId,
      "room",
      text,
      DateTimeOffset.UtcNow,
      receipt.Deliveries);
    _messages[record.Id] = record;
    TrimMessages();
    return record;
  }

  public Task SetNoteAsync(string key, string content, CancellationToken token) =>
    _notes.SetAsync(key, content, token);

  public Task DeleteNoteAsync(string key, CancellationToken token) =>
    _notes.DeleteAsync(key, token);

  public Task<DeliveryState> GetDeliveryAsync(string agentId, string deliveryId, CancellationToken token) =>
    _engine.GetDeliveryAsync(agentId, deliveryId, token);

  public Task AnswerPromptAsync(
    string agentId,
    string requestId,
    IReadOnlyDictionary<string, IReadOnlyList<string>> answers,
    CancellationToken token) =>
    _engine.AnswerPromptAsync(agentId, requestId, answers, token);

  public Task RespondToApprovalAsync(
    string agentId,
    string requestId,
    ApprovalDecision decision,
    CancellationToken token) =>
    _engine.RespondToApprovalAsync(agentId, requestId, decision, token);

  public Task ClearContextAsync(string agentId, CancellationToken token) =>
    RequireCapability(EngineCapabilities.ClearContext).ClearContextAsync(agentId, token);

  public async Task<AgentModelSettings> UpdateModelSettingsAsync(
    string agentId,
    AgentSettingsUpdate update,
    CancellationToken token)
  {
    var engine = RequireCapability(EngineCapabilities.ModelSettings);
    return await engine.UpdateSettingsAsync(agentId, update, token);
  }

  public async Task<FramingDto> SetFramingAsync(string agentId, FramingDto dto, CancellationToken token)
  {
    var framing = await _framing.SetAsync(
      _engine.EngineId,
      agentId,
      new AgentFraming(dto.SystemPrompt, dto.Role, dto.Instructions),
      token);
    return ToDto(framing);
  }

  public async Task<FramingDto> SetLeadFramingAsync(FramingDto dto, CancellationToken token)
  {
    var framing = new AgentFraming(dto.SystemPrompt, dto.Role, dto.Instructions);
    await _framing.SetLeadAsync(framing, token);
    return ToDto(framing);
  }

  private AppStateDto State(
    IAgentEngine engine,
    EngineStatus status,
    AgentFraming lead,
    IReadOnlyList<AgentStateDto> agents,
    RoomControlState? roomControl)
  {
    return new AppStateDto(
      engine.EngineId,
      CapabilityNames(engine.Capabilities),
      _groupChAItBaseUrl,
      status.IsAvailable,
      status.Detail,
      new LeadFramingDto("Quixote", "Lead", "Owl", ToDto(lead)),
      agents,
      _notes.List(),
      roomControl,
      _deliveryStates.Values.OrderBy(state => state.Id).ToList(),
      _messages.Values
        .Where(message => message.EngineId == engine.EngineId)
        .OrderBy(message => message.CreatedAt)
        .ToList());
  }

  private static AgentStateDto AgentDto(
    EngineAgent agent,
    AgentLifecycleInfo? lifecycle,
    PendingAttention pending,
    AgentFraming framing) =>
    new(
      agent.Id,
      agent.Name,
      pending,
      ToDto(framing),
      lifecycle?.RuntimeState.ToString(),
      lifecycle?.WorkingDirectory,
      lifecycle?.Provider,
      lifecycle?.Model,
      lifecycle?.Role,
      lifecycle?.Detail);

  private IAgentEngine RequireCapability(EngineCapabilities capability)
  {
    if (!_engine.Capabilities.HasFlag(capability))
    {
      throw new UnsupportedCapabilityException(
        $"The {_engine.EngineId} engine does not advertise {capability}.");
    }
    return _engine;
  }

  private T RequireCapability<T>(EngineCapabilities capability) where T : class
  {
    var engine = RequireCapability(capability);
    if (engine is not T optional)
    {
      throw new UnsupportedCapabilityException(
        $"The {engine.EngineId} engine advertises {capability} but does not implement its optional contract.");
    }
    return optional;
  }

  private static async Task<Dictionary<string, AgentLifecycleInfo>> GetAgentDetailsAsync(
    IAgentEngine engine,
    CancellationToken token)
  {
    if (!engine.Capabilities.HasFlag(EngineCapabilities.AgentLifecycle) ||
        engine is not IAgentLifecycleEngine lifecycle)
    {
      return [];
    }
    return (await lifecycle.ListAgentDetailsAsync(token))
      .ToDictionary(detail => detail.Id, StringComparer.Ordinal);
  }

  private static async Task<EngineStateSnapshot> GetStateSnapshotAsync(
    IAgentEngine engine,
    CancellationToken token)
  {
    if (engine.Capabilities.HasFlag(EngineCapabilities.StateSnapshot) &&
        engine is IEngineStateSnapshot stateSnapshot)
    {
      try
      {
        return await stateSnapshot.GetStateSnapshotAsync(token);
      }
      catch (EngineException error) when (
        error.Kind is EngineErrorKind.Unavailable or EngineErrorKind.Unauthorized
          or EngineErrorKind.Forbidden or EngineErrorKind.Protocol)
      {
        return new EngineStateSnapshot(
          EngineStatus.Unavailable(error.Message),
          [],
          [],
          new Dictionary<string, PendingAttention>(StringComparer.Ordinal));
      }
    }

    var status = await engine.GetStatusAsync(token);
    if (!status.IsAvailable)
    {
      return new EngineStateSnapshot(
        status,
        [],
        [],
        new Dictionary<string, PendingAttention>(StringComparer.Ordinal));
    }

    var agents = await engine.ListAgentsAsync(token);
    var detailsById = await GetAgentDetailsAsync(engine, token);
    var details = detailsById.Values.ToArray();
    var pending = new Dictionary<string, PendingAttention>(StringComparer.Ordinal);
    foreach (var agent in agents)
    {
      var detail = detailsById.GetValueOrDefault(agent.Id);
      pending[agent.Id] = detail is null || detail.RuntimeState == AgentRuntimeState.Running
        ? await engine.GetPendingAsync(agent.Id, token)
        : PendingAttention.Empty;
    }
    return new EngineStateSnapshot(status, agents, details, pending);
  }

  private static async Task<RoomControlState?> GetRoomControlStateAsync(
    IAgentEngine engine,
    CancellationToken token)
  {
    if (!engine.Capabilities.HasFlag(EngineCapabilities.RoomControl) ||
        engine is not IRoomControlEngine room)
    {
      return null;
    }
    return await room.GetRoomControlStateAsync(token);
  }

  private void TrimMessages()
  {
    if (_messages.Count > MaxRetainedMessages)
    {
      foreach (var message in _messages.Values
        .OrderBy(value => value.CreatedAt)
        .Take(_messages.Count - MaxRetainedMessages))
      {
        _messages.TryRemove(message.Id, out _);
      }
    }
    TrimDeliveryStates();
  }

  private void TrimDeliveryStates()
  {
    var retainedDeliveryIds = _messages.Values
      .SelectMany(message => message.Deliveries)
      .Select(receipt => receipt.Id)
      .ToHashSet(StringComparer.Ordinal);
    foreach (var deliveryId in _deliveryStates.Keys)
    {
      if (!retainedDeliveryIds.Contains(deliveryId))
      {
        _deliveryStates.TryRemove(deliveryId, out _);
      }
    }
  }

  private async Task RefreshDeliveriesAsync(IAgentEngine engine, CancellationToken token)
  {
    try
    {
      foreach (var message in _messages.Values
        .Where(message => message.EngineId == engine.EngineId)
        .OrderByDescending(message => message.CreatedAt)
        .Take(MaxRetainedMessages))
      {
        foreach (var receipt in message.Deliveries)
        {
          if (_deliveryStates.TryGetValue(receipt.Id, out var known) && known.Status.IsTerminal())
          {
            continue;
          }
          try
          {
            var delivery = await engine.GetDeliveryAsync(receipt.RecipientAgentId, receipt.Id, token);
            _deliveryStates[receipt.Id] = delivery;
          }
          catch (EngineException error)
          {
            _deliveryStates[receipt.Id] = new DeliveryState(
              receipt.Id,
              receipt.Status,
              null,
              error.Message,
              null);
          }
        }
      }
    }
    finally
    {
      TrimDeliveryStates();
    }
  }

  private static string[] CapabilityNames(EngineCapabilities capabilities) =>
    Enum.GetValues<EngineCapabilities>()
      .Where(value => value != EngineCapabilities.None && capabilities.HasFlag(value))
      .Select(value => value.ToString())
      .ToArray();

  private static FramingDto ToDto(AgentFraming framing) =>
    new(framing.SystemPrompt, framing.Role, framing.Instructions);
}

internal sealed record FramingDto(string SystemPrompt, string? Role, string? Instructions);
internal sealed record LeadFramingDto(string Name, string Role, string Identity, FramingDto Framing);
internal sealed record AgentStateDto(
  string Id,
  string Name,
  PendingAttention Pending,
  FramingDto Framing,
  string? RuntimeState,
  string? WorkingDirectory,
  string? Provider,
  string? Model,
  string? Role,
  string? Detail);
internal sealed record AppStateDto(
  string EngineId,
  string[] CapabilityNames,
  string GroupChAItBaseUrl,
  bool IsAvailable,
  string? Error,
  LeadFramingDto Lead,
  IReadOnlyList<AgentStateDto> Agents,
  IReadOnlyList<NoteDto> Notes,
  RoomControlState? RoomControl,
  IReadOnlyList<DeliveryState> DeliveryStates,
  IReadOnlyList<MessageRecord> Messages);
internal sealed record MessageRecord(
  string Id,
  string EngineId,
  string AgentId,
  string Text,
  DateTimeOffset CreatedAt,
  IReadOnlyList<DeliveryReceipt> Deliveries);

internal sealed record LifecycleAgentRequest(
  string Name,
  string? WorkingDirectory,
  string? Provider,
  string? Model,
  FramingDto? Framing);

internal sealed record ItemsDto<T>(IReadOnlyList<T> Items);

internal sealed record McpServerInputDto(
  string? Id,
  string Name,
  string? Description,
  string? LogoUrl,
  string Transport,
  string? Endpoint,
  IReadOnlyList<string>? Args,
  bool Enabled,
  IReadOnlyList<string>? AgentIds);

internal sealed record McpServerDto(
  string Id,
  string Name,
  string Description,
  string? LogoUrl,
  string Transport,
  string Endpoint,
  int ArgumentCount,
  bool Enabled,
  IReadOnlyList<string> AgentIds,
  string ConnectionState,
  string? LastTestResult);

internal sealed class UnsupportedCapabilityException(string message) : Exception(message);

internal sealed class ConflictException(string message) : Exception(message);
