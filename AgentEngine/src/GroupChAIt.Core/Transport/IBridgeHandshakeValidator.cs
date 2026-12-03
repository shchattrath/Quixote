using GroupChAIt.Core.Protocol;

namespace GroupChAIt.Core.Transport;

public interface IBridgeHandshakeValidator
{
  ValueTask<BridgeHandshakeResult> ValidateAsync(
    BridgeHandshake handshake,
    CancellationToken cancellationToken);
}
