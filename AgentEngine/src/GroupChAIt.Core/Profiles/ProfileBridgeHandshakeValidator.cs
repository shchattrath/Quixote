using GroupChAIt.Core.Protocol;
using GroupChAIt.Core.Transport;

namespace GroupChAIt.Core.Profiles;

public sealed class ProfileBridgeHandshakeValidator(
  IProfileRepository profiles,
  ProfileConnectionRegistry connections)
  : IBridgeHandshakeValidator
{
  public async ValueTask<BridgeHandshakeResult> ValidateAsync(
    BridgeHandshake handshake,
    CancellationToken cancellationToken)
  {
    AgentProfile? profile;

    try
    {
      profile = await profiles.FindByTokenAsync(
        handshake.ProfileToken,
        cancellationToken);
    }
    catch (ArgumentException)
    {
      return InvalidToken();
    }

    if (profile is null)
    {
      return InvalidToken();
    }

    var connection = new PipeConnectionInfo(
      Guid.NewGuid().ToString("N"),
      handshake.ClientKind,
      handshake.BridgeVersion,
      handshake.ClientVersion);

    return connections.TryReserve(profile, connection)
      ? new BridgeHandshakeResult(true, connection.ConnectionId, null, null)
      : new BridgeHandshakeResult(
        false,
        null,
        RoomErrorCodes.ProfileInUse,
        "This profile already has a live bridge connection.");
  }

  private static BridgeHandshakeResult InvalidToken()
  {
    return new(
      false,
      null,
      RoomErrorCodes.InvalidToken,
      "The profile token is invalid or has been revoked.");
  }
}
