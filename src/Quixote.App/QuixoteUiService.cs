using System.Collections.Concurrent;
using Quixote.Engine;

namespace Quixote.App;

internal sealed class QuixoteUiService
{
  private readonly EngineRegistry _engines;
  private readonly AgentFramingService _framing;
  private readonly RoomNotesService _notes;
  private readonly ConcurrentDictionary<string, MessageRecord> _messages = new();
  private readonly ConcurrentDictionary<string, DeliveryState> _deliveryStates = new();
  private const int MaxRetainedMessages = 200;

  public QuixoteUiService(
    EngineRegistry engines,
    AgentFramingService framing,
    RoomNotesService notes)
  {
    _engines = engines;
    _framing = framing;
    _notes = notes;
  }

  public async Task<AppStateDto> GetStateAsync(CancellationToken token)
  {
    var engine = _engines.Active;
    var status = await engine.GetStatusAsync(token);
    var lead = _framing.Lead;
    if (!status.IsAvailable)
    {
      return State(engine, status, lead, [], null);
    }

    var lifecycle = await GetAgentDetailsAsync(engine, token);
    var roster = new List<AgentStateDto>();
    foreach (var agent in await engine.ListAgentsAsync(token))
    {
      var pending = await engine.GetPendingAsync(agent.Id, token);
      var framing = _framing.Get(engine.EngineId, agent.Id);
      roster.Add(AgentDto(agent, lifecycle.GetValueOrDefault(agent.Id), pending, framing));
    }
    await RefreshDeliveriesAsync(engine, token);
    var roomControl = await GetRoomControlStateAsync(engine, token);
    return State(engine, status, lead, roster, roomControl);
  }

  public IAsyncEnumerable<EngineEvent> WatchEventsAsync(long resumeAfter, CancellationToken token)
  {
    var engine = RequireCapability<IEngineEventStream>(EngineCapabilities.LiveEvents);
    return engine.WatchEventsAsync(resumeAfter, cancellationToken: token);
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
        _engines.Active.EngineId,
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
        _engines.Active.EngineId,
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
    var engine = _engines.Active;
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

  public async Task SwitchEngineAsync(
    string engineId,
    string? groupChAItBaseUrl,
    CancellationToken token)
  {
    var engine = _engines.Switch(engineId, groupChAItBaseUrl);
    var status = await engine.GetStatusAsync(token);
    if (status.IsAvailable)
    {
      await _framing.ApplyToEngineAsync(engine, token);
    }
  }

  public async Task<MessageRecord> SendAsync(string agentId, string text, CancellationToken token)
  {
    var engine = _engines.Active;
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

  public Task SetNoteAsync(string key, string content, CancellationToken token) =>
    _notes.SetAsync(key, content, token);

  public Task DeleteNoteAsync(string key, CancellationToken token) =>
    _notes.DeleteAsync(key, token);

  public Task<DeliveryState> GetDeliveryAsync(string agentId, string deliveryId, CancellationToken token) =>
    _engines.Active.GetDeliveryAsync(agentId, deliveryId, token);

  public Task AnswerPromptAsync(
    string agentId,
    string requestId,
    IReadOnlyDictionary<string, IReadOnlyList<string>> answers,
    CancellationToken token) =>
    _engines.Active.AnswerPromptAsync(agentId, requestId, answers, token);

  public Task RespondToApprovalAsync(
    string agentId,
    string requestId,
    ApprovalDecision decision,
    CancellationToken token) =>
    _engines.Active.RespondToApprovalAsync(agentId, requestId, decision, token);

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
    var engine = _engines.Active;
    var framing = await _framing.SetAsync(
      engine.EngineId,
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
      _engines.GroupChAItBaseUrl,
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
    var engine = _engines.Active;
    if (!engine.Capabilities.HasFlag(capability))
    {
      throw new UnsupportedCapabilityException(
        $"The {engine.EngineId} engine does not advertise {capability}.");
    }
    return engine;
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
    if (_messages.Count <= MaxRetainedMessages)
    {
      return;
    }

    foreach (var message in _messages.Values
      .OrderBy(value => value.CreatedAt)
      .Take(_messages.Count - MaxRetainedMessages))
    {
      _messages.TryRemove(message.Id, out _);
    }
  }

  private async Task RefreshDeliveriesAsync(IAgentEngine engine, CancellationToken token)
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
          var delivery = await engine.GetDeliveryAsync(message.AgentId, receipt.Id, token);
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

internal sealed class UnsupportedCapabilityException(string message) : Exception(message);
